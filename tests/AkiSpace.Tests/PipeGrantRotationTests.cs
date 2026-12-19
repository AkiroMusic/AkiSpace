using AkiSpace.Ipc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AkiSpace.Tests;

/// <summary>
/// A launch rotates the nonce and may change the clone-account SID. The single
/// pipe instance is already held by the OLD authenticated agent, so updating a
/// field is not enough: the server must revoke that connection and start a new
/// listener generation, otherwise every new agent retries against a busy pipe.
/// </summary>
public sealed class PipeGrantRotationTests
{
    private static string UniquePipeName() => "AkiSpace_Rotation_" + Guid.NewGuid().ToString("N");

    private static byte[] Nonce(int seed)
    {
        var nonce = new byte[32];
        new Random(seed).NextBytes(nonce);
        return nonce;
    }

    [Fact(Timeout = 25000)]
    public async Task Reconfigure_RevokesAuthenticatedAgent_AndAcceptsNewGrant()
    {
        var name = UniquePipeName();
        var nonceA = Nonce(71);
        var nonceB = Nonce(72);
        var server = new PipeServer(NullLogger<PipeServer>.Instance) { PipeName = name };
        server.SetNonce(nonceA);

        var clientA = new PipeClient(NullLogger<PipeClient>.Instance) { PipeName = name };
        clientA.SetNonce(nonceA);

        try
        {
            var acceptedA = new TaskCompletionSource<PipeConnection>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += c => acceptedA.TrySetResult(c);
            server.Start();

            Assert.True(await clientA.ConnectAsync());
            var connectionA = await acceptedA.Task.WaitAsync(TimeSpan.FromSeconds(8));

            // Rotate the grant exactly as a new Agent launch does.
            await server.ReconfigureAsync(nonceB, null).WaitAsync(TimeSpan.FromSeconds(10));

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (connectionA.IsConnected && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Assert.False(connectionA.IsConnected,
                "the already-authenticated agent kept the single pipe instance after the grant rotation");

            using var clientB = new PipeClient(NullLogger<PipeClient>.Instance) { PipeName = name };
            clientB.SetNonce(nonceB);
            Assert.True(await clientB.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10)),
                "the new grant could not connect after the old agent was revoked");
        }
        finally
        {
            await clientA.DisposeAsync();
            await server.StopAsync();
            await server.DisposeAsync();
        }
    }

    [Fact(Timeout = 20000)]
    public async Task AfterRotation_StaleNonceIsRejectedTerminally()
    {
        var name = UniquePipeName();
        var nonceA = Nonce(81);
        var nonceB = Nonce(82);
        var server = new PipeServer(NullLogger<PipeServer>.Instance) { PipeName = name };
        server.SetNonce(nonceA);

        try
        {
            server.Start();
            await server.ReconfigureAsync(nonceB, null).WaitAsync(TimeSpan.FromSeconds(10));

            using var stale = new PipeClient(NullLogger<PipeClient>.Instance) { PipeName = name };
            stale.SetNonce(nonceA);
            var started = DateTime.UtcNow;
            Assert.False(await stale.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(8)),
                "a stale nonce was accepted after rotation");
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(6),
                "an explicit stale-nonce rejection should be terminal, not a retry loop");
        }
        finally
        {
            await server.StopAsync();
            await server.DisposeAsync();
        }
    }
}
