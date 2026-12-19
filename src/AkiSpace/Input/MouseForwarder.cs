using System.Diagnostics;
using AkiSpace.Ipc;
using AkiSpace.Native;
using Microsoft.Extensions.Logging;

namespace AkiSpace.Input;

/// <summary>
/// The game-mouse forwarding engine. Captures relative mouse deltas from the
/// raw input monitor on the primary desktop, accumulates them with a short
/// flush interval (flushing immediately on direction reversal), sends batches
/// over the named pipe to the child session, and manages cursor capture
/// (clip + hide) gated on the child's confirmation — the BetterGI architecture.
/// </summary>
public sealed class MouseForwarder : IDisposable
{
    /// <summary>Accumulation window before flushing a batch.</summary>
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(10);

    private readonly ILogger<MouseForwarder> _logger;
    private readonly IRawInputMonitor _rawInputMonitor;
    private readonly CursorCapture _cursorCapture;
    private readonly PipeServer _pipeServer;
    private Func<User32.RECT>? _getCaptureBounds;
    private Func<bool>? _isRdpFocused;

    private readonly object _gate = new();
    private IDisposable? _subscription;
    private ulong _sequence;
    private long _accumulatedX;
    private long _accumulatedY;
    private long _accumulationStartedAt;
    private long _lastSampleTicks;
    private int _altPressedMask;
    private bool _gameMouseModeEnabled;
    private bool _forwardingActive;
    private bool _noAgentWarned;
    // Latched when the agent reports a batch it could not inject (SendInput
    // blocked). While set, forwarding stays OFF and the cursor stays released —
    // otherwise the 5 ms poll would immediately re-capture a cursor whose input
    // goes nowhere, cycling release/re-capture around a dead pipe.
    private bool _agentInputBlocked;
    private PipeConnection? _primaryConnection;
    private OutboundBatchQueue? _sender;
    private System.Threading.Timer? _pollTimer;
    private int _disposed;

    /// <summary>
    /// Creates the forwarder. Call <see cref="Initialize"/> before enabling
    /// game-mouse mode.
    /// </summary>
    /// <remarks>
    /// Replay lives in <see cref="Services.AgentRunner"/> (child session). This class is
    /// the primary-session capture/forward engine; it does not consume pipe batches.
    /// </remarks>
    public MouseForwarder(
        ILogger<MouseForwarder> logger,
        IRawInputMonitor rawInputMonitor,
        CursorCapture cursorCapture,
        PipeServer pipeServer)
    {
        _logger = logger;
        _rawInputMonitor = rawInputMonitor;
        _cursorCapture = cursorCapture;
        _pipeServer = pipeServer;

        _pipeServer.ClientConnected += OnClientConnected;
    }

    /// <summary>
    /// Wires the UI-provided callbacks. <paramref name="getCaptureBounds"/> returns the
    /// screen-space rectangle of the RDP viewer window; <paramref name="isRdpFocused"/>
    /// tells whether the RDP input window currently has focus.
    /// </summary>
    public void Initialize(Func<User32.RECT> getCaptureBounds, Func<bool> isRdpFocused)
    {
        _getCaptureBounds = getCaptureBounds;
        _isRdpFocused = isRdpFocused;
    }

    /// <summary>True when game-mouse forwarding is enabled and running.</summary>
    public bool IsGameMouseModeEnabled
    {
        get { lock (_gate) return _gameMouseModeEnabled; }
    }

    /// <summary>True when the pipeline is actively capturing + forwarding.</summary>
    public bool IsForwardingActive
    {
        get { lock (_gate) return _forwardingActive; }
    }

    /// <summary>True when the cursor is currently clipped/hidden.</summary>
    public bool IsCursorCaptured => _cursorCapture.IsCapturing;

    /// <summary>True when the replay agent (child side) is connected to the pipe.</summary>
    public bool IsAgentConnected
    {
        get { lock (_gate) return _primaryConnection != null && _primaryConnection.IsConnected; }
    }

    /// <summary>
    /// True after the agent reported a batch it could not inject (Handled=false).
    /// Forwarding stays disabled until a fresh agent connection or an explicit
    /// re-enable — see <see cref="SetGameMouseModeEnabled"/>.
    /// </summary>
    public bool IsAgentInputBlocked
    {
        get { lock (_gate) return _agentInputBlocked; }
    }

    /// <summary>
    /// Enables or disables game-mouse forwarding. The pipe server keeps LISTENING in
    /// both states: stopping it would disconnect (and terminate) the already-running
    /// replay agent, and nothing re-launches the agent mid-session — an ON/OFF/ON
    /// cycle would then never forward again. Disabling only stops consuming input
    /// and releases the cursor; the agent connection stays alive across toggles.
    /// </summary>
    public void SetGameMouseModeEnabled(bool enabled)
    {
        IDisposable? subscriptionToDispose = null;
        System.Threading.Timer? timerToDispose = null;
        var releaseCursor = false;

        lock (_gate)
        {
            if (_disposed != 0) return;
            if (_gameMouseModeEnabled == enabled) return;

            _gameMouseModeEnabled = enabled;
            _logger.LogInformation("Game mouse mode {State}", enabled ? "ON" : "OFF");

            if (enabled)
            {
                // An explicit (re-)enable is the user retrying after an injection
                // failure — clear the latched block so the next healthy batch can
                // flow again. (A new agent connection clears it too.)
                _agentInputBlocked = false;
                _subscription ??= _rawInputMonitor.Subscribe(OnRelativeMouseMoved);
                _pipeServer.Start();
                _pollTimer ??= new System.Threading.Timer(
                    _ => PollCaptureState(), null,
                    TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5));
            }
            else
            {
                subscriptionToDispose = _subscription;
                timerToDispose = _pollTimer;
                DetachLocked();
                releaseCursor = true;
            }
        }

