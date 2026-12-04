using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// TryConnection coverage for direct links, version mismatches, departures, and member relogs.
public class PeerTryConnectionEdgeTests
{
    private static readonly Source Probe = new("example.peers", "edge");

    [Fact]
    public void TryConnectionTracksDirectReadinessVersionMismatchAndRelogs()
    {
        var kit = new NetKit(2, options: new NetKitOptions { ClientVersions = new[] { PeerProtocol.Version, 99 } })
            { DedicatedServer = true };
        KitMachine ready = kit.Clients[0], mismatched = kit.Clients[1];
        var serverChannel = kit.Server.Open(Probe, 64, _ => { });
        var clientChannel = ready.Open(Probe, 64, _ => { });
        mismatched.Open(Probe, 64, _ => { });

        // Before handshake completes, neither direct peer has announced a matching version.
        Assert.False(kit.Server.Protocol.TryConnection(ready.Peer, out var before));
        Assert.Equal(default, before);
        Assert.Equal(SendResult.NoPeerSupport, serverChannel.ToPeer(ready.Peer, new byte[] { 1 }));
        Assert.False(ready.Protocol.TryConnection(kit.Server.Peer, out _));

        // The server can always address itself via loopback.
        Assert.True(kit.Server.Protocol.TryConnection(kit.Server.Peer, out var serverSelf));
        Assert.Equal(kit.Server.Peer, serverSelf.Peer);
        Assert.Equal(SendResult.Queued, serverChannel.ToPeer(serverSelf, new byte[] { 1 }));

        Assert.True(kit.RunUntil(() => kit.Server.Ready.Contains(ready.Peer) && ready.Ready.Contains(kit.Server.Peer), 4));
        for (int i = 0; i < 6; i++) kit.Step();

        // A version-mismatched direct peer never becomes sendable.
        Assert.False(kit.Server.Protocol.TryConnection(mismatched.Peer, out var bad));
        Assert.Equal(default, bad);
        Assert.Equal(SendResult.NoPeerSupport, serverChannel.ToPeer(mismatched.Peer, new byte[] { 1 }));

        Assert.True(kit.Server.Protocol.TryConnection(ready.Peer, out var first));
        Assert.Equal(SendResult.Sent, serverChannel.ToPeer(first, new byte[] { 1 }));

        // After a relog with the same peer ID, TryConnection yields a new generation and the old handle is stale.
        long samePeer = ready.Peer;
        kit.Relog(ready, samePeer);
        Assert.False(kit.Server.Protocol.TryConnection(samePeer, out _));
        Assert.True(kit.RunUntil(() => kit.Server.Protocol.TryConnection(samePeer, out _), 4));
        Assert.True(kit.Server.Protocol.TryConnection(samePeer, out var second));
        Assert.NotEqual(first, second);
        Assert.False(kit.Server.Protocol.IsCurrent(first));
        Assert.True(kit.Server.Protocol.IsCurrent(second));
        Assert.Equal(SendResult.NotConnected, serverChannel.ToPeer(first, new byte[] { 1 }));
        Assert.Equal(SendResult.Sent, serverChannel.ToPeer(second, new byte[] { 1 }));
        Assert.True(kit.RunUntil(() => ready.Protocol.TryConnection(kit.Server.Peer, out _), 4));
        Assert.Equal(SendResult.Sent, clientChannel.ToPeer(kit.Server.Peer, new byte[] { 1 }));
    }

    [Fact]
    public void ClientTryConnectionReplacesMemberHandleOnSameIdRelog()
    {
        var kit = new NetKit(2) { DedicatedServer = true };
        KitMachine a = kit.Clients[0], b = kit.Clients[1];
        kit.Server.Open(Probe, 64, _ => { });
        var channel = a.Open(Probe, 64, _ => { });
        b.Open(Probe, 64, _ => { });
        Assert.True(kit.RunUntilKnown(a, b, 4));
        Assert.True(a.Protocol.TryConnection(b.Peer, out var first));
        Assert.Equal(SendResult.Sent, channel.ToPeer(first, new byte[] { 1 }));

        long sameId = b.Peer;
        kit.Relog(b, sameId);
        Assert.True(kit.RunUntil(() => !a.Protocol.IsCurrent(first) && a.Protocol.TryConnection(sameId, out _), 4));
        Assert.True(a.Protocol.TryConnection(sameId, out var second));
        Assert.NotEqual(first, second);
        Assert.Equal(SendResult.NotConnected, channel.ToPeer(first, new byte[] { 1 }));
        Assert.Equal(SendResult.Sent, channel.ToPeer(second, new byte[] { 1 }));
    }
}
