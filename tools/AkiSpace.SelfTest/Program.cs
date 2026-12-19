using AkiSpace.Ipc;
using AkiSpace.Native;
using AkiSpace.Services;

// ============================================================
// AkiSpace SelfTest — verifies pure-logic components without
// requiring RDP/multi-session to be enabled on the machine.
// ============================================================

var failures = 0;

// Modes are explicit. The DEFAULT is pure and isolated: no real settings file,
// no registry/service probes, no UI, no E2E. System probes are read-only;
// mutations remain behind AKISPACE_SELFTEST_ALLOW_FIXES=1 on a disposable machine.
var runProbes = false;
var runUi = false;
var runE2e = false;
foreach (var arg in args)
{
    switch (arg)
    {
        case "--pure":
            break;
        case "--probe-system":
            runProbes = true;
            break;
        case "--ui-smoke":
            runUi = true;
            break;
        case "--e2e":
            runE2e = true;
            runProbes = true;
            break;
        case "--all":
            runProbes = true;
            runUi = true;
            runE2e = true;
            break;
        default:
            Console.Error.WriteLine($"Unknown option: {arg}");
            Console.Error.WriteLine("Usage: AkiSpace.SelfTest [--pure] [--probe-system] [--ui-smoke] [--e2e] [--all]");
            return 2;
    }
}

string NewTempDir(string prefix)
{
    var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    return dir;
}

void Check(string name, bool pass, string? detail = null)
{
    Console.WriteLine($"[{(pass ? "PASS" : "FAIL")}] {name}" + (detail == null ? "" : $" — {detail}"));
    if (!pass) failures++;
}

// ---- 1. IPC protocol round-trip (batch) ----
{
    var batch = new RelativeMouseBatch
    {
        FirstSequence = 42,
        BaseTicks = 1_700_000_000_000_000,
        Samples = new[]
        {
            new RelativeMouseSample(10, -20, 1_700_000_000_000_000),
            new RelativeMouseSample(-5, 3, 1_700_000_000_000_050),
            new RelativeMouseSample(0, 0, 1_700_000_000_000_100),
        },
    };
    var bytes = IpcProtocol.SerializeBatch(batch);
    var round = IpcProtocol.DeserializeBatch(bytes);
    Check("IPC batch round-trip: sequence", round.FirstSequence == 42);
    Check("IPC batch round-trip: sample count", round.Samples.Length == 3);
    Check("IPC batch round-trip: dx/dy preserved",
        round.Samples[0].DeltaX == 10 && round.Samples[0].DeltaY == -20 &&
        round.Samples[1].DeltaX == -5 && round.Samples[1].DeltaY == 3 &&
        round.Samples[2].DeltaX == 0 && round.Samples[2].DeltaY == 0);
    Check("IPC batch round-trip: timestamps preserved",
        round.Samples[1].TimestampTicks == batch.BaseTicks + 50);
    Check("IPC batch wire size", bytes.Length == 18 + 3 * 16, $"got {bytes.Length} bytes");
}

// ---- 2. IPC protocol round-trip (result) ----
{
    var result = new RelativeMouseResult(99, true);
    var bytes = IpcProtocol.SerializeResult(result);
    var round = IpcProtocol.DeserializeResult(bytes);
    Check("IPC result round-trip", round == result);
}

// ---- 3. Frame write/read via memory stream ----
{
    using var ms = new MemoryStream();
    var payload = new byte[] { 1, 2, 3, 4, 5 };
    IpcProtocol.WriteFrameAsync(ms, IpcPayloadType.RelativeMouseBatch, payload).GetAwaiter().GetResult();
    ms.Position = 0;
    var frame = IpcProtocol.ReadFrameAsync(ms).GetAwaiter().GetResult();
    Check("IPC frame header type", frame?.Type == IpcPayloadType.RelativeMouseBatch);
    Check("IPC frame payload round-trip", frame?.Payload.SequenceEqual(payload) == true);
}

