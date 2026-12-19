namespace AkiSpace.App;

/// <summary>
/// Immutable snapshot of everything one connect attempt may use. Capturing it
/// prevents a settings change or a successor attempt from altering an
/// already-queued dial.
/// </summary>
public sealed record ConnectionRequest(
    long Generation,
    bool ChildSession,
    int Width,
    int Height,
    int ColorDepth,
    int Port,
    bool SmartSizing,
    bool SendSystemShortcuts,
    bool AudioRedirected,
    string? UserName,
    string? Password);

/// <summary>
/// Owns the identity of the one connection attempt that may still mutate UI or
/// session state. Every asynchronous continuation checks <see cref="IsCurrent"/>
/// before acting; Disconnect/Terminate/Close revoke the attempt and make all of
/// its queued work a no-op. A superseded attempt can never dial or tear down a
/// successor's host.
/// </summary>
public sealed class ConnectionAttemptRegistry
{
    private readonly object _gate = new();
    private long _generation;
    private bool _active;

    /// <summary>Starts a new attempt and invalidates every older one.</summary>
    public long Begin()
    {
        lock (_gate)
        {
            _generation++;
            _active = true;
            return _generation;
        }
    }

    /// <summary>
    /// Revokes the current attempt; returns false when it was already inactive.
    /// The generation advances even after Complete: a terminal-event continuation
    /// (agent/auto-launch) must be invalidated by a later Disconnect.
    /// </summary>
    public bool Revoke()
    {
        lock (_gate)
        {
            var wasActive = _active;
            _generation++;
            _active = false;
            return wasActive;
        }
    }

    /// <summary>True only for the newest, still-active attempt.</summary>
    public bool IsCurrent(long generation)
    {
        lock (_gate) return _active && generation == _generation;
    }

    /// <summary>
    /// True when the generation has not been superseded, even if the attempt has
    /// reached its terminal state (used by work started by that terminal event).
    /// </summary>
    public bool IsGenerationCurrent(long generation)
    {
        lock (_gate) return generation == _generation;
    }

    /// <summary>Releases ownership at a terminal state without resurrecting an older attempt.</summary>
    public void Complete(long generation)
    {
        lock (_gate)
        {
            if (generation == _generation) _active = false;
        }
    }

    /// <summary>Current generation (diagnostics/tests).</summary>
    public long CurrentGeneration
    {
        get { lock (_gate) return _generation; }
    }

    public bool IsActive
    {
        get { lock (_gate) return _active; }
    }
}
