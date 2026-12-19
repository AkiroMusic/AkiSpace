using System.Diagnostics;
using System.Security.Cryptography;
using AkiSpace.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AkiSpace.Services;

/// <summary>
/// One-click installer for the RDP unlock layer on Home editions: downloads the
/// pinned sergiye/rdpWrapper build from its official GitHub release, verifies the
/// SHA-256 recorded at pin time, then launches it elevated with `-install -offline`.
/// The upstream installer is fully self-contained (stops TermService, installs
/// TermWrap, sets ServiceDll, restarts the service, adds the Defender folder
/// exclusion) — one UAC prompt, no extra logic on our side.
///
/// Pinning: the URL and hash below are pinned to release 2.15; a hash mismatch
/// aborts before anything is executed. Updating the pin = new URL + new hash.
/// </summary>
public sealed class RdpWrapperInstaller
{
    public const string PinnedVersion = "2.15";
    public const string DownloadUrl =
        "https://github.com/sergiye/rdpWrapper/releases/download/2.15/rdpWrapper_x64.exe";
    public const string PinnedSha256 =
        "bcd0286dbf22bf38fa18010598a19fff476b82150c0199741eb3af37b699e048";
    public const string DownloadedFileName = "rdpWrapper_x64.exe";

    private static readonly HashSet<string> HomeEditionIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Core", "CoreCountrySpecific", "CoreSingleLanguage", "CoreN", "Starter",
    };

    private readonly ILogger<RdpWrapperInstaller> _logger;
    private readonly HttpClient _httpClient;

    /// <summary>Test seam: overrides where the edition id is read from.</summary>
    internal static Func<string?> EditionIdProvider { get; set; } = () =>
        Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion",
            "EditionID", null) as string;

    public RdpWrapperInstaller(ILogger<RdpWrapperInstaller> logger)
    {
        _logger = logger;
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    }

    /// <summary>Windows edition id (e.g. CoreCountrySpecific), or null if unreadable.</summary>
    public static string? GetEditionId() => EditionIdProvider();

    /// <summary>True for Home-family editions where standard RDP needs an unlock layer.</summary>
    public static bool IsHomeEdition(string? editionId) =>
        editionId is not null && HomeEditionIds.Contains(editionId);

    /// <summary>Home edition of THIS machine (registry), false when unknown — fail toward
    /// "not Home" so Pro users are never blocked by Home-only guidance.</summary>
    public static bool IsThisMachineHomeEdition() => IsHomeEdition(GetEditionId());

    /// <summary>Instant registry probe: is a wrapper hook (TermWrap/rdpwrap) set as TermService's ServiceDll?</summary>
    public static bool IsWrapperHookInstalled()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var k = baseKey.OpenSubKey(RegistryKeys.TermServiceParameters);
            var serviceDll = k?.GetValue(RegistryKeys.ServiceDll) as string;
            return !string.IsNullOrEmpty(serviceDll)
                   && (serviceDll.IndexOf("TermWrap", StringComparison.OrdinalIgnoreCase) >= 0
                       || serviceDll.IndexOf("rdpwrap", StringComparison.OrdinalIgnoreCase) >= 0);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns a locally-cached, hash-verified wrapper executable whose read handle
    /// stays open (denying write/delete sharing) through elevation. The caller must
    /// dispose it after the elevated process has been created.
    /// </summary>
    public async Task<VerifiedInstaller> DownloadVerifiedAsync(CancellationToken ct = default)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AkiSpace", "downloads");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, DownloadedFileName);

        if (File.Exists(path))
        {
            var cached = OpenVerified(path, PinnedSha256);
            if (cached is not null)
            {
                _logger.LogInformation("Reusing cached rdpWrapper {Version} at {Path}", PinnedVersion, path);
                return cached;
            }
        }

        var partial = path + ".partial";
        try
        {
            _logger.LogInformation("Downloading rdpWrapper {Version} from {Url}", PinnedVersion, DownloadUrl);
            using (var response = await _httpClient.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                       .ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
            }

            File.Move(partial, path, overwrite: true);
            var verified = OpenVerified(path, PinnedSha256);
            if (verified is null)
            {
                try { File.Delete(path); } catch { /* best-effort */ }
                throw new InvalidOperationException("Downloaded rdpWrapper failed SHA-256 verification — aborted, nothing was executed");
            }
            _logger.LogInformation("rdpWrapper downloaded and verified ({Path})", path);
            return verified;
        }
        finally
        {
            try { if (File.Exists(partial)) File.Delete(partial); } catch { /* best-effort */ }
        }
    }

    /// <summary>
    /// Opens a verified copy with a read handle that denies write/delete sharing,
    /// then hashes THAT handle. This keeps the verified bytes from being swapped
    /// between the check and the elevated launch. Test seam: expectedSha.
    /// </summary>
    internal static VerifiedInstaller? OpenVerified(string path, string expectedSha)
    {
        FileStream? handle = null;
        try
        {
            handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sha = SHA256.Create();
            var hash = Convert.ToHexString(sha.ComputeHash(handle));
            if (!hash.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                handle.Dispose();
                return null;
            }
            handle.Position = 0;
            return new VerifiedInstaller(path, handle, expectedSha);
        }
        catch
        {
            handle?.Dispose();
            return null;
        }
    }

    /// <summary>
    /// The elevated install launch: upstream console mode (-install) with the update
    /// check disabled (-offline) for deterministic, pinned behavior. The upstream
    /// installer itself stops/starts TermService — one UAC prompt covers everything.
    /// Public so SelfTest can assert the shape.
    /// </summary>
    public static ProcessStartInfo BuildInstallStartInfo(string exePath)
    {
        // ArgumentList, not a command-line string: the pinned verbs are separate
        // argv tokens and nothing ever interpolates into a shell command line.
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = true,
            Verb = "runas",
        };
        psi.ArgumentList.Add("-install");
        psi.ArgumentList.Add("-offline");
        return psi;
    }
}

/// <summary>
/// Verified installer bytes held open with write/delete sharing denied. Keeping
/// the handle across the elevated launch prevents a same-user process from
/// swapping the file between the hash check and execution. The residual window is
/// the elevated process's own open — VM acceptance covers the handoff.
/// </summary>
public sealed class VerifiedInstaller : IDisposable
{
    private readonly FileStream _handle;
    private readonly string _expectedSha256;
    private int _disposed;

    internal VerifiedInstaller(string path, FileStream handle, string expectedSha256)
    {
        Path = path;
        _handle = handle;
        _expectedSha256 = expectedSha256;
    }

    public string Path { get; }

    /// <summary>Re-hashes the held bytes; false if they were changed/truncated.</summary>
    public bool StillValid()
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        try
        {
            _handle.Position = 0;
            using var sha = System.Security.Cryptography.SHA256.Create();
            var hash = Convert.ToHexString(sha.ComputeHash(_handle));
            _handle.Position = 0;
            return hash.Equals(_expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _handle.Dispose();
    }
}