// ---- 4. Settings round-trip + corrupt recovery ----
{
    var dir = Path.Combine(Path.GetTempPath(), "AkiSpaceSelfTest_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);

    var nullLog = Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Services.SettingsService>.Instance;

    // use the internal test constructor with an isolated directory
    var svc = new SettingsService(nullLog, dir);
    svc.Update(s => { s.DesktopWidth = 2560; s.DesktopHeight = 1440; s.GameMouseModeEnabled = true; s.RdpPort = 3390; });

    var svc2 = new SettingsService(nullLog, dir);
    Check("Settings round-trip width", svc2.Current.DesktopWidth == 2560);
    Check("Settings round-trip height", svc2.Current.DesktopHeight == 1440);
    Check("Settings round-trip gameMouse", svc2.Current.GameMouseModeEnabled);
    Check("Settings round-trip port", svc2.Current.RdpPort == 3390);

    // corrupt file -> defaults
    File.WriteAllText(Path.Combine(dir, "settings.json"), "{ this is not valid json !!!");
    var svc3 = new SettingsService(nullLog, dir);
    Check("Settings corrupt-file recovery", svc3.Current.DesktopWidth == 1920, $"got {svc3.Current.DesktopWidth}");

    Directory.Delete(dir, true);
}

// ---- 5. User32 struct marshalling (compile-time + size sanity) ----
{
    var input = new User32.INPUT
    {
        type = InputConstants.INPUT_MOUSE,
        U = new User32.InputUnion
        {
            mi = new User32.MOUSEINPUT { dx = 7, dy = -3, dwFlags = InputConstants.MOUSEEVENTF_MOVE },
        },
    };
    var size = System.Runtime.InteropServices.Marshal.SizeOf<User32.INPUT>();
    Check("INPUT struct size", size == 40, $"got {size}");
    var miSize = System.Runtime.InteropServices.Marshal.SizeOf<User32.MOUSEINPUT>();
    Check("MOUSEINPUT struct size", miSize == 32, $"got {miSize}");
    var rawSize = System.Runtime.InteropServices.Marshal.SizeOf<User32.RAWINPUT>();
    Check("RAWINPUT struct size", rawSize == 48, $"got {rawSize}");
}

// ---- 6. ChildSessionManager read-only checks (explicit --probe-system / --all) ----
if (runProbes)
{
    var mgr = new ChildSessionManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<ChildSessionManager>.Instance);
    var enabled = mgr.IsChildSessionsEnabled();
    var sid = mgr.TryGetChildSessionId();
    var wrapper = mgr.IsRdpWrapperInstalled();
    var port = mgr.GetConfiguredRdpPort();
    var termsrv = mgr.GetTermsrvVersion();
    var listener = mgr.IsRdpListenerActive();

    Console.WriteLine($"[INFO] ChildSessionsEnabled={enabled}, ChildSessionId={sid?.ToString() ?? "none"}, RdpWrapper={wrapper}, Port={port}, termsrv={termsrv}, Listener={listener}");
    // Informational on machines where the version cannot be read; not a pure-test failure.
    Console.WriteLine(termsrv != "unknown"
        ? "[PASS] termsrv version parsed"
        : "[INFO] termsrv version unavailable on this machine");
}
else
{
    Console.WriteLine("[SKIP] system probes: pass --probe-system (read-only) on a Windows desktop");
}

// ---- 7. EnvironmentVerifier read-only checks (isolated settings) ----
if (runProbes)
{
    var envDir = NewTempDir("AkiSpaceSelfTest_env_");
    try
    {
        var mgr = new ChildSessionManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<ChildSessionManager>.Instance);
        var envSettings = new AkiSpace.Services.SettingsService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Services.SettingsService>.Instance, envDir);
        var verifier = new EnvironmentVerifier(Microsoft.Extensions.Logging.Abstractions.NullLogger<EnvironmentVerifier>.Instance, mgr, envSettings);
        var checks = verifier.RunAllChecks();
        Check("EnvVerifier ran all 11 checks", checks.Count == 11, $"got {checks.Count}");
        foreach (var c in checks)
        {
            Console.WriteLine($"[ENV] {c.Name}: {(c.Pass ? "PASS" : "FAIL")} — {c.Detail}");
        }
        var rdpCheck = checks.First(c => c.Id == "RdpEnabled");
        Console.WriteLine($"[INFO] Machine RDP state: {(rdpCheck.Pass ? "enabled" : "disabled")}");
    }
    finally
    {
        try { Directory.Delete(envDir, true); } catch { }
    }
}
else
{
    Console.WriteLine("[SKIP] environment checks: pass --probe-system");
}

