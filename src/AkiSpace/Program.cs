using System.Diagnostics;
using AkiSpace.Common;
using AkiSpace.Ipc;
using AkiSpace.Services;
using AkiSpace.Ui;
using AkiSpace.Ui.Theme;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ResourceDictionary = System.Windows.ResourceDictionary;
using ShutdownMode = System.Windows.ShutdownMode;
using WpfApplication = System.Windows.Application;

namespace AkiSpace;

static class Program
{
    /// <summary>The main entry point for the application.</summary>
    [STAThread]
    static void Main(string[] args)
    {
        // Resolve the persisted language before anything is shown, so even the
        // single-instance notice honors it. English is the default; the catalog is
        // a static table so this pre-WPF read is safe.
        Loc.Initialize(new SettingsService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SettingsService>.Instance));

        // --fix-env [--disable-wrapper]: re-launched elevated to apply environment fixes.
        if (args.Length > 0 && args[0].Equals("--fix-env", StringComparison.OrdinalIgnoreCase))
        {
            var alsoDisableWrapper = args.Any(a => a.Equals("--disable-wrapper", StringComparison.OrdinalIgnoreCase));
            RunFixMode(alsoDisableWrapper);
            return;
        }

        // --agent --nonce-file <path>: child-session replay agent (no UI).
        if (args.Length > 0 && args[0].Equals("--agent", StringComparison.OrdinalIgnoreCase))
        {
            RunAgentMode(args);
            return;
        }

        // Single-instance guard: prevents double-open which would cause
        // settings.json race + PipeServer port collision.
        using var mutex = new System.Threading.Mutex(true, @"Global\AkiSpace_SingleInstance", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(Loc.T("App_AlreadyRunning"), "AkiSpace", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // COM ActiveX (MSTSC) requires STA. WinForms default + PerMonitorV2 DPI.
        ApplicationConfiguration.Initialize();

        var services = BuildServices();
        using var provider = services.BuildServiceProvider();

        var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("AkiSpace");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            logger.LogCritical(e.ExceptionObject as Exception, "AppDomain unhandled exception");
        Application.ThreadException += (_, e) =>
            logger.LogError(e.Exception, "UI thread exception");

        try
        {
            // Theme initialization touches user settings; a throw here must hit the
            // same fatal-error path as everything else instead of killing the process
            // silently before the try block was entered.
            var settingsService = provider.GetRequiredService<SettingsService>();
            var themeManager = ThemeManager.Current;
            themeManager.Initialize(loggerFactory.CreateLogger<ThemeManager>(), settingsService);
            // Re-initialize Loc against the DI-owned settings instance so language
            // switches persist through the same service everything else uses.
            Loc.Initialize(settingsService);

            var version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0";
            logger.LogInformation("AkiSpace starting (build {Version})", version);

            // WPF shell + WinForms interop (WindowsFormsHost → AxHost). The WinForms
            // stack stays initialized for its dialogs/components used by the App layer.
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Integration.WindowsFormsHost.EnableWindowsFormsInterop();

            var app = new WpfApplication { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/AkiSpace;component/Ui/Theme/Styles.xaml"),
            });
            WpfThemeHost.Initialize();
            app.DispatcherUnhandledException += (_, e) =>
            {
                logger.LogError(e.Exception, "UI thread exception");
                e.Handled = true;
            };

            AppShellServices.Init(
                loggerFactory, settingsService,
                provider.GetRequiredService<EnvironmentVerifier>(),
                provider.GetRequiredService<ChildSessionManager>(),
                provider.GetRequiredService<RdpWrapperInstaller>());

            var shell = new UiShell(provider);
            app.Run(shell.Main);
            logger.LogInformation("AkiSpace exited cleanly");
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Fatal startup/shutdown error");
            MessageBox.Show(
                Loc.F("App_Fatal", ex.Message),
                "AkiSpace",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// Elevated mode: apply environment fixes (registry, firewall, service, child sessions).
    /// Shows a simple console window so the user sees progress without a full WinForms UI.
    /// </summary>
    static void RunFixMode(bool alsoDisableWrapper)
    {
        // Allocate a console for visible output
        AllocConsole();
        Console.Title = Loc.T("FixEnv_Title");
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine(Loc.T("FixEnv_Banner"));
        Console.ResetColor();
        Console.WriteLine();

        // Build a minimal DI just for the services we need. Register the file sink
        // exactly once: two providers on the same log file would double-write it
        // with independent locks.
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.AddDebug().SetMinimumLevel(LogLevel.Debug);
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AkiSpace", "logs");
            Directory.CreateDirectory(logDir);
            b.AddProvider(new FileLoggerProvider(
                Path.Combine(logDir, $"akspace-fixenv-{DateTime.Now:yyyyMMdd}.log")));
        });
        services.AddSingleton<SettingsService>();
        services.AddSingleton<ChildSessionManager>();
        services.AddSingleton<EnvironmentVerifier>();
        using var provider = services.BuildServiceProvider();

        // The fix console localizes through the same persisted Language setting.
        Loc.Initialize(provider.GetRequiredService<SettingsService>());

        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("AkiSpace.FixEnv");

        var verifier = provider.GetRequiredService<EnvironmentVerifier>();

        Console.WriteLine(Loc.T("FixEnv_Applying"));
        Console.WriteLine();

        var results = verifier.ApplyAllFixes(alsoDisableWrapper);
        foreach (var r in results)
        {
            var icon = r.Pass ? "✓" : "✗";
            var color = r.Pass ? ConsoleColor.Green : ConsoleColor.Red;
            Console.ForegroundColor = color;
            Console.Write($"  {icon} ");
            Console.ResetColor();
            Console.WriteLine($"{r.Name}: {r.Detail}");
        }

        Console.WriteLine();
        var failures = results.Count(r => !r.Pass);
        if (failures == 0)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine(Loc.T("FixEnv_AllOk"));
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine(Loc.F("FixEnv_SomeFailed", failures));
        }
        Console.ResetColor();
        Console.WriteLine();
        Console.WriteLine(Loc.T("FixEnv_PressKey"));
        Console.ReadKey(true);

        // Non-zero exit code when any fix failed, so callers/scripts can detect.
        if (failures > 0)
            Environment.ExitCode = 1;
    }

