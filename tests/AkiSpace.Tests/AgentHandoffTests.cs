using System.Diagnostics;
using System.Text.Json;
using AkiSpace.Ipc;
using AkiSpace.Services;
using Xunit;

namespace AkiSpace.Tests;

/// <summary>
/// Launch handoff integrity: the protected descriptor is single-use and validated,
/// and an agent with a dead/stale owner stops instead of running as an orphan.
/// </summary>
public sealed class AgentHandoffTests
{
    private static AgentLaunchDescriptor Descriptor(string heartbeatPath, int pid = 0, long startTicks = 0) =>
        new(
            AgentLaunchDescriptor.CurrentVersion,
            "AkiSpace_Test",
            Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()),
            pid,
            startTicks,
            2,
            Guid.NewGuid().ToString("N"),
            heartbeatPath);

    [Fact]
    public void Descriptor_RoundTrips_AndIsDeletedAfterRead()
    {
        var path = Path.Combine(Path.GetTempPath(), "akispace-desc-" + Guid.NewGuid().ToString("N") + ".json");
        var descriptor = Descriptor(Path.Combine(Path.GetTempPath(), "akispace-hb.bin"), 1, 2);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(descriptor));

        var read = AgentLaunchDescriptor.ReadAndDelete(path, out var error);

        Assert.Null(error);
        Assert.NotNull(read);
        Assert.Equal(descriptor.PipeName, read!.PipeName);
        Assert.Equal(descriptor.NonceBase64, read.NonceBase64);
        Assert.Equal(32, read.TryGetNonce()!.Length);
        Assert.False(File.Exists(path), "the single-use descriptor must be deleted after reading");
    }

    [Fact]
    public void Descriptor_InvalidNonce_IsRejectedAndDeleted()
    {
        var path = Path.Combine(Path.GetTempPath(), "akispace-desc-" + Guid.NewGuid().ToString("N") + ".json");
        var descriptor = Descriptor(Path.Combine(Path.GetTempPath(), "akispace-hb.bin")) with
        {
            NonceBase64 = "not-a-32-byte-nonce",
        };
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(descriptor));

        var read = AgentLaunchDescriptor.ReadAndDelete(path, out var error);

        Assert.Null(read);
        Assert.NotNull(error);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Descriptor_OversizedFile_IsRejected()
    {
        var path = Path.Combine(Path.GetTempPath(), "akispace-desc-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllBytes(path, new byte[16 * 1024]);

        Assert.Null(AgentLaunchDescriptor.ReadAndDelete(path, out _));
        Assert.False(File.Exists(path));
    }

    [Fact(Timeout = 8000)]
    public async Task Monitor_StopsWhenHeartbeatGoesStale()
    {
        var heartbeat = Path.Combine(Path.GetTempPath(), "akispace-hb-" + Guid.NewGuid().ToString("N") + ".bin");
        var descriptor = Descriptor(heartbeat);
        File.WriteAllText(heartbeat, (DateTime.UtcNow - TimeSpan.FromSeconds(30)).Ticks.ToString());

        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var monitor = AgentLifetimeMonitor.MonitorAsync(
            descriptor, () => lost.TrySetResult(), cts.Token,
            heartbeatGrace: TimeSpan.FromMilliseconds(300),
            pollInterval: TimeSpan.FromMilliseconds(50));

        await lost.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await monitor.WaitAsync(TimeSpan.FromSeconds(2));

        try { File.Delete(heartbeat); } catch { }
    }

    [Fact(Timeout = 6000)]
    public async Task Monitor_StopsWhenOwnerProcessDoesNotExist()
    {
        var heartbeat = Path.Combine(Path.GetTempPath(), "akispace-hb-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllText(heartbeat, DateTime.UtcNow.Ticks.ToString());
        var descriptor = Descriptor(heartbeat, pid: int.MaxValue);

        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var monitor = AgentLifetimeMonitor.MonitorAsync(
            descriptor, () => lost.TrySetResult(), cts.Token,
            heartbeatGrace: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(50));

        await lost.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await monitor.WaitAsync(TimeSpan.FromSeconds(2));

        try { File.Delete(heartbeat); } catch { }
    }

    [Fact]
    public void Descriptor_CurrentProcessIdentityCanBeCaptured()
    {
        using var current = Process.GetCurrentProcess();
        var ticks = current.StartTime.ToUniversalTime().Ticks;
        Assert.True(ticks > 0);
    }
}
