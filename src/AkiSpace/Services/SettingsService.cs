using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace AkiSpace.Services;

/// <summary>
/// User-editable application settings, persisted to %APPDATA%\AkiSpace\settings.json.
/// Atomic write (tmp + rename), corrupt-file recovery to defaults.
/// </summary>
public sealed class AppSettings
{
    /// <summary>RDP desktop width for the child session.</summary>
    public int DesktopWidth { get; set; } = 1920;

    /// <summary>RDP desktop height for the child session.</summary>
    public int DesktopHeight { get; set; } = 1080;

    /// <summary>RDP color depth in bits.</summary>
    public int ColorDepth { get; set; } = 32;

    /// <summary>Game Mouse Mode (relative-mouse forwarding) enabled by default.</summary>
    public bool GameMouseModeEnabled { get; set; } = false;

    /// <summary>Redirect audio from the child session to this machine.</summary>
    public bool AudioRedirected { get; set; } = false;

    /// <summary>Scale the RDP view to fit the window (vs 1:1).</summary>
    public bool SmartSizing { get; set; } = true;

    /// <summary>Route system shortcuts (Alt+Tab, Win key) to the remote session. Default off: Win 透传会让远端 Win 键卡下，所有按键变 Win+X。</summary>
    public bool SendSystemShortcutsToRemote { get; set; } = false;

    /// <summary>RDP port (read from registry by default, overridable here).</summary>
    public int RdpPort { get; set; } = 3389;

    /// <summary>Automatically connect on app start.</summary>
    public bool AutoConnect { get; set; } = false;

    /// <summary>When closing the viewer, log off the child session too.</summary>
    public bool LogoffOnExit { get; set; } = true;

    /// <summary>Full path to the program to auto-launch inside the child session (optional).</summary>
    public string? LaunchProgramPath { get; set; }

    /// <summary>Connection mode: StandardRdp (different user) or ChildSession (same user, BetterGI style).</summary>
    public ConnectionMode ConnectionMode { get; set; } = ConnectionMode.StandardRdp;

    /// <summary>
    /// Username for the clone session (standard RDP multi-session mode).
    /// </summary>
    public string CloneUsername { get; set; } = "AkiSpaceUser";

    /// <summary>
    /// Password for the clone session account. Empty by default — a shipped default
    /// credential is a known-password backdoor; ConnectAsync prompts for it on first
    /// Standard-RDP connect and it is DPAPI-encrypted at rest.
    /// </summary>
    public string ClonePassword { get; set; } = "";

    /// <summary>Minimize to system tray instead of taskbar.</summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>Show CPU/memory usage in status bar.</summary>
    public bool ShowPerformance { get; set; } = true;

/// <summary>Global hotkey to toggle connect/disconnect (Ctrl+Shift+D).</summary>
    public bool EnableGlobalHotkey { get; set; } = true;

    /// <summary>Current theme (dark, amber, mint, pearl).</summary>
    public string Theme { get; set; } = "dark";

    /// <summary>UI language: "en" (default) or "zh".</summary>
    public string Language { get; set; } = "en";
}

/// <summary>Connection mode for the desktop clone.</summary>
public enum ConnectionMode
{
    /// <summary>Standard RDP with a different user account (AkiSpaceUser).</summary>
    StandardRdp,

    /// <summary>Child session mode (same user, BetterGI style). Requires Windows support.</summary>
    ChildSession
}