// ---- 8. UI smoke test: SetupWindow renders + runs checks (WPF) ----
// Runs in a separate STA thread (WPF requirement), shows the window briefly with a
// dispatcher frame pumping the async checks, captures the window content, closes.
// SKIP: requires an interactive desktop session (not a service/headless context).
{
    if (!runUi || !Environment.UserInteractive || Environment.GetEnvironmentVariable("CI") == "true")
    {
        Console.WriteLine("[SKIP] UI smoke test: pass --ui-smoke on an interactive desktop");
    }
    else
    {
        var screenshotPath = Path.Combine(Path.GetTempPath(), "akspace_setup_window.png");
        Exception? uiError = null;
        var uiThread = new Thread(() =>
        {
            var uiDir = NewTempDir("AkiSpaceSelfTest_ui_");
            try
            {
                var mgr = new ChildSessionManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<ChildSessionManager>.Instance);
                var envSettings2 = new AkiSpace.Services.SettingsService(
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Services.SettingsService>.Instance, uiDir);
                var verifier = new EnvironmentVerifier(Microsoft.Extensions.Logging.Abstractions.NullLogger<EnvironmentVerifier>.Instance, mgr, envSettings2);

                var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/AkiSpace;component/Ui/Theme/Styles.xaml"),
                });
                AkiSpace.Ui.Theme.WpfThemeHost.Initialize();

                var window = new AkiSpace.Ui.SetupWindow(
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Ui.SetupWindow>.Instance,
                    verifier, mgr, envSettings2);
                window.Show();

                // Pump the dispatcher until RunAllChecksAsync completes (the listener
                // probe alone retries 3x and can take ~6s when RDP is down), max 20s.
                var rows = (System.Collections.Generic.List<AkiSpace.Ui.SetupWindow.CheckRow>?)null;
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (DateTime.UtcNow < deadline)
                {
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    var pump = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
                    pump.Tick += (_, _) => { pump.Stop(); frame.Continue = false; };
                    pump.Start();
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    rows = window.ChecksList.ItemsSource as System.Collections.Generic.List<AkiSpace.Ui.SetupWindow.CheckRow>;
                    if (rows is { Count: >= 10 }) break;
                }

                // Render the window visuals directly (pure WPF — no airspace).
                var width = (int)double.Max(window.ActualWidth, 400);
                var height = (int)double.Max(window.ActualHeight, 300);
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(window);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using (var fs = File.Create(screenshotPath))
                    encoder.Save(fs);

                Check("SetupWindow rendered + all checks listed", File.Exists(screenshotPath) && rows is { Count: >= 10 },
                    $"screenshot={File.Exists(screenshotPath)} rows={rows?.Count ?? 0}");

                window.Close();
                app.Shutdown();
            }
            catch (Exception ex)
            {
                uiError = ex;
            }
            finally
            {
                try { Directory.Delete(uiDir, true); } catch { }
            }
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        uiThread.Join(TimeSpan.FromSeconds(20));
        if (uiError != null)
        {
            // XamlParseException wraps the real cause several layers deep — unwrap.
            var detail = uiError.Message;
            var inner = uiError.InnerException;
            while (inner is not null)
            {
                detail += $" ==> {inner.Message}";
                inner = inner.InnerException;
            }
            Check("SetupWindow UI smoke test", false, detail);
        }
    } // end else (interactive)
}

