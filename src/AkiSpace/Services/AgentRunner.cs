using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using AkiSpace.Ipc;
using AkiSpace.Native;
using Microsoft.Extensions.Logging;

namespace AkiSpace.Services;

/// <summary>
/// Runs in the child (clone) session under <c>--agent --nonce-file &lt;path&gt;</c>.
/// Connects to the primary's named pipe, receives relative mouse batches,
/// replays them via SendInput, and sends back handled confirmations.
///
/// Batches are replayed through a single-threaded FIFO queue so results return
/// in receive order and every <see cref="PipeClient.SendResultAsync"/> is
/// awaited (no fire-and-forget). Motion timing is preserved by splitting each
/// batch into ~8ms sub-groups keyed off the sample timestamps and pacing the
/// SendInput calls with <see cref="Task.Delay"/> against an absolute schedule.
/// </summary>
public sealed class AgentRunner
{
    // Accumulated elapsed ticks that triggers flushing a SendInput sub-group.
    // Stopwatch.Frequency is a runtime-static (not a compile-time constant), so this must be static readonly.
    private static readonly long GroupThresholdTicks = Stopwatch.Frequency * 8 / 1000; // ~8ms
    // Never pace input older than this. A peer-controlled or stale timestamp must
    // not park the consumer behind seconds/minutes of delay.
    private static readonly long MaxReplayAgeTicks = Stopwatch.Frequency / 20; // 50ms
    private const int MaxPaceDelayMs = 50;

    private readonly ILogger<AgentRunner> _logger;
    private readonly PipeClient _pipeClient;

