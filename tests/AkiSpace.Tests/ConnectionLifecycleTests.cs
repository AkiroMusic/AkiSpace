using AkiSpace.App;
using AkiSpace.Controls;
using Xunit;

namespace AkiSpace.Tests;

/// <summary>
/// Connection lifetime rules: the documented MSTSC 0/1/2 phases, the attempt
/// registry that makes stale continuations no-ops, and the atomic ownership gate.
/// </summary>
public sealed class ConnectionLifecycleTests
{
    [Theory]
    [InlineData((short)0, RdpConnectionPhase.Disconnected)]
    [InlineData((short)1, RdpConnectionPhase.Connected)]
    [InlineData((short)2, RdpConnectionPhase.Establishing)]
    [InlineData((short)-1, RdpConnectionPhase.Connected)]
    [InlineData((short)7, RdpConnectionPhase.Disconnected)]
    public void MstscConnectedShort_MapsToDocumentedPhase(short raw, RdpConnectionPhase expected)
    {
        Assert.Equal(expected, RdpConnectionState.FromComValue(raw));
    }

    [Fact]
    public void EstablishingIsNotConnected()
    {
        var phase = RdpConnectionState.FromComValue(2);
        Assert.Equal(RdpConnectionPhase.Establishing, phase);
        Assert.NotEqual(RdpConnectionPhase.Connected, phase);
    }

    [Fact]
    public void UnknownComValue_FailsClosed()
    {
        Assert.Equal(RdpConnectionPhase.Disconnected, RdpConnectionState.FromComValue(null));
        Assert.Equal(RdpConnectionPhase.Disconnected, RdpConnectionState.FromComValue("not-a-number"));
        Assert.Equal(RdpConnectionPhase.Disconnected, RdpConnectionState.FromComValue(-2));
    }

    [Fact]
    public void Revoke_InvalidatesThePreviousAttempt_AndSuccessorCanBegin()
    {
        var registry = new ConnectionAttemptRegistry();
        var a = registry.Begin();
        Assert.True(registry.IsCurrent(a));

        Assert.True(registry.Revoke());
        Assert.False(registry.IsCurrent(a));

        var b = registry.Begin();
        Assert.False(registry.IsCurrent(a));
        Assert.True(registry.IsCurrent(b));

        registry.Complete(b);
        Assert.False(registry.IsCurrent(b));
        Assert.False(registry.Revoke());
    }

    [Fact]
    public void StaleCompletion_DoesNotEndSuccessorOwnership()
    {
        var registry = new ConnectionAttemptRegistry();
        var a = registry.Begin();
        registry.Revoke();
        var b = registry.Begin();

        registry.Complete(a); // late terminal callback from A
        Assert.True(registry.IsCurrent(b));

        registry.Complete(b);
        Assert.False(registry.IsCurrent(b));
    }

    [Fact]
    public void Gate_ConcurrentStaleEndAndFreshBegin_AlwaysLeavesNewAttemptConnecting()
    {
        var gate = new ConnectAttemptGate();
        for (var i = 0; i < 5_000; i++)
        {
            var old = gate.Begin();
            int fresh = 0;
            Parallel.Invoke(
                () => gate.End(old),
                () => fresh = gate.Begin());

            Assert.True(gate.IsConnecting,
                $"new attempt lost ownership in iteration {i} (fresh generation {fresh})");

            gate.Invalidate();
            Assert.False(gate.IsConnecting);
        }
    }

    [Fact]
    public void CompletedGeneration_IsStillKnownToItsTerminalCallbacks()
    {
        var registry = new ConnectionAttemptRegistry();
        var a = registry.Begin();
        registry.Complete(a);

        // Terminal work (agent/auto-launch) may still run for the completed attempt,
        // but a later revoke/new attempt invalidates it.
        Assert.True(registry.IsGenerationCurrent(a));
        Assert.False(registry.IsCurrent(a));

        registry.Revoke();
        Assert.False(registry.IsGenerationCurrent(a));
    }

    [Fact]
    public void Gate_RetainsOwnershipAfterSuccessfulDialUntilTerminalEvent()
    {
        var gate = new ConnectAttemptGate();
        var generation = gate.Begin();

        // Connect() returns after issuing COM Connect; it must NOT End the gate.
        // The terminal COM event (or Disconnect) is what releases it.
        Assert.True(gate.IsConnecting);

        gate.Invalidate(); // simulated OnLoginComplete/OnDisconnected
        Assert.False(gate.IsConnecting);
        gate.End(generation); // late cleanup remains a no-op
        Assert.False(gate.IsConnecting);
    }
}