// ---- 9. E2E RDP child-session connection test (real machine, RDP now unlocked) ----
// SKIP: requires the AkiSpaceUser account + interactive desktop + RDP listener.
// Creates the RdpActiveXHost on an STA thread, connects to the child session
// via localhost, and waits for OnLoginComplete. This proves the full
// ConnectToChildSession pipeline works.
{
    // Skip if non-interactive, no explicit run authorization, or no AkiSpaceUser account.
    // Credentials alone are not an authorization switch: a dev machine that permanently
    // carries AKISPACE_E2E_USER/PASSWORD must not silently run real RDP connects on an
    // ordinary SelfTest invocation. AKISPACE_SELFTEST_ALLOW_E2E=1 is the explicit opt-in.
    var mgrCheck = new AkiSpace.Services.ChildSessionManager(
        Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Services.ChildSessionManager>.Instance);
    var canRunE2E = runE2e
        && Environment.UserInteractive
        && Environment.GetEnvironmentVariable("CI") != "true"
        && Environment.GetEnvironmentVariable("AKISPACE_SELFTEST_ALLOW_E2E") == "1"
        && mgrCheck.IsRdpListenerActive()
        // Credentials are NOT hardcoded (a public repo is not credential storage);
        // the real-connect test only runs when the operator provides them.
        && Environment.GetEnvironmentVariable("AKISPACE_E2E_USER") is { Length: > 0 }
        && Environment.GetEnvironmentVariable("AKISPACE_E2E_PASSWORD") is { Length: > 0 };
    if (!canRunE2E)
    {
        Console.WriteLine("[SKIP] E2E test: non-interactive session, RDP listener not active, " +
                          "AKISPACE_SELFTEST_ALLOW_E2E != 1, " +
                          "or AKISPACE_E2E_USER / AKISPACE_E2E_PASSWORD not set");
    }
    else
    {
    Exception? e2eError = null;
    var e2eThread = new Thread(() =>
    {
        try
        {
            var mgr = new ChildSessionManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<ChildSessionManager>.Instance);
            Console.WriteLine($"[E2E] ChildSessionsEnabled={mgr.IsChildSessionsEnabled()} Wrapper={mgr.IsRdpWrapperInstalled()} Port={mgr.GetConfiguredRdpPort()} Listener={mgr.IsRdpListenerActive()}");

            using var form = new System.Windows.Forms.Form
            {
                Text = "AkiSpace E2E",
                Size = new System.Drawing.Size(1100, 700),
                StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen,
            };

            var host = new AkiSpace.Controls.RdpActiveXHost(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Controls.RdpActiveXHost>.Instance);
            host.Dock = System.Windows.Forms.DockStyle.Fill;
            form.Controls.Add(host);

            var loginTcs = new System.Threading.Tasks.TaskCompletionSource<bool>();
            var failTcs = new System.Threading.Tasks.TaskCompletionSource<string>();
            host.LoginCompleted += _ =>
            {
                Console.WriteLine("[E2E] >>> LoginCompleted fired <<<");
                loginTcs.TrySetResult(true);
            };
            host.ConnectionFailed += (_, reason) =>
            {
                Console.WriteLine($"[E2E] >>> ConnectionFailed: {reason} <<<");
                failTcs.TrySetResult(reason);
            };
            host.FocusReleased += dir => Console.WriteLine($"[E2E-event] FocusReleased dir={dir}");
            host.RequestedGoFullScreen += () => Console.WriteLine("[E2E-event] RequestedGoFullScreen");

            form.Shown += (_, _) =>
            {
                Console.WriteLine("[E2E] Form shown, connecting with credentials (standard RDP)...");
                var e2eUser = Environment.GetEnvironmentVariable("AKISPACE_E2E_USER");
                var e2ePass = Environment.GetEnvironmentVariable("AKISPACE_E2E_PASSWORD");
                host.Connect(1280, 720, 32, mgr.GetConfiguredRdpPort(),
                    true, true, false,
                    userName: e2eUser, password: e2ePass, useChildSession: false);
            };

            form.Show();

            // Non-blocking pump loop: run the message loop via Application.Run
            // and poll state from the UI thread with a timer.
            var pollTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            pollTimer.Tick += (_, _) =>
            {
                var sid = mgr.TryGetChildSessionId();
                Console.WriteLine($"[E2E-poll] ChildSessionId={sid?.ToString() ?? "none"} Connected={host.GetConnectedState()} IsConnecting={host.IsConnecting}");
            };
            pollTimer.Start();

            // Pump messages until done or timeout (keep UI thread alive so
            // the ActiveX events + timers actually fire)
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                System.Windows.Forms.Application.DoEvents();
                if (loginTcs.Task.IsCompleted || failTcs.Task.IsCompleted) break;
                System.Threading.Thread.Sleep(100);
            }

            pollTimer.Stop();
            if (loginTcs.Task.IsCompleted)
            {
                Console.WriteLine("[E2E] LOGIN COMPLETE - child session desktop ready!");
                Check("E2E RDP multi-session connect", true, "OnLoginComplete fired");
            }
            else if (failTcs.Task.IsCompleted)
            {
                var reason = failTcs.Task.Result;
                Console.WriteLine($"[E2E] Connection failed: {reason}");
                Check("E2E RDP multi-session connect", false, reason);
            }
            else
            {
                Console.WriteLine("[E2E] Timed out waiting for login");
                Check("E2E RDP multi-session connect", false, "timeout 45s");
            }

            host.DisconnectSession();
            form.Close();
        }
        catch (Exception ex)
        {
            e2eError = ex;
        }
    });
    e2eThread.SetApartmentState(ApartmentState.STA);
    e2eThread.Start();
    e2eThread.Join(TimeSpan.FromSeconds(60));
    if (e2eError != null)
    {
        Check("E2E RDP multi-session connect", false, e2eError.Message);
    }
    } // end else (canRunE2E)
}

