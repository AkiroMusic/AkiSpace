using System.Buffers.Binary;
using AkiSpace.Input;
using Xunit;

namespace AkiSpace.Tests;

/// <summary>
/// The primary's send side must be bounded and ordered. A stalled pipe may not
/// accumulate one Task per mouse batch; the oldest unsent movement is dropped
/// instead, and the receiver still sees ascending sequence order.
/// </summary>
public sealed class OutboundBatchQueueTests
{
    private static byte[] Payload(int index)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, index);
        return bytes;
    }

    private static int IndexOf(byte[] payload) =>
        BinaryPrimitives.ReadInt32LittleEndian(payload);

    [Fact(Timeout = 15000)]
    public async Task StalledWriter_StaysBounded_DropsOldest_AndPreservesOrder()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<int>();
        var sender = new OutboundBatchQueue(
            async (payload, ct) =>
            {
                var index = IndexOf(payload);
                if (index == 0) await gate.Task.WaitAsync(ct);
                lock (sent) sent.Add(index);
            },
            capacity: 256);

        try
        {
            for (var i = 0; i < 300; i++)
                Assert.True(sender.TryEnqueue(Payload(i)));

            // One payload is in flight; the queue never exceeds its capacity.
            Assert.True(sender.Pending <= 256, $"pending={sender.Pending}");
            Assert.True(sender.Dropped > 0, "a stalled writer should have dropped the oldest backlog");

            gate.TrySetResult();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (sender.Sent + sender.Dropped < 300 && DateTime.UtcNow < deadline)
                await Task.Delay(10);

            Assert.Equal(300, sender.Sent + sender.Dropped);
            Assert.True(sender.Sent <= 257, $"sent={sender.Sent} exceeds in-flight + capacity");
            Assert.True(sender.Dropped >= 43, $"dropped={sender.Dropped}");

            lock (sent)
            {
                Assert.Equal(299, sent[^1]);
                for (var i = 1; i < sent.Count; i++)
                    Assert.True(sent[i] > sent[i - 1], $"out-of-order send {sent[i - 1]} -> {sent[i]}");
            }
        }
        finally
        {
            sender.Dispose();
        }
    }

    [Fact]
    public void Dispose_DiscardsQueuedWork_AndRejectsNewPayloads()
    {
        var sender = new OutboundBatchQueue((_, _) => Task.CompletedTask);
        Assert.True(sender.TryEnqueue(Payload(1)));
        sender.Dispose();
        Assert.False(sender.TryEnqueue(Payload(2)));
    }
}
