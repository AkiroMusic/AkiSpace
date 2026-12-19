using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using AkiSpace.Common;
using AkiSpace.Controls;
using AkiSpace.Input;
using AkiSpace.Ipc;
using AkiSpace.Native;
using AkiSpace.Services;
using Microsoft.Extensions.Logging;

namespace AkiSpace.App;

/// <summary>Semantic status level for the status-row lead dots (locale-independent).</summary>
public enum StatusLevel
{
    Idle,
    InFlight,
    Good,
}

/// <summary>A status row's display text plus its semantic level.</summary>
public sealed record StatusLine(string Text, StatusLevel Level);

/// <summary>
/// Complete UI-facing connect state. The shell (WinForms or WPF) renders this
/// record verbatim; the controller never touches controls directly.
/// </summary>
public sealed record ConnectUiState(
    bool ConnectEnabled,
    bool DisconnectEnabled,
    bool TerminateEnabled,
    bool GameMouseVisible,
    bool GameMouseEnabled,
    string GameMouseText,
    bool LaunchEnabled,
    string ConnectionStatusText,
    StatusLevel ConnectionLevel);

/// <summary>
/// Framework-agnostic owner of the connect orchestration, the RDP host lifecycle,
/// agent launch/nonce management and status polling. The shell renders
/// <see cref="ConnectUiState"/> and hosts the <see cref="RdpActiveXHost"/> control.
/// </summary>
public sealed class ConnectionController
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ConnectionController> _logger;
    private readonly SettingsService _settingsService;
    private readonly ChildSessionManager _sessionManager;
    private readonly EnvironmentVerifier _environmentVerifier;
    private readonly ProcessLauncher _processLauncher;
    private readonly SessionResolver _sessionResolver;
    private readonly MouseForwarder _mouseForwarder;
    private readonly PipeServer _pipeServer;

    /// <summary>UI-thread deferral (WinForms BeginInvoke / WPF Dispatcher.BeginInvoke).</summary>
    private readonly Action<Action> _defer;
    /// <summary>Modal clone-password prompt for first Standard-RDP connect (shell-owned UI).</summary>
    private readonly Func<string?> _promptForClonePassword;
    /// <summary>Owner window for modal file dialogs (shell-owned UI).</summary>
    private readonly Func<System.Windows.Forms.IWin32Window?> _dialogOwner;

    // ---- shell bindings ----
    public event Action<ConnectUiState>? ConnectStateChanged;
    public event Action<StatusLine>? ChildSessionStatusChanged;
    public event Action<StatusLine>? WrapperStatusChanged;
    public event Action<string>? PerformanceStatusChanged;
    public event Action<bool>? TrayConnectedChanged;
    /// <summary>Raised with the new host when one is created and with null when torn down.</summary>
    public event Action<RdpActiveXHost?>? RdpHostChanged;
    public event Action? FullScreenRequested;
    public event Action? LeaveFullScreenRequested;

    private RdpActiveXHost? _rdpHost;
    private bool _closing;
    private bool _isConnected;

    // True between a ConnectAsync call and its terminal state (login complete /
    // connection failed / early return). Gates re-entrant connects and hotkey toggles.
    private bool _connecting;

    // One attempt owns the UI/session until a terminal event or an explicit
    // revoke. Every async continuation re-checks it; Disconnect/Terminate/Close
    // revoke it before touching the host, so a late login or failure from the
    // old attempt cannot mutate the successor's state.
    private readonly ConnectionAttemptRegistry _attempts = new();
    private CancellationTokenSource? _attemptCts;
    private AgentHeartbeatPublisher? _agentHeartbeat;
    private string? _agentDescriptorPath;

    // Collapse the ActiveX retry loop's repeated failure events (one per attempt,
    // ~1-2s apart) into a single dialog; distinct or later failures still notify.
    private string? _lastFailureReason;
    private long _lastFailureDialogAt;

    // A dial that neither completes nor fires OnDisconnected (observed: a wedged
    // child-session broker) would otherwise hold the UI in "connecting" forever.
    // TickCount64 (ms) deadline for the current connect; 0 = no connect in flight.
    private long _connectDeadline;
    private const int ConnectTimeoutMs = 30_000;
    // The port the current attempt dials (status args are cleared on terminal states,
    // but the failure dialog needs it for the port-mismatch diagnosis).
    private int _lastDialPort;

    // Previous GetSystemTimes sample for the 1 Hz system-CPU delta (the status
    // bar shows Task-Manager-comparable machine numbers, not this process's).
    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private bool _perfHasPrev;

    // RDP window handles snapshotted ON the UI thread (RefreshRdpHandles) so the
    // mouse-forwarder's 200 Hz poller can do pure-Win32 bounds/focus checks without
    // touching Control.Handle (a cross-thread handle access that only survives
    // because WinForms' check is debugger-only).
    private IntPtr _rdpHostHandle;
    private IntPtr _rdpInputWindowHandle;

    // Button-state mirror so every mutation can emit a complete ConnectUiState
    // (the game-mouse button's visibility is only assigned in ConnectAsync — the
    // other paths leave it untouched — so it must be tracked here).
    private bool _connectEnabled = true;
    private bool _disconnectEnabled;
    private bool _terminateEnabled;
    private bool _gameMouseVisible;
    private bool _gameMouseEnabled;
    private bool _gameMouseOn;
    private bool _launchEnabled;
    // Connection status is stored as a Loc key (+ optional format args) so a
    // language switch can re-render the current state in the new language.
    private string _statusKey = "Conn_NotConnected";
    private StatusLevel _statusLevel = StatusLevel.Idle;
    private object?[] _statusArgs = [];

    private string _cloneUsername => _settingsService.Current.CloneUsername;
    private string _clonePassword => _settingsService.Current.ClonePassword;

    public ConnectionController(
        ILoggerFactory loggerFactory,
        SettingsService settingsService,
        ChildSessionManager sessionManager,
        EnvironmentVerifier environmentVerifier,
        ProcessLauncher processLauncher,
        SessionResolver sessionResolver,
        PipeServer pipeServer,
        MouseForwarder mouseForwarder,
        Action<Action> defer,
        Func<string?> promptForClonePassword,
        Func<System.Windows.Forms.IWin32Window?> dialogOwner)
    {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ConnectionController>();
        _settingsService = settingsService;
        _sessionManager = sessionManager;
        _environmentVerifier = environmentVerifier;
        _processLauncher = processLauncher;
        _sessionResolver = sessionResolver;
        _pipeServer = pipeServer;
        _mouseForwarder = mouseForwarder;
        _defer = defer;
        _promptForClonePassword = promptForClonePassword;
        _dialogOwner = dialogOwner;
    }

    /// <summary>Mark the app as closing: stops status mutations and re-entrancy.</summary>
    public void MarkClosing()
    {
        _closing = true;
        _attempts.Revoke();
        _attemptCts?.Cancel();
    }

    // ---------------------------------------------------------------- Lifecycle

    /// <summary>
    /// Startup sequence, called by the shell after it has created its status timer
    /// and applied window styling: preset the pipe DACL for the clone account BEFORE
    /// game-mouse restore, initialize the forwarder, sweep stale nonces, and run the
    /// first status refresh.
    /// </summary>
    public void OnShellLoaded()
    {
        // Resolve the clone-account pipe DACL grant BEFORE restoring game-mouse mode:
        // SetGameMouseModeEnabled(true) starts the pipe listener, and CreateServerStream
        // bakes the pipe DACL at stream-creation time. The clone-agent launch
        // (OnRdpLoginComplete → LaunchAgentInChildSession) happens LATER, so without this
        // pre-set, a persisted GameMouseModeEnabled=true would start the very first
        // listening stream with a primary+SYSTEM-only DACL and the cross-user clone agent
        // would be denied connect at the pipe level. (The nonce needs no such ordering —
        // VerifyHandshakeAsync reads _expectedNonce per connection, not at stream create.)
        _pipeServer.SetAllowedClientSid(TryResolveCloneSid());

        _mouseForwarder.Initialize(GetRdpViewerBounds, IsRdpInputFocused);
        ApplyGameMouseSetting();

        // Settings saved from the settings window must apply live, not only after a
        // restart — the window only writes through SettingsService, nothing else
        // pushes GameMouseModeEnabled into the forwarder.
        _settingsService.Changed += OnSettingsChanged;

        SweepStaleNonceFiles();
        RefreshStatus();
    }

    /// <summary>
    /// Ensures the pipe DACL admits the clone account BEFORE the next listening
    /// stream is created (each NamedPipeServerStream bakes its ACL at creation).
    /// Both enable paths — the toolbar toggle and a settings save landing through
    /// <see cref="OnSettingsChanged"/> — must land this grant first, or a
    /// cross-user agent is denied at connect time (the ChildSession→StandardRdp
    /// live switch leaves the startup-time grant null because no clone account
    /// was configured then). Cheap local SAM lookup; a CloneUsername change takes
    /// effect from the NEXT listening stream on (the server creates one per
    /// connection) and LaunchAgentInChildSession re-resolves before every launch.
    /// </summary>
    private void EnsurePipeDaclForGameMouse()
    {
        _pipeServer.SetAllowedClientSid(TryResolveCloneSid());
    }

    /// <summary>
    /// Applies the persisted game-mouse setting to the forwarder and mirrors it into
    /// the toggle button state. Idempotent: SetGameMouseModeEnabled no-ops when the
    /// value already matches (ToggleGameMouse applies directly, then its own Update
    /// fires OnSettingsChanged — the second apply is a no-op).
    /// </summary>
    private void ApplyGameMouseSetting()
    {
        // Game mouse only functions in standard-RDP mode (the replay agent is
        // launched only there). Honoring the setting in child-session mode would
        // leave a listening pipe and a permanent "waiting for agent" status for
        // an agent that never comes.
        var enabled = _settingsService.Current.ConnectionMode != ConnectionMode.ChildSession
                      && _settingsService.Current.GameMouseModeEnabled;
        if (enabled)
            EnsurePipeDaclForGameMouse();
        _mouseForwarder.SetGameMouseModeEnabled(enabled);
        if (_gameMouseOn != enabled)
        {
            _gameMouseOn = enabled;
            ApplyState();
        }
    }

    private void OnSettingsChanged()
    {
        if (_closing) return;
        ApplyGameMouseSetting();
    }

    /// <summary>
    /// Shutdown sequence: disable game mouse, tear down the RDP host, and — only for
    /// explicit user closes, never the OS-shutdown path — optionally log off the
    /// child session.
    /// </summary>
    public void OnAppClosing(bool userInitiated)
    {
        _closing = true;
        _attempts.Revoke();
        _attemptCts?.Cancel();
        _agentHeartbeat?.Dispose();
        _agentHeartbeat = null;
        _mouseForwarder.SetGameMouseModeEnabled(false);
        TearDownRdpHost();

        // A synchronous WTS logoff must not run on the OS-shutdown or task-manager
        // kill path — only log off when the user explicitly closed/exited the app.
        if (userInitiated
            && _settingsService.Current.LogoffOnExit
            && _sessionManager.TryGetChildSessionId() is uint sid)
        {
            _sessionManager.LogoffChildSession(sid);
        }

        // Zero-residue shutdown: an agent that was launched but never consumed its
        // nonce file would otherwise leave a DACL-protected secret on disk until the
        // next startup sweep. With the pipe server dying there is nothing left that
        // can legitimately read it.
        SweepStaleNonceFiles();

        _logger.LogInformation("Connection controller shut down");
    }

    // ---------------------------------------------------------------- Connect State Machine

    public void ToggleConnect()
    {
        if (_connecting) return;
        if (_isConnected)
        {
            Disconnect();
        }
        else
        {
            _defer(() =>
            {
                try { _ = ConnectAsync(); }
                catch (Exception ex) { _logger.LogError(ex, "Connect from hotkey/tray failed"); }
            });
        }
    }

    public async Task ConnectAsync()
    {
        if (_connecting || _isConnected) return;
        // One attempt owns every later continuation. Allocated before the password
        // prompt: ShowDialog pumps the dispatcher, and a stale continuation must
        // not be able to create a host after the dialog was dismissed.
        var generation = _attempts.Begin();
        _attemptCts?.Cancel();
        _attemptCts?.Dispose();
        var attemptCts = new CancellationTokenSource();
        _attemptCts = attemptCts;
        _connecting = true;
        try
        {
            var settings = _settingsService.Current;

            // Standard-RDP mode needs the clone account's password. There is no
            // built-in default anymore; prompt on first use and persist it DPAPI-
            // protected through the settings service.
            if (settings.ConnectionMode != ConnectionMode.ChildSession
                && string.IsNullOrEmpty(settings.ClonePassword))
            {
                var password = _promptForClonePassword();
                if (!IsCurrentAttempt(generation))
                    return;
                if (string.IsNullOrEmpty(password))
                {
                    ResetConnectUi("Conn_NoPassword");
                    return;
                }
                _settingsService.Update(s => s.ClonePassword = password);
                settings = _settingsService.Current;
            }

            SetStatusText("Conn_Preparing", StatusLevel.InFlight);

            // Standard-RDP mode honors the settings override (a custom listener port);
            // child-session mode ALWAYS dials the OS-configured port — the broker is
            // bound to the system's own RDP-Tcp configuration, and a stale settings
            // override would dial a port the broker never listens on.
            var port = settings.ConnectionMode == ConnectionMode.ChildSession
                ? _sessionManager.GetConfiguredRdpPort()
                : settings.RdpPort is > 0 and not 3389
                    ? settings.RdpPort
                    : _sessionManager.GetConfiguredRdpPort();

            if (settings.ConnectionMode != ConnectionMode.ChildSession
                && !await _sessionManager.IsRdpListenerActiveAsync(attemptCts.Token, port))
            {
                if (!IsCurrentAttempt(generation)) return;
                System.Windows.Forms.MessageBox.Show(
                    Loc.T("Box_ListenerDown"),
                    "AkiSpace", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Warning);
                ResetConnectUi("Conn_RdpNotReady");
                return;
            }

            // The probe can take seconds; a Disconnect/Terminate/Close during it
            // revoked this attempt. Never create a host (or tear down a successor's)
            // after that point.
            if (!IsCurrentAttempt(generation)) return;

            TearDownRdpHost();
            if (!IsCurrentAttempt(generation)) return;

            var host = new RdpActiveXHost(_loggerFactory.CreateLogger<RdpActiveXHost>())
            {
                AttemptId = generation,
            };
            _rdpHost = host;
            host.LoginCompleted += OnRdpLoginComplete;
            host.ConnectionFailed += OnRdpConnectionFailed;
            host.RequestedGoFullScreen += OnRdpRequestFullScreen;
            host.RequestedLeaveFullScreen += OnRdpRequestLeaveFullScreen;
            RdpHostChanged?.Invoke(host);

            host.CreateControl();

            SetStatusText("Conn_Connecting", StatusLevel.InFlight, $"127.0.0.1:{port}");
            // Arm the connect timeout: a wedged broker (or any dial that neither
            // completes nor fires OnDisconnected) must not hold the UI forever.
            _lastDialPort = port;
            _connectDeadline = Environment.TickCount64 + ConnectTimeoutMs;

            var request = new ConnectionRequest(
                generation,
                settings.ConnectionMode == ConnectionMode.ChildSession,
                settings.DesktopWidth,
                settings.DesktopHeight,
                settings.ColorDepth,
                port,
                settings.SmartSizing,
                settings.SendSystemShortcutsToRemote,
                settings.AudioRedirected,
                _cloneUsername,
                _clonePassword);

            _defer(() => _defer(() => Dial(host, request, generation)));

            _connectEnabled = false;
            _disconnectEnabled = true;
            _terminateEnabled = true;
            var enableGameMouse = settings.ConnectionMode != ConnectionMode.ChildSession;
            _gameMouseEnabled = enableGameMouse;
            _gameMouseVisible = enableGameMouse;
            _launchEnabled = true;
            ApplyState();
            // Deliberately NO optimistic _isConnected=true here: the connect actually
            // happens in the deferred BeginInvoke above (or its early-return paths).
            // The real state lands via OnRdpLoginComplete and the RefreshStatus poll.
        }
        catch (Exception ex)
        {
            if (!IsCurrentAttempt(generation)) return;
            _logger.LogError(ex, "Connect failed");
            ResetConnectUi("Conn_Failed");
            System.Windows.Forms.MessageBox.Show(Loc.F("Box_ConnectFailed", ex.Message), Loc.T("Box_ConnectFailTitle"),
                System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error);
        }
    }

    /// <summary>True while this attempt is still the one allowed to mutate state.</summary>
    private bool IsCurrentAttempt(long generation) =>
        !_closing && _attempts.IsCurrent(generation);

    /// <summary>
    /// Issues the dial from the deferred dispatcher callback. Re-checks ownership
    /// immediately before touching the captured host so an old queued callback can
    /// never drive a successor's ActiveX control.
    /// </summary>
    private void Dial(RdpActiveXHost host, ConnectionRequest request, long generation)
    {
        if (!IsCurrentAttempt(generation)
            || !ReferenceEquals(host, _rdpHost)
            || host.IsDisposed)
        {
            _logger.LogDebug("Discarding stale connect continuation for attempt {Attempt}", generation);
            return;
        }

        try
        {
            if (request.ChildSession)
            {
                var hookCheck = _environmentVerifier.CheckRdpWrapperHook();
                if (!hookCheck.Pass)
                {
                    _logger.LogWarning("RDP Wrapper hook detected; child session will fail: {Detail}", hookCheck.Detail);
                    System.Windows.Forms.MessageBox.Show(
                        Loc.T("Box_WrapperConflict"),
                        Loc.T("Box_WrapperConflictTitle"),
                        System.Windows.Forms.MessageBoxButtons.OK,
                        System.Windows.Forms.MessageBoxIcon.Warning);
                    ResetConnectUi("Conn_WrapperConflict");
                    return;
                }

                var enableResult = _sessionManager.EnableChildSessions();
                _logger.LogInformation("WTSEnableChildSessions(true) before connect returned {Result}", enableResult);

                host.ConnectToChildSession(
                    request.Width, request.Height, request.ColorDepth,
                    request.Port, request.SmartSizing,
                    request.SendSystemShortcuts, request.AudioRedirected);
            }
            else
            {
                host.Connect(
                    request.Width, request.Height, request.ColorDepth,
                    request.Port, request.SmartSizing,
                    request.SendSystemShortcuts, request.AudioRedirected,
                    userName: request.UserName, password: request.Password,
                    useChildSession: false);
            }
        }
        catch (Exception ex)
        {
            // Routed through the normal reset — letting it escape would leave
            // the UI in a half-connected state. A revoked attempt is ignored.
            _logger.LogError(ex, "Deferred connect body failed");
            if (IsCurrentAttempt(generation))
                ResetConnectUi("Conn_Failed");
        }
    }

    /// <summary>
    /// Restores the buttons/status after a connect attempt ends without a session
    /// (early return, connect exception, or reported connection failure).
    /// </summary>
    private void ResetConnectUi(string statusKey)
    {
        _attempts.Revoke();
        _attemptCts?.Cancel();
        _connecting = false;
        _isConnected = false;
        Volatile.Write(ref _connectDeadline, 0);
        _connectEnabled = true;
        _disconnectEnabled = false;
        _terminateEnabled = false;
        _gameMouseEnabled = false;
        _gameMouseOn = false;
        _launchEnabled = false;
        SetStatusText(statusKey);
        TrayConnectedChanged?.Invoke(false);
    }

    /// <summary>
    /// Removes and disposes the current RDP ActiveX host. Controls.Clear() does NOT
    /// dispose children — without an explicit Dispose the AxHost, the MSTSC COM
    /// object behind it and its event sink would leak until process exit.
    /// </summary>
    private void TearDownRdpHost()
    {
        _rdpHostHandle = IntPtr.Zero;
        _rdpInputWindowHandle = IntPtr.Zero;
        if (_rdpHost is null) return;
        var host = _rdpHost;
        _rdpHost = null;
        host.LoginCompleted -= OnRdpLoginComplete;
        host.ConnectionFailed -= OnRdpConnectionFailed;
        host.RequestedGoFullScreen -= OnRdpRequestFullScreen;
        host.RequestedLeaveFullScreen -= OnRdpRequestLeaveFullScreen;
        RdpHostChanged?.Invoke(null);
        try
        {
            host.DisconnectSession();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "RDP host disconnect during teardown failed (continuing to dispose)");
        }
        host.Dispose();
    }

    public void Disconnect()
    {
        // Revoke FIRST: the host's later OnDisconnected/OnLoginComplete callbacks
        // carry the old attempt id and must be ignored. Cancelling the attempt CTS
        // also aborts a listener probe still in flight.
        _attempts.Revoke();
        _attemptCts?.Cancel();
        _agentHeartbeat?.Dispose();
        _agentHeartbeat = null;
        _rdpHost?.DisconnectSession();
        _connectEnabled = true;
        _disconnectEnabled = false;
        _terminateEnabled = false;
        _gameMouseEnabled = false;
        _gameMouseOn = false;
        _launchEnabled = false;
        _mouseForwarder.SetGameMouseModeEnabled(false);
        SetStatusText("Conn_Disconnected");
        _connecting = false;
        _isConnected = false;
        Volatile.Write(ref _connectDeadline, 0);
        TrayConnectedChanged?.Invoke(false);
    }

    public void TerminateChildSession()
    {
        var sid = _sessionManager.TryGetChildSessionId();
        if (sid is null)
        {
            System.Windows.Forms.MessageBox.Show(Loc.T("Box_NoChildSession"), "AkiSpace",
                System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Information);
            return;
        }
        var confirm = System.Windows.Forms.MessageBox.Show(
            Loc.F("Box_TerminateConfirm", sid.Value),
            "AkiSpace", System.Windows.Forms.MessageBoxButtons.YesNo, System.Windows.Forms.MessageBoxIcon.Question);
        if (confirm != System.Windows.Forms.DialogResult.Yes) return;

        _attempts.Revoke();
        _attemptCts?.Cancel();
        _agentHeartbeat?.Dispose();
        _agentHeartbeat = null;
        if (_sessionManager.LogoffChildSession(sid.Value))
        {
            TearDownRdpHost();
            _connectEnabled = true;
            _disconnectEnabled = false;
            _terminateEnabled = false;
            _gameMouseEnabled = false;
            _gameMouseOn = false;
            _launchEnabled = false;
            _mouseForwarder.SetGameMouseModeEnabled(false);
            SetStatusText("Conn_Terminated");
            _connecting = false;
            _isConnected = false;
            TrayConnectedChanged?.Invoke(false);
        }
        else
        {
            SetStatusText("Conn_TerminateFailed");
        }
    }

    public void ToggleGameMouse()
    {
        // No agent-connection prerequisite: the pipe server must be LISTENING before
        // the replay agent can complete its nonce handshake, and the agent only comes
        // up after RDP login. Requiring IsAgentConnected here was a circular
        // dependency — the agent retried forever against a silent pipe, and the only
        // escape was pre-ticking the setting and restarting the app. Enabling now
        // just starts the listener; the agent connects when it appears (the status
        // row shows "waiting for agent" in the meantime).
        var enabled = _mouseForwarder.IsGameMouseModeEnabled;
        if (!enabled)
        {
            // The clone-account grant must be in the pipe DACL BEFORE the next
            // listening stream is created (stream-creation bakes the ACL), or a
            // cross-user agent is denied at connect time.
            EnsurePipeDaclForGameMouse();
        }
        _mouseForwarder.SetGameMouseModeEnabled(!enabled);
        _gameMouseOn = !enabled;
        _settingsService.Update(s => s.GameMouseModeEnabled = !enabled);
        ApplyState();
    }

    /// <summary>Sets the connection status line from a Loc key (optionally with format
    /// args), so a language switch can re-render the current state in the new language.</summary>
    public void SetStatusText(string statusKey, StatusLevel level = StatusLevel.Idle, params object?[] args)
    {
        _statusKey = statusKey;
        _statusLevel = level;
        _statusArgs = args;
        ApplyState();
    }

    /// <summary>Re-emits the mirrored UI state; called after a language switch.</summary>
    public void RefreshTexts() => ApplyState();

    private void ApplyState()
    {
        ConnectStateChanged?.Invoke(new ConnectUiState(
            _connectEnabled, _disconnectEnabled, _terminateEnabled,
            _gameMouseVisible, _gameMouseEnabled,
            Loc.T(_gameMouseOn ? "Main_GameMouseOn" : "Main_GameMouse"),
            _launchEnabled,
            _statusArgs.Length == 0 ? Loc.T(_statusKey) : Loc.F(_statusKey, _statusArgs),
            _statusLevel));
    }

    // ---------------------------------------------------------------- Agent Launch

    private async Task LaunchAgentInChildSessionAsync(long generation)
    {
        try
        {
            if (!_attempts.IsGenerationCurrent(generation)) return;
            var nonce = new byte[32];
            System.Security.Cryptography.RandomNumberGenerator.Fill(nonce);

            var exePath = Environment.ProcessPath
                ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (exePath is null)
            {
                _logger.LogWarning("Cannot determine exe path for agent launch");
                return;
            }

            var sid = _sessionResolver.Resolve(_settingsService.Current.ConnectionMode, _cloneUsername);
            if (sid is null)
            {
                _logger.LogWarning("No target session id — agent not launched");
                return;
            }

            // Reconfigure BEFORE launch: this revokes any agent authenticated with
            // the previous nonce. Merely replacing the field would leave the old
            // agent holding the single pipe instance forever.
            await _pipeServer.ReconfigureAsync(nonce, TryResolveCloneSid()).ConfigureAwait(false);
            if (!_attempts.IsGenerationCurrent(generation))
            {
                CleanupAgentHandoff();
                return;
            }

            var launchId = Guid.NewGuid().ToString("N");
            var descriptorPath = Path.Combine(NonceDirectory(), $"launch_{launchId}.json");
            var heartbeatPath = Path.Combine(NonceDirectory(), $"heartbeat_{launchId}.bin");
            var owner = Process.GetCurrentProcess();
            var descriptor = new AgentLaunchDescriptor(
                AgentLaunchDescriptor.CurrentVersion,
                _pipeServer.PipeName,
                Convert.ToBase64String(nonce),
                owner.Id,
                owner.StartTime.ToUniversalTime().Ticks,
                sid.Value,
                launchId,
                heartbeatPath);

            var descriptorBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(descriptor);
            if (!WriteProtectedFile(descriptorPath, descriptorBytes))
            {
                _logger.LogWarning("Failed to write protected launch descriptor; agent not launched");
                return;
            }

            _agentDescriptorPath = descriptorPath;
            _agentHeartbeat?.Dispose();
            _agentHeartbeat = new AgentHeartbeatPublisher(heartbeatPath);

            // The descriptor path is inside a quoted argument; it contains only
            // [A-Za-z0-9_-] because launchId is a GUID and the directory is fixed.
            var args = $"--agent --launch-file \"{descriptorPath}\"";
            var launchResult = await Task.Run(
                () => _processLauncher.LaunchInChildSession(exePath, sid.Value, args)).ConfigureAwait(false);

            if (!_attempts.IsGenerationCurrent(generation))
            {
                // Disconnect/Terminate/close won the race while the task was being
                // registered. Remove the handoff; the launcher's sweeper removes a
                // task that was already accepted.
                CleanupAgentHandoff();
                return;
            }

            if (launchResult.Started)
            {
                _logger.LogInformation("Agent launched in child session {Sid} (protected descriptor + heartbeat)", sid.Value);
                SetStatusText("Conn_ConnectedAgent", StatusLevel.Good);
            }
            else if (launchResult.Status == LaunchStatus.Pending)
            {
                // The task was accepted but not observed yet. Keep the descriptor and
                // heartbeat: the agent may still start, and deleting them now would
                // guarantee its failure.
                _logger.LogWarning("Agent launch pending in child session {Sid} (task {Task})", sid.Value, launchResult.TaskName);
                SetStatusText("Conn_GameMouseWaiting", StatusLevel.InFlight);
            }
            else
            {
                _logger.LogWarning("Agent launch failed in child session {Sid}: {Error}", sid.Value, launchResult.Error);
                CleanupAgentHandoff();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to launch agent in child session");
            CleanupAgentHandoff();
        }
    }

    /// <summary>Removes a handoff the agent will never consume.</summary>
    private void CleanupAgentHandoff()
    {
        _agentHeartbeat?.Dispose();
        _agentHeartbeat = null;
        var path = _agentDescriptorPath;
        _agentDescriptorPath = null;
        if (path is not null)
        {
            try { File.Delete(path); } catch { /* best-effort */ }
        }
    }

    /// <summary>
    /// Writes a DACL-restricted handoff file (launch descriptor or nonce) whose
    /// ACL grants the current identity + SYSTEM + (standard-RDP) the clone account,
    /// so the separately-launched agent can read it while unrelated local users
    /// cannot. The DACL is applied to the already-open exclusive handle BEFORE any
    /// bytes are written, closing the write-then-tighten window.
    /// </summary>
    private bool WriteProtectedFile(string path, byte[] content)
    {
        try
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var identity = WindowsIdentity.GetCurrent();
            security.AddAccessRule(new FileSystemAccessRule(
                identity.User!,
                FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.Read, InheritanceFlags.None,
                PropagationFlags.None, AccessControlType.Allow));
            foreach (var sid in ResolveNonceFileSids())
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    sid, FileSystemRights.Read | FileSystemRights.Delete, InheritanceFlags.None,
                    PropagationFlags.None, AccessControlType.Allow));
            }

            // .NET 8 dropped the FileStream(FileSecurity) ctor, so we tighten the
            // DACL on the already-open exclusive handle and only then write bytes.
            using (var fs = new FileStream(
                path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096))
            {
                fs.SetAccessControl(security);
                fs.Write(content, 0, content.Length);
                fs.Flush(flushToDisk: true);
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to secure handoff file {Path}", path);
            try { File.Delete(path); } catch { /* best-effort */ }
            return false;
        }
    }

    /// <summary>%PROGRAMDATA%\AkiSpace, created if absent. Traversable+readable by the Users group by inheritance.</summary>
    private static string NonceDirectory()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "AkiSpace");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Deletes leftover nonce files from previous runs at startup. Normally the agent
    /// consumes (read+delete) the file, but a launch that never got that far (crashed
    /// or silently-skipped RunEx) would otherwise orphan a DACL-protected secret on
    /// disk forever. At shell load no handshake can be in flight, so everything
    /// matching the pattern is stale.
    /// </summary>
    private void SweepStaleNonceFiles()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(NonceDirectory(), "*"))
            {
                var name = Path.GetFileName(file);
                if (!name.StartsWith("nonce_", StringComparison.Ordinal)
                    && !name.StartsWith("launch_", StringComparison.Ordinal)
                    && !name.StartsWith("heartbeat_", StringComparison.Ordinal))
                {
                    continue;
                }
                try
                {
                    File.Delete(file);
                    _logger.LogInformation("Deleted stale nonce file {File}", file);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not delete stale nonce file {File}", file);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Nonce directory sweep failed");
        }
    }

    /// <summary>
    /// Extra SIDs the nonce file must be readable by — currently the configured clone account
    /// (standard-RDP mode). Returns empty for child-session mode (same user) or when the
    /// account cannot be translated to a SID.
    /// </summary>
    private IEnumerable<SecurityIdentifier> ResolveNonceFileSids()
    {
        var sid = TryResolveCloneSid();
        if (sid is not null) yield return sid;
    }

    /// <summary>Resolves the configured clone account to a SID, or null (same-user/unresolvable).</summary>
    private SecurityIdentifier? TryResolveCloneSid()
    {
        try
        {
            if (_settingsService.Current.ConnectionMode == ConnectionMode.ChildSession)
                return null; // agent runs as the current user — no extra grant needed

            var user = _settingsService.Current.CloneUsername;
            if (string.IsNullOrWhiteSpace(user)) return null;

            // Try the qualified form first (MACHINE\user for plain names, or the
            // DOMAIN\user / UPN exactly as given), then fall back to an unqualified
            // lookup which succeeds for domain-joined / MSA identities the local
            // SAM cannot resolve. Fail-closed (null + warning) if neither works.
            var candidates = user.Contains('\\') || user.Contains('@')
                ? new[] { new NTAccount(user) }
                : new[] { new NTAccount(Environment.MachineName, user), new NTAccount(user) };

            foreach (var account in candidates)
            {
                try
                {
                    if (account.Translate(typeof(SecurityIdentifier)) is SecurityIdentifier sid)
                        return sid;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "SID lookup failed for account form '{Account}'", account.Value);
                }
            }
            // Every candidate form failed to translate — surface it at Warning level so the
            // fail-closed degradation is never silent (per-candidate Debug logs alone are not
            // enough to diagnose a broken agent connection later).
            _logger.LogWarning("Could not resolve clone account '{User}' to a SID; agent may fail to read the nonce file in standard-RDP mode", _cloneUsername);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve clone account '{User}' to a SID; agent may fail to read the nonce file in standard-RDP mode", _cloneUsername);
            return null;
        }
    }

    public void LaunchProgramInChildSession()
    {
        var sid = _sessionResolver.Resolve(_settingsService.Current.ConnectionMode, _cloneUsername);
        if (sid is null)
        {
            System.Windows.Forms.MessageBox.Show(Loc.T("Box_ConnectFirst"), "AkiSpace",
                System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Information);
            return;
        }
        using var ofd = new System.Windows.Forms.OpenFileDialog
        {
            Title = Loc.T("Set_DlgTitle"),
            Filter = Loc.T("Set_DlgFilter"),
        };
        if (ofd.ShowDialog(_dialogOwner()) != System.Windows.Forms.DialogResult.OK) return;

        // LaunchInChildSession polls the task state for up to ~2 s — keep that off
        // the UI thread (same pattern as the agent/auto-launch paths).
        var fileName = ofd.FileName;
        var sessionId = sid.Value;
        SetStatusText("Conn_Launching", StatusLevel.InFlight, Path.GetFileName(fileName));
        _ = Task.Run(() =>
        {
            try
            {
                var result = _processLauncher.LaunchInChildSession(fileName, sessionId);
                if (result.Accepted)
                {
                    _defer(() => SetStatusText("Conn_Launched", StatusLevel.Good,
                        Path.GetFileName(fileName), sessionId));
                }
                else
                {
                    _defer(() =>
                    {
                        SetStatusText("Conn_LaunchFailed");
                        System.Windows.Forms.MessageBox.Show(Loc.T("Box_LaunchFail"), "AkiSpace",
                            System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error);
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Manual launch in child session failed");
            }
        });
    }

    // ---------------------------------------------------------------- RDP Events

    private void OnRdpLoginComplete(long attempt)
    {
        if (_closing) return;
        // A login delivered after Disconnect/Terminate/close belongs to a revoked
        // attempt. Acting on it would resurrect the session, launch the agent and
        // run the auto-launch program after the user already cancelled.
        if (!_attempts.IsCurrent(attempt))
        {
            _logger.LogInformation("Ignoring login completion from revoked attempt {Attempt}", attempt);
            return;
        }
        _logger.LogInformation("RDP login complete event");
        _attempts.Complete(attempt);
        Volatile.Write(ref _connectDeadline, 0);
        _statusKey = "Conn_Ready";
        _statusLevel = StatusLevel.Good;
        _statusArgs = [];
        _gameMouseEnabled = true;
        _connecting = false;
        _isConnected = true;
        ApplyState();
        TrayConnectedChanged?.Invoke(true);

        _defer(() => _rdpHost?.TryFocusRdpInputWindow());

        // Agent launch resolves the clone-account SID (potentially a network lookup)
        // and performs several Task Scheduler COM calls — keep both off the UI thread.
        if (_settingsService.Current.ConnectionMode != ConnectionMode.ChildSession)
        {
            _ = Task.Run(async () =>
            {
                try { await LaunchAgentInChildSessionAsync(attempt).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogError(ex, "Agent launch failed"); }
            });
        }

        var launchPath = _settingsService.Current.LaunchProgramPath;
        if (!string.IsNullOrWhiteSpace(launchPath))
        {
            var sid = _sessionResolver.Resolve(_settingsService.Current.ConnectionMode, _cloneUsername);
            if (sid.HasValue)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        if (!_attempts.IsGenerationCurrent(attempt))
                        {
                            _logger.LogInformation("Auto-launch skipped: attempt {Attempt} was revoked", attempt);
                            return;
                        }
                        var result = _processLauncher.LaunchInChildSession(launchPath, sid.Value);
                        if (result.Accepted)
                            _logger.LogInformation("Auto-launched {Exe} in child session {Sid} ({Status})", launchPath, sid.Value, result.Status);
                        else
                            _logger.LogWarning("Auto-launch failed for {Exe} in child session {Sid}: {Error}", launchPath, sid.Value, result.Error);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Auto-launch threw for {Exe}", launchPath);
                    }
                });
            }
            else
            {
                _logger.LogInformation("Auto-launch skipped: no child session id available");
            }
        }
    }

    private void OnRdpConnectionFailed(long attempt, string reason)
    {
        if (_closing) return;
        // Attempt identity replaced the old 5-second timestamp window: a new
        // attempt failing fast after a user disconnect is a real failure and must
        // be surfaced, while the old attempt's disconnect callback is ignored.
        // Gating on the GENERATION (not IsCurrent) keeps that filter and additionally
        // surfaces a completed-but-not-revoked attempt's failure: after Complete
        // releases ownership at login, a mid-session disconnect is the session's
        // death and must reset the UI, exactly as the pre-identity baseline did. A
        // revoked attempt (Disconnect/Terminate/close advanced the generation) is
        // still ignored, and ResetConnectUi's Revoke then invalidates the
        // agent/auto-launch continuations gated on IsGenerationCurrent.
        if (!_attempts.IsGenerationCurrent(attempt))
        {
            _logger.LogInformation("Ignoring failure from revoked attempt {Attempt}: {Reason}", attempt, reason);
            return;
        }
        _logger.LogWarning("RDP connection failed: {Reason}", reason);
        Volatile.Write(ref _connectDeadline, 0);
        ResetConnectUi("Conn_Failed");

        // The ActiveX connect helper fires ConnectionFailed once per retry attempt
        // (typically 3, a few seconds apart). Collapse them into one dialog so the
        // user doesn't dismiss a stack of identical message boxes.
        var now = Environment.TickCount64;
        if (reason == _lastFailureReason && now - _lastFailureDialogAt < 15000) return;
        _lastFailureReason = reason;
        _lastFailureDialogAt = now;
        // Enrich the dialog with the two facts that most often explain a failed
        // child-session dial: a wrapper hook on TermService, and the port actually
        // dialed vs. the OS-configured one.
        var hook = _environmentVerifier.CheckRdpWrapperHook();
        var osPort = _sessionManager.GetConfiguredRdpPort();
        var portMatch = _lastDialPort == osPort;
        var enriched = reason + "\n" + Loc.T("Conn_DiagHeader") + "\n"
            + "  " + Loc.F("Conn_DiagHook", hook.Pass ? Loc.T("Conn_DiagNone") : hook.Detail) + "\n"
            + "  " + Loc.F("Conn_DiagPort", _lastDialPort, osPort,
                Loc.T(portMatch ? "Conn_DiagPortMatch" : "Conn_DiagPortMismatch"));
        System.Windows.Forms.MessageBox.Show(enriched, Loc.T("Box_ConnectFailTitle"),
            System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Warning);
    }

    private void OnRdpRequestFullScreen()
    {
        if (_closing) return;
        _logger.LogInformation("Remote requested fullscreen");
        FullScreenRequested?.Invoke();
    }

    private void OnRdpRequestLeaveFullScreen()
    {
        if (_closing) return;
        _logger.LogInformation("Remote requested leave fullscreen");
        LeaveFullScreenRequested?.Invoke();
    }

    // ---------------------------------------------------------------- Status Refresh

    /// <summary>Called once per second by the shell's UI-thread timer.</summary>
    public void RefreshStatus()
    {
        if (_closing) return;

        try
        {
            var sid = _sessionManager.TryGetChildSessionId();
            ChildSessionStatusChanged?.Invoke(sid.HasValue
                ? new StatusLine(Loc.F("Child_Active", sid.Value), StatusLevel.Good)
                : new StatusLine(Loc.T("Child_None"), StatusLevel.Idle));

            WrapperStatusChanged?.Invoke(_sessionManager.IsRdpWrapperInstalled()
                ? new StatusLine(Loc.T("Wrap_Installed"), StatusLevel.Good)
                : new StatusLine(Loc.T("Wrap_NotInstalled"), StatusLevel.Idle));

            if (_rdpHost != null)
            {
                RefreshRdpHandles();
                // Only the host owned by the current attempt may contribute state.
                // A host retained across Disconnect carries the old attempt id and
                // must not flicker the UI back to "connected".
                var hostCurrent = _rdpHost.AttemptId == _attempts.CurrentGeneration;
                var phase = hostCurrent
                    ? _rdpHost.GetConnectionPhase()
                    : RdpConnectionPhase.Disconnected;
                var connected = phase == RdpConnectionPhase.Connected;
                var deadline = Volatile.Read(ref _connectDeadline);
                if (_connecting && connected && hostCurrent)
                {
                    // Login completed between events — lift the in-flight gate here so
                    // the poll's own status assignment below is consistent with state.
                    _connecting = false;
                }
                if (_connecting && deadline != 0 && Environment.TickCount64 > deadline)
                {
                    // The dial never completed and never fired OnDisconnected (wedged
                    // broker, or a control parked in the "establishing" phase) — tear
                    // the attempt down and surface a terminal state instead of holding
                    // "connecting" forever. Phase 2 must never clear the deadline.
                    _logger.LogWarning("Connect timed out after {Seconds}s (no login event, phase={Phase})",
                        ConnectTimeoutMs / 1000, phase);
                    Volatile.Write(ref _connectDeadline, 0);
                    ResetConnectUi("Conn_Timeout");
                    TearDownRdpHost();
                    return;
                }
                // While connecting, the in-flight status ("connecting to …", amber dot)
                // must stand: MSTSC reports phase 2 for the whole negotiation and the
                // poll would otherwise overwrite it with "not connected".
                var pollOverwriteAllowed = !_connecting;
                if (pollOverwriteAllowed)
                {
                    if (connected && _mouseForwarder.IsGameMouseModeEnabled && !_mouseForwarder.IsAgentConnected)
                    {
                        // Game mouse is on but the replay agent has not completed its
                        // handshake yet (first enable, or the agent is still coming
                        // up) — say so instead of a bare "connected" that hides the
                        // missing half of the feature.
                        _statusKey = "Conn_GameMouseWaiting";
                        _statusLevel = StatusLevel.InFlight;
                    }
                    else
                    {
                        _statusKey = connected ? "Conn_Connected" : "Conn_NotConnected";
                        _statusLevel = connected ? StatusLevel.Good : StatusLevel.Idle;
                    }
                    _statusArgs = [];
                    _isConnected = connected;
                    ApplyState();
                    TrayConnectedChanged?.Invoke(connected);
                }
            }
            else if (!_connecting && Volatile.Read(ref _connectDeadline) != 0)
            {
                Volatile.Write(ref _connectDeadline, 0);
            }

            if (_settingsService.Current.ShowPerformance)
            {
                // Task-Manager-comparable machine numbers: system CPU% from the
                // GetSystemTimes delta between 1 Hz polls, memory from
                // GlobalMemoryStatusEx. (The old readout showed THIS process's
                // lifetime-average CPU and working set — users compared it against
                // Task Manager and rightly found the numbers didn't match.)
                if (GetSystemTimes(out var idle, out var kernel, out _))
                {
                    var cpuUsage = 0.0;
                    if (_perfHasPrev)
                    {
                        // kernel time includes idle + user, so busy = kernel - idle
                        var kernelDelta = kernel - _prevKernelTime;
                        var idleDelta = idle - _prevIdleTime;
                        if (kernelDelta > 0)
                            cpuUsage = (double)(kernelDelta - idleDelta) / kernelDelta * 100.0;
                    }
                    _prevIdleTime = idle;
                    _prevKernelTime = kernel;
                    _perfHasPrev = true;

                    var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                    var memText = Loc.T("Perf_NA");
                    if (GlobalMemoryStatusEx(ref mem))
                    {
                        var usedGB = (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0;
                        var totalGB = mem.ullTotalPhys / 1073741824.0;
                        memText = $"{mem.dwMemoryLoad}% ({usedGB:F1}/{totalGB:F1} GB)";
                    }
                    PerformanceStatusChanged?.Invoke(Loc.F("Perf_Status", $"{cpuUsage:F0}", memText));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RefreshStatus error");
        }
    }

    // ---------------------------------------------------------------- Forwarder Callbacks

    /// <summary>
    /// Refreshes the forwarder-facing window handles. MUST run on the UI thread
    /// (RefreshStatus calls it once per second): reading Control.Handle and discovering
    /// the RDP input capture window are only safe here. The poller thread consumes the
    /// published values with a Win32 liveness check, so a ≤1 s stale handle after a
    /// teardown degrades to a missed frame, never a crash.
    /// </summary>
    private void RefreshRdpHandles()
    {
        if (_rdpHost is null || _rdpHost.IsDisposed)
        {
            _rdpHostHandle = IntPtr.Zero;
            _rdpInputWindowHandle = IntPtr.Zero;
            return;
        }
        _rdpHostHandle = _rdpHost.Handle;
        _rdpInputWindowHandle = _rdpHost.GetInputCaptureWindowHandle();
    }

    private User32.RECT GetRdpViewerBounds()
    {
        var hwnd = Volatile.Read(ref _rdpHostHandle);
        if (hwnd == IntPtr.Zero || !User32.IsWindow(hwnd))
            return default;
        User32.GetWindowRect(hwnd, out var rect);
        return rect;
    }

    private bool IsRdpInputFocused()
    {
        var hwnd = Volatile.Read(ref _rdpInputWindowHandle);
        return RdpActiveXHost.IsWindowFocused(hwnd);
    }

    // ---- system performance readout (kernel32) ----

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);
}