    /// <summary>
    /// Agent mode: runs the mouse-replay agent in the child session.
    /// Args: --agent --nonce-file &lt;path&gt; (nonce delivered out-of-band, never on argv).
    /// </summary>
    static void RunAgentMode(string[] args)
    {
        AllocConsole();
        Console.Title = "AkiSpace — Agent (replay)";
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("=== AkiSpace Agent (mouse replay) ===");
        Console.ResetColor();

        // The launch handoff is delivered OUT OF BAND via a DACL-protected file
        // (never on the command line — argv leaks into the Task Scheduler task XML
        // and the process PEB). It carries the nonce, pipe name and owner identity.
        // --nonce-file remains accepted for older launchers/tests.
        var launchFilePath = GetOptionValue(args, "--launch-file");
        var nonceFilePath = GetOptionValue(args, "--nonce-file");
        AgentLaunchDescriptor? descriptor = null;
        byte[]? nonce;
        if (!string.IsNullOrEmpty(launchFilePath))
        {
            descriptor = AgentLaunchDescriptor.ReadAndDelete(launchFilePath, out var descriptorError);
            nonce = descriptor?.TryGetNonce();
            if (nonce is not { Length: 32 })
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"Error: invalid launch descriptor ({descriptorError ?? "bad nonce"}).");
                Console.ResetColor();
                Environment.ExitCode = 2;
                return;
            }
        }
        else if (!string.IsNullOrEmpty(nonceFilePath))
        {
            nonce = Ipc.PipeClient.ReadNonceFromFile(nonceFilePath);
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("Error: --launch-file <path> (or legacy --nonce-file <path>) required");
            Console.ResetColor();
            Environment.ExitCode = 2;
            return;
        }

        if (nonce is not { Length: 32 })
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("Error: could not read a valid 32-byte nonce from the provided file.");
            Console.ResetColor();
            Environment.ExitCode = 2;
            return;
        }

        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.AddDebug().SetMinimumLevel(LogLevel.Debug);
            // File logging for the agent: the cross-session replay process is the
            // hardest component to debug post-mortem (no debugger attached, separate
            // session), so it gets the same daily file family as the GUI.
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AkiSpace", "logs");
            Directory.CreateDirectory(logDir);
            b.AddProvider(new FileLoggerProvider(
                Path.Combine(logDir, $"akspace-agent-{DateTime.Now:yyyyMMdd}.log")));
        });
        services.AddSingleton<Ipc.PipeClient>();
        services.AddSingleton<AgentRunner>();
        using var provider = services.BuildServiceProvider();

        // One agent per launch id. A duplicate is a configuration error, not a
        // second consumer of the same nonce.
        Mutex? launchLease = null;
        if (descriptor is not null)
        {
            launchLease = new Mutex(true, @"Local\AkiSpace_Agent_" + descriptor.LaunchId, out var createdNew);
            if (!createdNew)
            {
                Console.WriteLine("Another agent for this launch is already running; exiting.");
                launchLease.Dispose();
                Environment.ExitCode = 3;
                return;
            }
        }

        var client = provider.GetRequiredService<Ipc.PipeClient>();
        if (descriptor is not null) client.PipeName = descriptor.PipeName;

        var agent = provider.GetRequiredService<AgentRunner>();
        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        Task? lifetimeMonitor = descriptor is null
            ? null
            : AgentLifetimeMonitor.MonitorAsync(descriptor, () =>
            {
                Console.WriteLine("Primary owner is gone; stopping the replay agent.");
                cts.Cancel();
            }, cts.Token);

        try
        {
            agent.RunAsync(nonce, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Agent error: {ex.Message}");
            Console.ResetColor();
            Environment.ExitCode = 1;
        }
        finally
        {
            cts.Cancel();
            if (lifetimeMonitor is not null)
            {
                try { lifetimeMonitor.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            }
            launchLease?.Dispose();
        }

        Console.WriteLine("Agent exiting.");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AllocConsole();

    /// <summary>
    /// Returns the value that follows <paramref name="optionName"/> in the arg list
    /// (e.g. "--nonce-file &lt;path&gt;" → the path), or null if the option is absent/empty.
    /// Supports both "--opt value" and "--opt=value".
    /// </summary>
    private static string? GetOptionValue(string[] args, string optionName)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], optionName, StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < args.Length ? args[i + 1] : null;
            }
            if (args[i].StartsWith(optionName + "=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i][(optionName.Length + 1)..];
            }
        }
        return null;
    }

    static ServiceCollection BuildServices()
    {
        var services = new ServiceCollection();

        services.AddLogging(builder =>
        {
            builder.AddDebug();
            // File logging: writes to %LOCALAPPDATA%\AkiSpace\logs\akspace-YYYYMMDD.log
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AkiSpace", "logs");
            Directory.CreateDirectory(logDir);
            var logFile = Path.Combine(logDir, $"akspace-{DateTime.Now:yyyyMMdd}.log");
            builder.AddProvider(new FileLoggerProvider(logFile));
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        // Core services
        services.AddSingleton<SettingsService>();
        services.AddSingleton<ChildSessionManager>();
        services.AddSingleton<EnvironmentVerifier>();
        services.AddSingleton<ProcessLauncher>();
        services.AddSingleton<ISessionInventory, WindowsSessionInventory>();
        services.AddSingleton<SessionResolver>();
        services.AddSingleton<RdpWrapperInstaller>();
        services.AddSingleton<Input.IRawInputMonitor, Input.RawInputMonitor>();
        services.AddSingleton<Input.CursorCapture>();
        services.AddSingleton<Ipc.PipeServer>();
        services.AddSingleton<Input.MouseForwarder>();
        // (PipeClient/AgentRunner are agent-mode-only; the GUI process only ever runs
        // the server side of the pipe, so they are NOT registered here.)

        return services;
    }
}