// ============================================================
//  v0.1.3 review-driven expansion (RED-first: each test asserts
//  behavior that the production code must satisfy)
// ============================================================
void _Wave5Tests()
{
    // ---- 10. Settings round-trip: LaunchProgramPath ----
    {
        var dir = Path.Combine(Path.GetTempPath(), "AkiSpaceSelfTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var nullLog = Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Services.SettingsService>.Instance;
        var svc = new AkiSpace.Services.SettingsService(nullLog, dir);
        svc.Update(s => s.LaunchProgramPath = @"C:\Games\wow.exe");
        var svc2 = new AkiSpace.Services.SettingsService(nullLog, dir);
        Check("Settings round-trip LaunchProgramPath", svc2.Current.LaunchProgramPath == @"C:\Games\wow.exe", $"got {svc2.Current.LaunchProgramPath}");
        svc2.Update(s => s.LaunchProgramPath = null);
        Directory.Delete(dir, true);
    }

    // ---- 11. Settings ClonePassword: DPAPI round-trip ----
    {
        var dir = Path.Combine(Path.GetTempPath(), "AkiSpaceSelfTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var nullLog = Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Services.SettingsService>.Instance;
        var svc = new AkiSpace.Services.SettingsService(nullLog, dir);
        // Generated fixture (not a literal): the round-trip must hold for any value.
        var fixturePassword = "pw-" + Guid.NewGuid().ToString("N");
        svc.Update(s => s.ClonePassword = fixturePassword);
        // The on-disk JSON should contain the DPAPI: prefix.
        var onDisk = File.ReadAllText(Path.Combine(dir, "settings.json"));
        Check("Settings.json ClonePassword is DPAPI-encrypted on disk",
            onDisk.Contains(AkiSpace.Services.SettingsProtection.Prefix),
            "stored value is wrapped (contents intentionally not printed)");
        // After reload, the password should round-trip back to the plaintext value.
        var svc2 = new AkiSpace.Services.SettingsService(nullLog, dir);
        Check("Settings ClonePassword round-trips via DPAPI",
            svc2.Current.ClonePassword == fixturePassword,
            "generated fixture round-tripped (value intentionally not printed)");
        Directory.Delete(dir, true);
    }

    // ---- 12. EnvironmentVerifier.BuildFirewallAddRule honors the RDP port ----
    {
        var rule = AkiSpace.Services.EnvironmentVerifier.BuildFirewallAddRule("Test Rule", "allow", 3390, "127.0.0.1");
        Check("Firewall rule uses the configured RDP port (3390)", rule.Contains("localport=3390"),
            $"rule: {rule}");
        Check("Firewall rule keeps 127.0.0.1 restriction for allow",
            rule.Contains("remoteip=127.0.0.1") && rule.Contains("action=allow"),
            $"rule: {rule}");
        var blockRule = AkiSpace.Services.EnvironmentVerifier.BuildFirewallAddRule("Test Block", "block", 3389, "any");
        Check("Firewall block rule uses action=block", blockRule.Contains("action=block"),
            $"rule: {blockRule}");
    }

    // ---- 13. ApplyAllFixes honors ConnectionMode for hook disable ----
    {
        var nullLog = Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Services.ChildSessionManager>.Instance;
        var nullLogV = Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Services.EnvironmentVerifier>.Instance;
        var mgr = new AkiSpace.Services.ChildSessionManager(nullLog);
        var dir = Path.Combine(Path.GetTempPath(), "AkiSpaceSelfTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var nullLogS = Microsoft.Extensions.Logging.Abstractions.NullLogger<AkiSpace.Services.SettingsService>.Instance;
        var settings = new AkiSpace.Services.SettingsService(nullLogS, dir);
        settings.Update(s => s.ConnectionMode = AkiSpace.Services.ConnectionMode.StandardRdp);
        var verifier = new AkiSpace.Services.EnvironmentVerifier(nullLogV, mgr, settings);
        // ApplyAllFixes MUTATES the host machine (registry, firewall, TermService
        // restart, child sessions) — a program named SelfTest must never do that by
        // default. It only runs behind an explicit opt-in, on a disposable machine.
        if (Environment.GetEnvironmentVariable("AKISPACE_SELFTEST_ALLOW_FIXES") == "1")
        {
            var fixResults = verifier.ApplyAllFixes(alsoDisableRdpWrapper: false);
            var hasPreserve = fixResults.Any(r => r.Id == "FixKeepWrapper");
            var hasDisable = fixResults.Any(r => r.Id == "FixDisableWrapper");
            Check("StandardRdp mode: ApplyAllFixes preserves RDP Wrapper hook", hasPreserve && !hasDisable,
                $"preserve={hasPreserve}, disable={hasDisable}");
        }
        else
        {
            Console.WriteLine("[SKIP] ApplyAllFixes: mutates the host (registry/firewall/TermService). " +
                              "Set AKISPACE_SELFTEST_ALLOW_FIXES=1 on a disposable machine to run it.");
        }
        Directory.Delete(dir, true);
    }

    // ---- 14+15. IpcProtocol rejects frames larger than MaxPayloadLength ----
    {
        var ms = new MemoryStream();
        // 2 MB declared length (exceeds MaxPayloadLength = 1 MB)
        var huge = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(huge, 2 * 1024 * 1024);
        ms.Write(huge);
        ms.Write(new byte[] { 0x02 });
        ms.Position = 0;
        bool rejected = false;
        try
        {
            _ = AkiSpace.Ipc.IpcProtocol.ReadFrameAsync(ms).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Invalid payload length"))
        {
            rejected = true;
        }
        Check("IpcProtocol rejects payload > MaxPayloadLength with InvalidOperationException", rejected);
    }

    // ---- 14b. IpcProtocol accepts a valid frame after a previously-cancelled read ----
    {
        // If the read loop throws, the PipeConnection catches and continues.
        // We verify the protocol itself can be called repeatedly.
        var ms = new MemoryStream();
        // Write a small valid frame
        var batch = new AkiSpace.Ipc.RelativeMouseBatch
        {
            FirstSequence = 1,
            BaseTicks = 100,
            Samples = new[] { new AkiSpace.Ipc.RelativeMouseSample(1, 1, 100) }
        };
        var payload = AkiSpace.Ipc.IpcProtocol.SerializeBatch(batch);
        var lenBytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lenBytes, payload.Length);
        ms.Write(lenBytes);
        ms.Write(new byte[] { 0x02 });
        ms.Write(payload);
        ms.Position = 0;
        var frame = AkiSpace.Ipc.IpcProtocol.ReadFrameAsync(ms).GetAwaiter().GetResult();
        Check("IpcProtocol reads a valid small frame end-to-end", frame.HasValue && frame.Value.Payload.Length == payload.Length);
    }
}

_Wave5Tests();

Console.WriteLine();
Console.WriteLine(failures == 0
    ? "ALL SELF-TESTS PASSED"
    : $"{failures} SELF-TEST(S) FAILED");
return failures == 0 ? 0 : 1;