/// <summary>
/// JSON settings persistence with atomic writes and thread-safe access.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly ILogger<SettingsService> _logger;
    private AppSettings _settings;
    // Set when the on-disk credential is encrypted for another user/machine or is
    // corrupt. The ciphertext is preserved on disk until the user explicitly
    // replaces/clears it, but it is NEVER handed to RDP as a password.
    private string? _unreadablePasswordBlob;

    public SettingsService(ILogger<SettingsService> logger)
        : this(logger, ResolveDefaultDirectory())
    {
    }

    /// <summary>
    /// Settings root resolution. AKISPACE_SETTINGS_DIR supports isolated test and
    /// portable runs; normal launches use %APPDATA%\AkiSpace.
    /// </summary>
    private static string ResolveDefaultDirectory()
    {
        var overridden = Environment.GetEnvironmentVariable("AKISPACE_SETTINGS_DIR");
        return !string.IsNullOrWhiteSpace(overridden)
            ? overridden
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AkiSpace");
    }

    /// <summary>Test seam: construct with an explicit base directory.</summary>
    internal SettingsService(ILogger<SettingsService> logger, string baseDirectory)
    {
        Directory.CreateDirectory(baseDirectory);
        _filePath = Path.Combine(baseDirectory, "settings.json");
        _logger = logger;
        _settings = LoadCore();
    }

    /// <summary>Current settings snapshot. Do not mutate directly — use <see cref="Update"/>.</summary>
    public AppSettings Current
    {
        get { lock (_gate) return _settings; }
    }

    /// <summary>Raised after every committed <see cref="Update"/> so live consumers
    /// (e.g. the global hotkey switch) can react without an app restart.</summary>
    public event Action? Changed;

    /// <summary>
    /// Atomically replace the settings and persist to disk. The mutated clone is
    /// written BEFORE it becomes <see cref="Current"/>: a failed disk write leaves
    /// memory untouched instead of a memory-ahead-of-disk half-commit, and callers
    /// can safely retry.
    /// </summary>
    public void Update(Action<AppSettings> mutate, bool clearClonePassword = false)
    {
        AppSettings committed;
        lock (_gate)
        {
            var clone = Clone(_settings);
            mutate(clone);
            if (clearClonePassword)
            {
                clone.ClonePassword = string.Empty;
                _unreadablePasswordBlob = null;
            }
            Sanitize(clone);
            SaveCore(clone);
            if (!string.IsNullOrEmpty(clone.ClonePassword))
                _unreadablePasswordBlob = null;
            _settings = clone;
            committed = clone;
        }
        Changed?.Invoke();
    }

    /// <summary>Rejects out-of-range values that hand-edited JSON or a bad migration
    /// could inject — the UI clamps its own inputs, but the file is user-editable.</summary>
    private static void Sanitize(AppSettings s)
    {
        s.RdpPort = Math.Clamp(s.RdpPort, 1, 65535);
        s.DesktopWidth = Math.Clamp(s.DesktopWidth, 800, 7680);
        s.DesktopHeight = Math.Clamp(s.DesktopHeight, 600, 4320);
        s.ColorDepth = Math.Clamp(s.ColorDepth, 8, 32);
        if (s.Language is not ("en" or "zh")) s.Language = "en";
        if (s.Theme is not ("dark" or "amber" or "mint" or "pearl")) s.Theme = "dark";
    }

    private AppSettings LoadCore()
    {
        if (!File.Exists(_filePath))
            return new AppSettings();
        try
        {
            var json = File.ReadAllText(_filePath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();

            var storedPassword = loaded.ClonePassword;
            var decoded = SettingsProtection.Decode(storedPassword);
            if (decoded.Status == SettingsProtection.PasswordStatus.PlaintextLegacy)
            {
                _logger.LogInformation("Upgrading settings.json ClonePassword to DPAPI protection");
            }
            else if (decoded.Status == SettingsProtection.PasswordStatus.Unavailable)
            {
                // Keep the ciphertext on disk, but never use it as a password. The
                // next Standard-RDP connect prompts for a fresh value.
                _unreadablePasswordBlob = storedPassword;
                _logger.LogWarning(
                    "ClonePassword DPAPI decryption failed (key created on a different user/machine or blob corrupt); " +
                    "the credential is unavailable and will be re-prompted");
            }

            Sanitize(loaded);
            loaded.ClonePassword = decoded.Value;
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Corrupt settings file at {Path}; using defaults", _filePath);
            var defaults = new AppSettings();
            // Heal the file immediately with the defaults so the corrupt content
            // doesn't linger until the next (possibly never) settings change.
            try { SaveCore(defaults); }
            catch (Exception saveEx)
            {
                _logger.LogDebug(saveEx, "Could not rewrite corrupt settings file at {Path}", _filePath);
            }
            return defaults;
        }
    }

    private void SaveCore(AppSettings settings)
    {
        // Persist a COPY with the clone password DPAPI-protected. The input object
        // is the live _settings instance (Update assigns it before calling us), so
        // mutating it in place would replace the in-memory plaintext password with
        // the wrapped blob and break the next RDP connect in this process.
        AppSettings toPersist = settings;
        if (!string.IsNullOrEmpty(settings.ClonePassword)
            && !settings.ClonePassword.StartsWith(SettingsProtection.Prefix, StringComparison.Ordinal))
        {
            toPersist = Clone(settings);
            toPersist.ClonePassword = SettingsProtection.Protect(settings.ClonePassword);
        }
        else if (string.IsNullOrEmpty(settings.ClonePassword) && _unreadablePasswordBlob is not null)
        {
            // Preserve the unreadable blob on disk: saving an unrelated setting must
            // not silently destroy the only ciphertext the user could still inspect.
            toPersist = Clone(settings);
            toPersist.ClonePassword = _unreadablePasswordBlob;
        }

        var tmpPath = _filePath + ".tmp";
        var json = JsonSerializer.Serialize(toPersist, JsonOptions);
        try
        {
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The caller's memory snapshot is untouched (Update commits only after a
            // successful write), so the failure is fully retryable. Remove the stale
            // temp file and let the caller's error handling run.
            _logger.LogError(ex, "Settings write failed at {Path}; in-memory settings were NOT committed (retry the change)", _filePath);
            try { File.Delete(tmpPath); } catch { /* best-effort */ }
            throw;
        }
    }

    private static AppSettings Clone(AppSettings src)
    {
        // JSON round-trip provides a reliable deep clone for our small settings object.
        var json = JsonSerializer.Serialize(src, JsonOptions);
        return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
    }
}