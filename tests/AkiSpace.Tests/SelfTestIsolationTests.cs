using System.Diagnostics;
using Xunit;

namespace AkiSpace.Tests;

/// <summary>
/// The default SelfTest invocation must be pure and isolated: it must not touch
/// the production settings directory, not even its corrupt-file healing path.
/// The child process receives AKISPACE_SETTINGS_DIR pointing at a sentinel with a
/// deliberately corrupt settings.json; any load would rewrite it.
/// </summary>
public sealed class SelfTestIsolationTests
{
    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AkiSpace.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    [Fact]
    public void DefaultPureRun_DoesNotTouchProductionSettings()
    {
        var root = FindRepoRoot();
        Assert.False(root is null, "could not locate the repository root from the test output directory");

        var binDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd('\\', '/'));
        var tfm = binDir.Name;              // e.g. net10.0-windows
        var config = binDir.Parent?.Name ?? "Debug";
        var selfTestDll = Path.Combine(
            root!, "tools", "AkiSpace.SelfTest", "bin", config, tfm, "AkiSpace.SelfTest.dll");
        Assert.True(File.Exists(selfTestDll), $"SelfTest build output not found: {selfTestDll}");

        var sentinel = Path.Combine(Path.GetTempPath(), "AkiSpaceSelfTestSentinel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sentinel);
        var settingsPath = Path.Combine(sentinel, "settings.json");
        var corrupt = "{ this is deliberately not valid json";
        File.WriteAllText(settingsPath, corrupt);
        var originalBytes = File.ReadAllBytes(settingsPath);

        try
        {
            var psi = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = root!,
            };
            psi.ArgumentList.Add(selfTestDll);
            psi.ArgumentList.Add("--pure");
            psi.Environment["AKISPACE_SETTINGS_DIR"] = sentinel;
            // A pure run must never need these; clearing them also proves the
            // mutation/E2E gates are independent of the mode switch.
            psi.Environment.Remove("AKISPACE_SELFTEST_ALLOW_FIXES");
            psi.Environment.Remove("AKISPACE_SELFTEST_ALLOW_E2E");

            using var process = Process.Start(psi);
            Assert.False(process is null, "failed to start the SelfTest process");
            var stdout = process!.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(60_000), "SelfTest did not exit within 60 seconds");

            Assert.True(process.ExitCode == 0,
                $"SelfTest exited {process.ExitCode}\nstdout:\n{stdout}\nstderr:\n{stderr}");
            Assert.Contains("ALL SELF-TESTS PASSED", stdout);

            Assert.Equal(originalBytes, File.ReadAllBytes(settingsPath));
            Assert.False(File.Exists(settingsPath + ".tmp"), "an isolated run wrote a settings temp file");
            Assert.False(File.Exists(Path.Combine(sentinel, "settings.json.bak")));
        }
        finally
        {
            try { Directory.Delete(sentinel, true); } catch { }
        }
    }
}
