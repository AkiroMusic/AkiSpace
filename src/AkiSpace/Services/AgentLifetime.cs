using System.Diagnostics;

namespace AkiSpace.Services;

/// <summary>
/// Primary-side liveness signal. The child-session agent runs under a different
/// account, where an owner process handle is often inaccessible; a heartbeat file
/// gives a cross-account liveness channel that stops an orphan promptly instead
/// of waiting for the ten-minute connect horizon.
/// </summary>
public sealed class AgentHeartbeatPublisher : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private readonly string _path;
    private readonly System.Threading.Timer _timer;
    private int _disposed;

    public AgentHeartbeatPublisher(string path)
    {
        _path = path;
        Write();
        _timer = new System.Threading.Timer(_ => Write(), null, Interval, Interval);
    }

    private void Write()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            File.WriteAllText(_path, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch
        {
            // The agent treats a missing/stale heartbeat as owner loss. A transient
            // write failure is tolerated by its grace window.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _timer.Dispose();
        try { File.Delete(_path); } catch { /* best-effort */ }
    }
}

/// <summary>Agent-side owner monitor: process identity where permitted, heartbeat otherwise.</summary>
public static class AgentLifetimeMonitor
{
    private static readonly TimeSpan HeartbeatGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Runs until cancelled or the owner is gone. <paramref name="onOwnerLost"/> is
    /// invoked exactly once on loss; the caller cancels the replay run from there.
    /// </summary>
    public static async Task MonitorAsync(
        Ipc.AgentLaunchDescriptor descriptor,
        Action onOwnerLost,
        CancellationToken ct,
        TimeSpan? heartbeatGrace = null,
        TimeSpan? pollInterval = null)
    {
        var grace = heartbeatGrace ?? HeartbeatGrace;
        var poll = pollInterval ?? TimeSpan.FromSeconds(1);
        var maxMissingReads = Math.Max(1, (int)Math.Ceiling(grace.TotalMilliseconds / poll.TotalMilliseconds));
        var missingReads = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(poll, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (OwnerProcessDefinitelyGone(descriptor)) { onOwnerLost(); return; }

            var heartbeatFresh = false;
            try
            {
                if (File.Exists(descriptor.HeartbeatPath))
                {
                    var text = File.ReadAllText(descriptor.HeartbeatPath);
                    if (long.TryParse(text, System.Globalization.NumberStyles.Integer,
                            System.Globalization.CultureInfo.InvariantCulture, out var ticks))
                    {
                        var age = DateTime.UtcNow.Ticks - ticks;
                        heartbeatFresh = age >= 0 && age <= grace.Ticks;
                    }
                }
            }
            catch
            {
                // Treat as a missing read; the grace window absorbs transient errors.
            }

            if (heartbeatFresh)
            {
                missingReads = 0;
                continue;
            }

            missingReads++;
            if (missingReads >= maxMissingReads)
            {
                onOwnerLost();
                return;
            }
        }
    }

    /// <summary>
    /// True only when the process is provably absent or the PID now belongs to a
    /// different start time. Access-denied is NOT evidence of death: the heartbeat
    /// decides in that case (cross-account handle rights vary).
    /// </summary>
    private static bool OwnerProcessDefinitelyGone(Ipc.AgentLaunchDescriptor descriptor)
    {
        try
        {
            using var process = Process.GetProcessById(descriptor.OwnerPid);
            if (process.HasExited) return true;
            try
            {
                var startTicks = process.StartTime.ToUniversalTime().Ticks;
                return descriptor.OwnerStartUtcTicks > 0 && startTicks != descriptor.OwnerStartUtcTicks;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return false; // access denied — heartbeat decides
            }
        }
        catch (ArgumentException)
        {
            return true; // no such process
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
