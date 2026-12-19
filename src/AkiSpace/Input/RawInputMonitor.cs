using System.Diagnostics;
using System.Runtime.InteropServices;
using AkiSpace.Native;
using Microsoft.Extensions.Logging;

namespace AkiSpace.Input;

/// <summary>Relative mouse movement event payload.</summary>
public readonly record struct RelativeMouseMoveEventArgs(int DeltaX, int DeltaY, long TimestampTicks);

/// <summary>Contract for the raw-input relative mouse monitor.</summary>
public interface IRawInputMonitor
{
    /// <summary>Subscribes to relative mouse moves. Returns an IDisposable unsubscribe token.</summary>
    IDisposable Subscribe(Action<RelativeMouseMoveEventArgs> handler);

    /// <summary>Whether the monitor is currently running.</summary>
    bool IsRunning { get; }

    void Start();
    void Stop();
}

/// <summary>
/// Dedicated STA thread running a hidden-window message loop that captures
/// RAW relative mouse movement via RegisterRawInputDevices(RIDEV_INPUTSINK).
///
/// Must NOT run on the same thread as the RDP ActiveX control: the RDP control
/// registers its own raw input for the keyboard, and a conflicting registration
/// would override it (BetterGI's documented constraint). Reference-counted
/// lifecycle: starts on first subscriber, stops on last unsubscribe.
/// </summary>
public sealed class RawInputMonitor : IRawInputMonitor, IDisposable
{
    private readonly ILogger<RawInputMonitor> _logger;
    private readonly object _gate = new();
    private readonly List<Subscription> _subscriptions = new();
    private Thread? _thread;
    private IntPtr _hwnd;  // protected by _hwndLock; volatile for inter-thread visibility
    private readonly object _hwndLock = new();
    private int _subscriberCount;
    private int _disposed;
    // Identifies which thread currently owns the process-wide raw-input
    // registration. A stale thread's RIDEV_REMOVE must not unregister the
    // replacement thread's INPUTSINK registration.
    private int _registrationGeneration;

    public RawInputMonitor(ILogger<RawInputMonitor> logger)
    {
        _logger = logger;
    }

    public bool IsRunning
    {
        get { lock (_gate) return _thread != null && _thread.IsAlive; }
    }