    // Bounded with DropOldest: replay paces itself to wall-clock time, so sustained
    // motion can enqueue faster than it drains. An unbounded channel would grow
    // memory without limit and stretch input latency toward minutes; dropping the
    // OLDEST backlog keeps the clone cursor near-real-time instead.
    private readonly Channel<ReplayWork> _batches =
        Channel.CreateBounded<ReplayWork>(new BoundedChannelOptions(1024)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });

    /// <summary>
    /// A batch is bound to the connection that DELIVERED it. Results go back on
    /// that same connection; a reconnect never inherits queued work or an old
    /// result. This is the local epoch — no wire-level session id is required.
    /// </summary>
    private sealed record ReplayWork(PipeConnection Source, RelativeMouseBatch Batch);

    public AgentRunner(ILogger<AgentRunner> logger, PipeClient pipeClient)
    {
        _logger = logger;
        _pipeClient = pipeClient;
    }

    /// <summary>
    /// Test seam: when set, replaces the SendInput call (tests must not inject real
    /// input into the interactive desktop). Arguments: (eventCount, inputs) → the
    /// injected count the caller should treat as authoritative.
    /// </summary>
    internal Func<uint, User32.INPUT[], uint>? SendInputHook;

    /// <summary>
    /// How long one ConnectAsync attempt may keep retrying an unreachable primary
    /// before the agent gives up and exits. The primary relaunches the agent on
    /// every RDP login, so a timed-out agent loses nothing — the window exists
    /// only to prevent an ORPHANED agent (primary exited with LogoffOnExit=false,
    /// or crashed, while the child session lives on) from retrying forever. A
    /// short-lived primary-side pipe failure still recovers inside the window.
    /// Test seam: shrinkable.
    /// </summary>
    public TimeSpan ConnectGiveUpAfter { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Connects to the primary pipe and runs the replay loop until cancelled.
    /// <para>
    /// The connection is resilient: when the pipe drops while the primary is still
    /// up (primary-side listener restart, transient failure), the runner reconnects
    /// against the SAME nonce — the primary only rotates the nonce when it launches
    /// a NEW agent, and the primary's own restart sweeps the old agent away, so a
    /// surviving agent reconnecting with its current nonce is legitimate. An
    /// explicit handshake rejection means the nonce IS stale (the primary
    /// relaunched) — retrying can never succeed, so the runner exits. If the primary
    /// stays unreachable for <see cref="ConnectGiveUpAfter"/>, the runner exits
    /// instead of becoming an orphan that retries forever.
    /// </para>
    /// </summary>
    public async Task RunAsync(byte[] nonce, CancellationToken ct = default)
    {
        _pipeClient.SetNonce(nonce);
        _pipeClient.BatchReceived += OnBatchReceived;
        var consumer = ConsumeBatchesAsync(ct);
        try
        {
            var backoff = 0;
            while (!ct.IsCancellationRequested)
            {
                var connected = await _pipeClient.ConnectAsync(ct, ConnectGiveUpAfter).ConfigureAwait(false);
                if (!connected) break; // explicit nonce rejection, give-up, or cancellation — terminal

                backoff = 0;
                _logger.LogInformation("Agent runner connected — replaying mouse batches");

                // Keep alive until the pipe drops or the process is cancelled.
                while (_pipeClient.IsConnected && !ct.IsCancellationRequested)
                {
                    try { await Task.Delay(250, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
                if (ct.IsCancellationRequested) break;

                var delay = TimeSpan.FromSeconds(1 << Math.Min(backoff++, 3));
                _logger.LogWarning(
                    "Pipe connection to the primary dropped; reconnecting in {Seconds}s", delay.TotalSeconds);
                try { await Task.Delay(delay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent runner error");
        }
        finally
        {
            _pipeClient.BatchReceived -= OnBatchReceived;
            _batches.Writer.TryComplete();
            try { await consumer.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>
    /// Event handler: enqueues the batch (non-blocking, dropping the oldest backlog
    /// when saturated). The serialized consumer does the actual replay + result send,
    /// guaranteeing FIFO result ordering.
    /// </summary>
    private void OnBatchReceived(PipeConnection source, RelativeMouseBatch batch)
    {
        // With DropOldest, TryWrite only fails on a completed channel — the drop
        // policy itself is invisible here. Drops are detected on the consumer side
        // via sequence gaps (see ConsumeBatchesAsync).
        _batches.Writer.TryWrite(new ReplayWork(source, batch));
    }

    /// <summary>
    /// Single-threaded consumer: replays each batch, then awaits its result on the
    /// SAME connection that delivered it. A batch dequeued while its source is gone
    /// is discarded; cancellation is linked to the source's lifetime so a delayed
    /// replay cannot continue (or report a result) after a reconnect. Sequence
    /// tracking resets when the source changes.
    /// </summary>
    private async Task ConsumeBatchesAsync(CancellationToken ct)
    {
        ulong? lastSeen = null;
        PipeConnection? lastSource = null;
        var staleDropped = 0;

        while (!ct.IsCancellationRequested)
        {
            while (_batches.Reader.TryRead(out var work))
            {
                var source = work.Source;
                var batch = work.Batch;
                if (!source.IsConnected)
                {
                    staleDropped++;
                    continue;
                }
                if (staleDropped > 0)
                {
                    _logger.LogInformation(
                        "Discarded {Count} batch(es) queued for the dead connection", staleDropped);
                    staleDropped = 0;
                }

                if (!ReferenceEquals(lastSource, source))
                {
                    lastSource = source;
                    lastSeen = null;
                }

                if (lastSeen is ulong seen && batch.FirstSequence != seen + 1)
                {
                    _logger.LogWarning(
                        "Batch sequence gap {Expected}->{Actual}; {Dropped} batch(es) dropped by the saturated queue",
                        seen + 1, batch.FirstSequence, batch.FirstSequence - seen - 1);
                }
                lastSeen = batch.Samples.Length > 0
                    ? batch.FirstSequence + (ulong)(batch.Samples.Length - 1)
                    : batch.FirstSequence;

                using var scope = CancellationTokenSource.CreateLinkedTokenSource(ct, source.LifetimeToken);
                bool handled;
                try
                {
                    handled = await ReplayBatchAsync(batch, scope.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (source.LifetimeToken.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    _logger.LogInformation(
                        "Replay for batch {Sequence} revoked with its connection; not injecting or reporting",
                        batch.FirstSequence);
                    continue;
                }

                try
                {
                    // The wire field is LastSequence: cover every sample in the batch,
                    // not just the first one.
                    var lastSequence = batch.Samples.Length > 0
                        ? batch.FirstSequence + (ulong)(batch.Samples.Length - 1)
                        : batch.FirstSequence;
                    await source.SendResultAsync(
                        new RelativeMouseResult(lastSequence, handled), scope.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (source.LifetimeToken.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // The delivering connection died before the result was written;
                    // never let it ride a successor connection.
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to send mouse result for batch {Sequence}", batch.FirstSequence);
                }
            }

            await Task.Delay(2, ct).ConfigureAwait(false);
            // The writer completes the channel in RunAsync's finally — an empty AND
            // completed channel means the runner is shutting down.
            if (_batches.Reader.Completion.IsCompleted) break;
        }
    }

    /// <summary>
    /// Replays one batch as paced SendInput sub-groups. Returns true on success,
    /// false on failure (so the caller sends Handled=false). Cancellation propagates.
    /// </summary>
    private async Task<bool> ReplayBatchAsync(RelativeMouseBatch batch, CancellationToken ct)
    {
        try
        {
            var replayStart = Stopwatch.GetTimestamp();
            var group = new List<User32.INPUT>();
            long groupTicks = 0; // first sample's elapsed ticks (relative to BaseTicks)

            foreach (var sample in batch.Samples)
            {
                if (sample.DeltaX == 0 && sample.DeltaY == 0) continue;

                var relTicks = sample.TimestampTicks - batch.BaseTicks;
                // Timestamps are peer data. Clamp to the accepted replay window so a
                // stale/absurd value cannot park this consumer for seconds.
                relTicks = Math.Clamp(relTicks, 0, MaxReplayAgeTicks);

                // Flush the current sub-group once it spans more than the threshold.
                if (group.Count > 0 && relTicks - groupTicks > GroupThresholdTicks)
                {
                    if (!await FlushGroupAsync(group, replayStart, groupTicks, ct).ConfigureAwait(false))
                        return false;
                    group.Clear();
                    groupTicks = relTicks;
                }
                else if (group.Count == 0)
                {
                    groupTicks = relTicks;
                }

                group.Add(CreateMouseMove(sample.DeltaX, sample.DeltaY));
            }

            if (group.Count > 0)
            {
                if (!await FlushGroupAsync(group, replayStart, groupTicks, ct).ConfigureAwait(false))
                    return false;
            }
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to replay mouse batch {Sequence}", batch.FirstSequence);
            return false;
        }
    }

    /// <summary>
    /// Waits until the absolute schedule time for this sub-group, then emits a
    /// single SendInput(INPUT[]) for all its buffered moves. Returns false when
    /// SendInput did not inject every event (the caller reports Handled=false —
    /// a partial injection would leave the clone cursor out of sync anyway).
    /// </summary>
    private async Task<bool> FlushGroupAsync(
        List<User32.INPUT> group, long replayStart, long relTicks, CancellationToken ct)
    {
        var targetMs = relTicks * 1000.0 / Stopwatch.Frequency;
        var elapsedMs = (Stopwatch.GetTimestamp() - replayStart) * 1000.0 / Stopwatch.Frequency;
        var delayMs = targetMs - elapsedMs;
        // Pacing is a smoothing hint, never a way to hold the FIFO hostage.
        delayMs = Math.Clamp(delayMs, 0, MaxPaceDelayMs);
        if (delayMs > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
        }

        var array = group.ToArray();
        var sent = SendInputHook is { } hook
            ? hook((uint)array.Length, array)
            : User32.SendInput((uint)array.Length, array, Marshal.SizeOf<User32.INPUT>());
        // SendInput returns the number of events actually injected. A short count
        // means events were blocked (UIPI / an elevated window / input desktop
        // mismatch) — reporting Handled:true would silently fake mouse input.
        if (sent != group.Count)
        {
            _logger.LogWarning(
                "SendInput injected {Sent}/{Total} mouse events, error {Error} " +
                "(blocked events are typically UIPI/integrity related); batch reported as not handled",
                sent, group.Count, Marshal.GetLastWin32Error());
            return false;
        }
        return true;
    }

    private static User32.INPUT CreateMouseMove(int deltaX, int deltaY) => new()
    {
        type = InputConstants.INPUT_MOUSE,
        U = new User32.InputUnion
        {
            mi = new User32.MOUSEINPUT
            {
                dx = deltaX,
                dy = deltaY,
                mouseData = 0,
                dwFlags = InputConstants.MOUSEEVENTF_MOVE,
                time = 0,
                dwExtraInfo = IntPtr.Zero,
            },
        },
    };
}
