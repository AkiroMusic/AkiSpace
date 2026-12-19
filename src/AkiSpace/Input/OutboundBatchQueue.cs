namespace AkiSpace.Input;

/// <summary>
/// Per-connection outbound queue with ONE writer. Mouse movement is produced much
/// faster than a stalled pipe can absorb; unbounded fire-and-forget sends pile up
/// tasks waiting on the write gate. The queue is bounded and drops the OLDEST
/// unsent payload, keeping latency real-time. Order of transmitted payloads is
/// strictly FIFO; drops are counted and visible to the caller/tests.
/// </summary>
internal sealed class OutboundBatchQueue : IDisposable
{
    private readonly Func<byte[], CancellationToken, Task> _send;
    private readonly Action<Exception>? _onError;
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Queue<byte[]> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pump;
    private long _dropped;
    private long _sent;
    private bool _stopped;

    public OutboundBatchQueue(
        Func<byte[], CancellationToken, Task> send,
        Action<Exception>? onError = null,
        int capacity = 256)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _send = send;
        _onError = onError;
        _capacity = capacity;
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Queued payloads dropped because the writer could not keep up.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Payloads successfully handed to the transport.</summary>
    public long Sent => Interlocked.Read(ref _sent);

    /// <summary>Approximate queued payload count (diagnostics/tests).</summary>
    public int Pending
    {
        get { lock (_gate) return _queue.Count; }
    }

    /// <summary>Adds one payload; drops the oldest queued one when full.</summary>
    public bool TryEnqueue(byte[] payload)
    {
        lock (_gate)
        {
            if (_stopped) return false;
            if (_queue.Count >= _capacity)
            {
                _queue.Dequeue();
                Interlocked.Increment(ref _dropped);
            }
            var wasEmpty = _queue.Count == 0;
            _queue.Enqueue(payload);
            if (wasEmpty) _signal.Release();
            return true;
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await _signal.WaitAsync(_cts.Token).ConfigureAwait(false);
                while (true)
                {
                    byte[]? payload;
                    lock (_gate)
                    {
                        if (_queue.Count == 0) break;
                        payload = _queue.Dequeue();
                    }
                    await _send(payload, _cts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref _sent);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // A transport failure ends this connection's writer; the connection's
            // own disconnect path handles reconnection.
            _onError?.Invoke(ex);
        }
    }

    /// <summary>Cancels the writer and discards queued work without blocking the caller.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            _queue.Clear();
        }
        _cts.Cancel();
        try { _signal.Release(); } catch (ObjectDisposedException) { }
        // Do NOT await the pump here: Dispose may run on a UI/lock-holding path,
        // and the pump observes cancellation on its next await.
    }
}