    public IDisposable Subscribe(Action<RelativeMouseMoveEventArgs> handler)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var sub = new Subscription(this, handler);
            _subscriptions.Add(sub);
            _subscriberCount++;
            if (_subscriberCount == 1)
                StartCoreLocked();
            return sub;
        }
    }

    public void Start()
    {
        lock (_gate) StartCoreLocked();
    }

    public void Stop()
    {
        Thread? dying;
        lock (_gate) dying = StopCoreLocked();
        JoinStopped(dying);
    }

    private void StartCoreLocked()
    {
        if (_disposed != 0) return;
        if (_thread != null && _thread.IsAlive) return;
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "AkiSpace.RawInputMonitor",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _logger.LogInformation("Raw input monitor thread started");
    }

    /// <summary>
    /// Posts WM_QUIT to the running monitor thread and clears the thread field.
    /// Returns the dying thread so callers can Join it OUTSIDE the lock — the
    /// raw-input handler takes <see cref="_gate"/> to snapshot subscriptions, so
    /// joining under the lock could deadlock against a dispatch in progress.
    /// </summary>
    /// <summary>
    /// Custom stop message: WM_QUIT must not be posted via PostMessage (per the
    /// Win32 docs it is not a window message); this WM_APP message lands in the
    /// hidden window's WndProc, which calls PostQuitMessage on its own thread.
    /// </summary>
    private const uint WM_APP_STOP = 0x8001; // WM_APP + 1

    private Thread? StopCoreLocked()
    {
        if (_thread == null || !_thread.IsAlive) return null;
        var dying = _thread;
        _thread = null;
        // A Stop landing during the worker's window creation (thread.Start →
        // HiddenWindowHost.Handle publish) would read _hwnd == Zero, post no
        // WM_QUIT, and orphan an unstoppable monitor. We run under _gate, so no
        // replacement thread can start while we spin — the only writer is the
        // dying worker publishing its handle; ~200 ms covers creation worst case.
        for (var i = 0; i < 40; i++)
        {
            IntPtr hwnd;
            lock (_hwndLock)
            {
                hwnd = _hwnd;
                if (hwnd != IntPtr.Zero) _hwnd = IntPtr.Zero;
            }
            if (hwnd != IntPtr.Zero)
            {
                User32.PostMessage(hwnd, WM_APP_STOP, IntPtr.Zero, IntPtr.Zero);
                break;
            }
            if (!dying.IsAlive) break;
            Thread.Sleep(5);
        }
        _logger.LogInformation("Raw input monitor stopped");
        return dying;
    }

    private void JoinStopped(Thread? thread)
    {
        if (thread == null) return;
        if (!thread.Join(TimeSpan.FromSeconds(2)))
        {
            _logger.LogWarning("Raw input monitor thread did not exit within 2s of WM_QUIT");
        }
    }

    private void ThreadMain()
    {
        // An unhandled exception on this manual thread would terminate the whole
        // process (e.g. RegisterClass/CreateWindowEx failures throw from the
        // HiddenWindowHost constructor), so the entry point is a total backstop.
        try
        {
            ThreadMainCore();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Raw input monitor thread crashed");
        }
    }

    private void ThreadMainCore()
    {
        var hwndSource = new HiddenWindowHost(_logger);
        hwndSource.RawInputReceived += OnRawInputReceived;
        // Publish the new handle. On exit we only clear the field if it still
        // holds OUR handle — otherwise a quick Stop+Start race would let this
        // dying thread zero out the handle published by the replacement thread,
        // leaving the new monitor unstoppable (no WM_QUIT could be posted).
        var myHwnd = hwndSource.Handle;
        lock (_hwndLock) { _hwnd = myHwnd; }

        var device = new User32.RAWINPUTDEVICE
        {
            usUsagePage = 0x01, // Generic Desktop
            usUsage = 0x02,     // Mouse
            dwFlags = InputConstants.RIDEV_INPUTSINK,
            hwndTarget = myHwnd,
        };
        var registered = User32.RegisterRawInputDevices(
            new[] { device }, 1, (uint)Marshal.SizeOf<User32.RAWINPUTDEVICE>());
        if (!registered)
        {
            _logger.LogError("RegisterRawInputDevices failed, Win32 error {Error}", Marshal.GetLastWin32Error());
            ClearPublishedHandle(myHwnd);
            hwndSource.Dispose();
            return;
        }
        var registrationGeneration = Interlocked.Increment(ref _registrationGeneration);
        _logger.LogDebug("Raw input device registered (mouse, INPUTSINK, generation {Generation})", registrationGeneration);

        try
        {
            hwndSource.RunMessageLoop();
        }
        finally
        {
            // Only the CURRENT registration owner may unregister. RIDEV_REMOVE with
            // a NULL target removes ALL mouse registrations in the process, so a
            // stale thread (join timed out, replacement already registered) doing
            // this would silently deafen the replacement monitor.
            if (Volatile.Read(ref _registrationGeneration) == registrationGeneration)
            {
                var remove = new User32.RAWINPUTDEVICE
                {
                    usUsagePage = 0x01,
                    usUsage = 0x02,
                    dwFlags = InputConstants.RIDEV_REMOVE,
                    hwndTarget = IntPtr.Zero,
                };
                if (!User32.RegisterRawInputDevices(new[] { remove }, 1, (uint)Marshal.SizeOf<User32.RAWINPUTDEVICE>()))
                {
                    _logger.LogDebug("Raw input unregister failed, Win32 error {Error}", Marshal.GetLastWin32Error());
                }
            }
            else
            {
                _logger.LogDebug("Skipping raw input unregister: a newer registration generation owns the device");
            }
            ClearPublishedHandle(myHwnd);
            hwndSource.Dispose();
        }
    }

    private void ClearPublishedHandle(IntPtr myHwnd)
    {
        lock (_hwndLock)
        {
            if (_hwnd == myHwnd) _hwnd = IntPtr.Zero;
        }
    }

    private void OnRawInputReceived(IntPtr lParam)
    {
        try
        {
            uint size = 0;
            User32.GetRawInputData(lParam, InputConstants.RID_INPUT, IntPtr.Zero, ref size, (uint)Marshal.SizeOf<User32.RAWINPUTHEADER>());
            if (size == 0) return;

            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                var written = User32.GetRawInputData(lParam, InputConstants.RID_INPUT, buffer, ref size, (uint)Marshal.SizeOf<User32.RAWINPUTHEADER>());
                if (written != size) return;

                var raw = Marshal.PtrToStructure<User32.RAWINPUT>(buffer);
                if (raw.header.dwType != InputConstants.RIM_TYPEMOUSE) return;
                if ((raw.mouse.usFlags & InputConstants.MOUSE_MOVE_ABSOLUTE) != 0) return;

                var deltaX = raw.mouse.lLastX;
                var deltaY = raw.mouse.lLastY;
                if (deltaX == 0 && deltaY == 0) return;

                // Monotonic ticks, matching the Stopwatch.Frequency conversion used
                // by the replay pacer. DateTime ticks use a different frequency and
                // would make every delay calculation meaningless.
                var evt = new RelativeMouseMoveEventArgs(deltaX, deltaY, Stopwatch.GetTimestamp());
                Subscription[]? snapshot = null;
                lock (_gate)
                {
                    if (_subscriptions.Count > 0)
                    {
                        snapshot = new Subscription[_subscriptions.Count];
                        _subscriptions.CopyTo(snapshot, 0);
                    }
                }
                if (snapshot != null)
                {
                    foreach (var sub in snapshot)
                        sub.Handler(evt);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Raw input dispatch error");
        }
    }

    private void Unsubscribe(Subscription sub)
    {
        Thread? dying;
        lock (_gate)
        {
            _subscriptions.Remove(sub);
            _subscriberCount--;
            dying = _subscriberCount <= 0 ? StopCoreLocked() : null;
        }
        JoinStopped(dying);
    }

    public void Dispose()
    {
        Thread? dying;
        lock (_gate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _subscriptions.Clear();
            _subscriberCount = 0;
            dying = StopCoreLocked();
        }
        JoinStopped(dying);
    }

    private sealed class Subscription : IDisposable
    {
        private RawInputMonitor? _owner;
        public Action<RelativeMouseMoveEventArgs> Handler { get; }
        public Subscription(RawInputMonitor owner, Action<RelativeMouseMoveEventArgs> handler)
        {
            _owner = owner;
            Handler = handler;
        }
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Unsubscribe(this);
        }
    }

    /// <summary>
    /// A minimal message-only hidden window host for the raw input thread.
    /// Uses a plain Win32 message loop (no WinForms dependency on this thread).
    /// </summary>
    private sealed class HiddenWindowHost : IDisposable
    {
        private readonly string _className;
        private readonly ILogger _logger;
        private IntPtr _hwnd;
        private IntPtr _module;
        private User32.WndProcDelegate _wndProcDelegate;

        public event Action<IntPtr>? RawInputReceived;

        public HiddenWindowHost(ILogger logger)
        {
            _logger = logger;
            // Single-file publish has no assembly file on disk; Marshal.GetHINSTANCE
            // returns -1 there and trips IL3002. The executable module handle is the
            // correct hInstance for a window class either way.
            _module = GetModuleHandle(null);
            if (_module == IntPtr.Zero)
                throw new InvalidOperationException($"GetModuleHandle failed: {Marshal.GetLastWin32Error()}");
            _className = "AkiSpaceRawInputWindow_" + Guid.NewGuid().ToString("N");

            var wndProc = new User32.WndProcDelegate(WndProc);
            _wndProcDelegate = wndProc;

            var wc = new User32.WNDCLASS
            {
                lpfnWndProc = wndProc,
                hInstance = _module,
                lpszClassName = _className,
            };
            if (User32.RegisterClass(ref wc) == 0)
                throw new InvalidOperationException($"RegisterClass failed: {Marshal.GetLastWin32Error()}");

            _hwnd = User32.CreateWindowEx(
                0, _className, "AkiSpaceRawInput",
                0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, _module, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
                throw new InvalidOperationException($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
        }

        public IntPtr Handle => _hwnd;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        public void RunMessageLoop()
        {
            User32.MSG msg;
            while (true)
            {
                // GetMessage returns -1 on error (NOT a triple-state BOOL): dispatching
                // would then run on an uninitialized MSG, and looping on a bool cast
                // would spin forever. 0 = WM_QUIT, -1 = error — both end the loop.
                var result = User32.GetMessage(out msg, IntPtr.Zero, 0, 0);
                if (result == 0) break;
                if (result == -1)
                {
                    _logger.LogWarning("GetMessage failed, Win32 error {Error}; ending raw input loop", Marshal.GetLastWin32Error());
                    break;
                }
                User32.TranslateMessage(ref msg);
                User32.DispatchMessage(ref msg);
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == InputConstants.WM_INPUT)
            {
                RawInputReceived?.Invoke(lParam);
            }
            else if (msg == WM_APP_STOP)
            {
                // WM_QUIT is not a window message and must not be PostMessage'd —
                // the loop ends when THIS thread calls PostQuitMessage, which only
                // the window's own WndProc can do reliably.
                User32.PostQuitMessage(0);
            }
            return User32.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            if (_hwnd != IntPtr.Zero)
            {
                User32.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            User32.UnregisterClass(_className, _module);
        }
    }
}