        // Stop/join the raw-input thread and dispose the timer OUTSIDE the lock:
        // the monitor's handler takes this same lock per mouse event, so joining
        // while holding it would stall for the full join timeout.
        subscriptionToDispose?.Dispose();
        timerToDispose?.Dispose();
        if (releaseCursor) _cursorCapture.Release();
    }

    /// <summary>Drops the subscription/timer references and in-flight accumulation.</summary>
    private void DetachLocked()
    {
        _subscription = null;
        _pollTimer = null;
        _forwardingActive = false;
        _accumulatedX = _accumulatedY = 0;
        _accumulationStartedAt = 0;
    }

    public void Dispose()
    {
        IDisposable? subscription;
        System.Threading.Timer? timer;
        OutboundBatchQueue? sender;
        lock (_gate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            subscription = _subscription;
            timer = _pollTimer;
            sender = _sender;
            _sender = null;
            DetachLocked();
            _pipeServer.ClientConnected -= OnClientConnected;
        }
        subscription?.Dispose();
        timer?.Dispose();
        sender?.Dispose();
        _cursorCapture.Release();
        _cursorCapture.Dispose();
        // The pipe server's StopAsync is fire-and-forget by design; on process exit
        // the shell watchdog bounds the shutdown either way.
        _ = _pipeServer.StopAsync();
    }

    // ---------------------------------------------------------------- pipe wiring

    private void OnClientConnected(PipeConnection connection)
    {
        OutboundBatchQueue? previous;
        lock (_gate)
        {
            previous = _sender;
            _primaryConnection = connection;
            // A fresh verified agent is a clean slate: clear a latched injection
            // failure from the previous session.
            _agentInputBlocked = false;
            _sender = new OutboundBatchQueue(
                (payload, ct) => connection.SendAsync(IpcPayloadType.RelativeMouseBatch, payload, ct),
                ex => _logger.LogWarning(ex, "Mouse batch writer failed"));
        }
        previous?.Dispose();

        _logger.LogInformation("Mouse pipe client connected");
        connection.ResultReceived += result => OnResultReceived(connection, result);
        connection.Disconnected += () =>
        {
            OutboundBatchQueue? senderToDispose;
            lock (_gate)
            {
                if (_primaryConnection == connection)
                    _primaryConnection = null;
                senderToDispose = _sender;
                _sender = null;
                // Drop any in-flight accumulation — replaying stale deltas after a
                // reconnect would teleport the clone cursor.
                _accumulatedX = _accumulatedY = 0;
                _accumulationStartedAt = 0;
            }
            senderToDispose?.Dispose();
            _cursorCapture.Release();
        };
    }

    private void OnResultReceived(PipeConnection sender, RelativeMouseResult result)
    {
        bool blocked;
        lock (_gate)
        {
            // Only the CURRENT agent connection may move the state machine: a
            // replaced/dying connection's final queued result must not latch a
            // block onto a healthy replacement (or flip it off).
            if (!ReferenceEquals(_primaryConnection, sender)) return;
            blocked = !result.Handled;
            if (blocked) _agentInputBlocked = true;
        }
        if (blocked)
        {
            // The agent reports per-batch injection success. A not-handled batch
            // means SendInput was blocked (UIPI/input desktop) — forwarding is
            // futile while that persists, so release the cursor. The latched
            // _agentInputBlocked keeps the 5 ms poll from re-capturing it; the
            // !shouldForward transition below also stops consuming raw input.
            _logger.LogWarning("Agent reported batch {Sequence} not handled; blocking forwarding until reconnection or re-enable", result.LastSequence);
            _cursorCapture.Release();
        }
    }

    // ---------------------------------------------------------------- raw input path

    private void OnRelativeMouseMoved(RelativeMouseMoveEventArgs evt)
    {
        lock (_gate)
        {
            if (!_gameMouseModeEnabled || !_forwardingActive) return;
            if (_altPressedMask != 0) return;

            var dx = evt.DeltaX;
            var dy = evt.DeltaY;

            // Direction reversal -> flush immediately to avoid lag on turns
            var reversal = (_accumulatedX != 0 || _accumulatedY != 0) &&
                           (_accumulatedX * dx < 0 || _accumulatedY * dy < 0);

            var now = Stopwatch.GetTimestamp();
            var elapsedMs = (now - _accumulationStartedAt) * 1000.0 / Stopwatch.Frequency;
            if (reversal || elapsedMs >= FlushInterval.TotalMilliseconds)
            {
                FlushLocked();
            }

            _accumulatedX += dx;
            _accumulatedY += dy;
            _lastSampleTicks = evt.TimestampTicks;
            if (_accumulationStartedAt == 0)
                _accumulationStartedAt = Stopwatch.GetTimestamp();
        }
    }

    private void FlushLocked()
    {
        if (_accumulatedX == 0 && _accumulatedY == 0) return;
        var sender = _sender;
        if (_primaryConnection == null || !_primaryConnection.IsConnected || sender is null)
        {
            if (!_noAgentWarned)
            {
                _noAgentWarned = true;
                _logger.LogWarning(
                    "Mouse batch discarded: no agent connection (replay agent not running). " +
                    "Game mouse mode is ON but batches go nowhere.");
            }
            // Actually DISCARD the accumulation: keeping it would replay stale
            // deltas (a potentially huge cursor jump) once the agent reconnects.
            _accumulatedX = 0;
            _accumulatedY = 0;
            _accumulationStartedAt = 0;
            return;
        }
        _noAgentWarned = false;

        // Clamp deltas to a sane range (protects against driver spikes)
        const int maxDelta = 4096;
        var dx = (int)Math.Clamp(_accumulatedX, -maxDelta, maxDelta);
        var dy = (int)Math.Clamp(_accumulatedY, -maxDelta, maxDelta);

        var sample = new RelativeMouseSample(dx, dy, _lastSampleTicks);
        var batch = new RelativeMouseBatch
        {
            FirstSequence = _sequence++,
            BaseTicks = _lastSampleTicks,
            Samples = new[] { sample },
        };
        var payload = IpcProtocol.SerializeBatch(batch);

        if (!sender.TryEnqueue(payload))
        {
            _logger.LogDebug("Mouse batch {Sequence} not queued: writer stopped", batch.FirstSequence);
        }

        _accumulatedX = 0;
        _accumulatedY = 0;
        _accumulationStartedAt = 0;
    }

    // ---------------------------------------------------------------- capture state polling

    private void PollCaptureState()
    {
        try
        {
            // All probing (key state, UI callbacks) happens OUTSIDE the lock: the raw
            // input thread takes the same lock per mouse event, and holding it across
            // GetAsyncKeyState / focus checks would stall input dispatch for the whole
            // probe. The locked section applies the resulting state transition — and
            // ALSO performs the capture, so a SetGameMouseModeEnabled(false) running
            // between the check and the capture cannot be undone by an in-flight tick
            // (mode-off would Release, then this tick would Capture again, leaving the
            // cursor stuck clipped+hidden with no timer left to release it).
            var altPressed = (User32.GetAsyncKeyState(InputConstants.VK_LMENU) & InputConstants.KEY_PRESSED) != 0 ||
                             (User32.GetAsyncKeyState(InputConstants.VK_RMENU) & InputConstants.KEY_PRESSED) != 0;
            bool rdpFocused = _isRdpFocused?.Invoke() == true;
            bool agentConnected = IsAgentConnected;
            bool inputBlocked;
            lock (_gate) inputBlocked = _agentInputBlocked;
            // Forwarding requires a live agent: without one the input goes nowhere
            // while the cursor stays clipped+hidden on the host. A latched injection
            // failure (agent could not SendInput) forces the same OFF transition so
            // the poll cannot re-capture a cursor whose input is being dropped.
            bool shouldForward = rdpFocused && !altPressed && agentConnected && !inputBlocked;

            lock (_gate)
            {
                if (!_gameMouseModeEnabled) return;

                // Re-check the latch under the transition lock: the pre-lock sample
                // may be stale (an agent result can land between probe and lock),
                // and re-capturing a cursor whose input is blocked was the bug.
                if (_agentInputBlocked) shouldForward = false;

                _altPressedMask = altPressed ? 1 : 0;

                if (shouldForward && !_forwardingActive)
                {
                    _forwardingActive = true;
                    _accumulatedX = _accumulatedY = 0;
                    _accumulationStartedAt = 0;
                }
                else if (!shouldForward && _forwardingActive)
                {
                    _forwardingActive = false;
                    if (altPressed)
                        _cursorCapture.ReleaseTemporarily();
                    else
                        _cursorCapture.Release();
                }

                if (!_forwardingActive) return;

                // Independent flush tick: the event-driven flush only fires on the
                // NEXT raw-input event, so a final partial batch would linger until
                // the mouse moves again. The 5 ms timer guarantees it goes out.
                var elapsedMs = (Stopwatch.GetTimestamp() - _accumulationStartedAt) * 1000.0 / Stopwatch.Frequency;
                if (_accumulationStartedAt != 0 && elapsedMs >= FlushInterval.TotalMilliseconds)
                {
                    FlushLocked();
                }

                var bounds = _getCaptureBounds?.Invoke() ?? default;
                if (bounds.Width > 0 && !_cursorCapture.IsCapturing)
                {
                    _cursorCapture.Capture(bounds);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PollCaptureState error");
        }
    }
}