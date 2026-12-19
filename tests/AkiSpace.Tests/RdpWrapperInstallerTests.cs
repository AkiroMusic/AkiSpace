using System.Security.Cryptography;
using AkiSpace.Services;
using Xunit;

namespace AkiSpace.Tests;

/// <summary>
/// RDP unlock layer installer: edition classification, the elevated install command
/// shape, and download hash verification (offline — feed the verifier local bytes).
/// </summary>
public sealed class RdpWrapperInstallerTests
{
    [Theory]
    [InlineData("Core", true)]
    [InlineData("CoreCountrySpecific", true)]
    [InlineData("CoreSingleLanguage", true)]
    [InlineData("CoreN", true)]
    [InlineData("Professional", false)]
    [InlineData("Enterprise", false)]
    [InlineData("Education", false)]
    [InlineData("ServerStandard", false)]
    [InlineData(null, false)]
    public void HomeEditionClassification(string? editionId, bool expectedHome)
    {
        Assert.Equal(expectedHome, RdpWrapperInstaller.IsHomeEdition(editionId));
    }

    [Fact]
    public void MachineEditionProbeDoesNotThrow()
    {
        // Real registry probe on whatever machine runs the test: must return a value
        // or null, never throw; classification must agree with it.
        var edition = RdpWrapperInstaller.GetEditionId();
        var isHome = RdpWrapperInstaller.IsThisMachineHomeEdition();
        Assert.Equal(RdpWrapperInstaller.IsHomeEdition(edition), isHome);
    }

    [Fact]
    public void InstallStartInfoIsElevatedConsoleInstall()
    {
        var psi = RdpWrapperInstaller.BuildInstallStartInfo(@"C:\x\rdpWrapper_x64.exe");
        Assert.Equal("runas", psi.Verb);
        Assert.True(psi.UseShellExecute);
        Assert.Contains("-install", psi.ArgumentList);
        Assert.Contains("-offline", psi.ArgumentList);
    }

    [Fact]
    public void PinnedConstantsAreWellFormed()
    {
        Assert.StartsWith("https://github.com/sergiye/rdpWrapper/releases/download/",
            RdpWrapperInstaller.DownloadUrl);
        Assert.EndsWith(".exe", RdpWrapperInstaller.DownloadUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(64, RdpWrapperInstaller.PinnedSha256.Length);
        Assert.All(RdpWrapperInstaller.PinnedSha256, c => Assert.True(
            char.IsAsciiHexDigit(c), $"non-hex char {c}"));
    }

    [Fact]
    public void WrapperHookProbeDoesNotThrow()
    {
        // Reads the real registry — must be a plain bool either way.
        _ = RdpWrapperInstaller.IsWrapperHookInstalled();
    }

    [Fact]
    public void VerifiedInstaller_HoldsBytes_AndRejectsTampering()
    {
        var path = Path.Combine(Path.GetTempPath(), "akispace-installer-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5 });
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        try
        {
            using var verified = RdpWrapperInstaller.OpenVerified(path, hash);
            Assert.NotNull(verified);
            Assert.True(verified!.StillValid());

            // The held read handle denies write/delete sharing, so a same-user
            // process cannot swap the verified bytes before elevation.
            Assert.ThrowsAny<IOException>(() => File.WriteAllBytes(path, new byte[] { 9 }));
            Assert.True(verified.StillValid());
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void VerifiedInstaller_RejectsWrongHash()
    {
        var path = Path.Combine(Path.GetTempPath(), "akispace-installer-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        try
        {
            Assert.Null(RdpWrapperInstaller.OpenVerified(path, new string('0', 64)));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}
