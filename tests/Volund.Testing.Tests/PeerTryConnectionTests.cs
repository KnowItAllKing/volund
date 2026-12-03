using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// The check behind Peers.TryConnection: may this machine send to that peer now, and with which connection.
public class PeerTryConnectionTests
{
    private static readonly Source Probe = new("example.peers", "try");

    [Fact]
    public void TryConnectionMatchesTheSendCheckAndReturnsTheCurrentConnection()
    {
        var kit = new NetKit(2, options: new NetKitOptions { JoinSyncBytes = 30_720, QueueDrainBytesPerSecond = 20_480 })
            { DedicatedServer = true };
        KitMachine a = kit.Clients[0], b = kit.Clients[1];
        kit.Server.Open(Probe, 64, _ => { });
        var channel = a.Open(Probe, 64, _ => { });
        b.Open(Probe, 64, _ => { });
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && kit.Clients.All(c => c.Ready.Contains(kit.Server.Peer)), 4));

        Assert.True(a.Protocol.TryConnection(kit.Server.Peer, out var server));
        Assert.Equal(kit.Server.Peer, server.Peer);
        Assert.True(a.Protocol.IsCurrent(server));
        Assert.True(a.Protocol.TryConnection(a.Peer, out var self));
        Assert.Equal(a.Peer, self.Peer);
        Assert.False(a.Protocol.TryConnection(0, out var none));
        Assert.Equal(default, none);

        while (true)
        {
            bool known = a.Protocol.TryConnection(b.Peer, out var other);
            var result = channel.ToPeer(b.Peer, new byte[] { 1 });
            Assert.Equal(known, result != SendResult.NoPeerSupport);
            if (known)
            {
                Assert.Equal(b.Peer, other.Peer);
                Assert.True(a.Protocol.IsCurrent(other));
                Assert.Equal(SendResult.Sent, channel.ToPeer(other, new byte[] { 2 }));
                break;
            }
            Assert.Equal(default, other);
            kit.Step();
        }

        kit.Disconnect(b);
        Assert.True(kit.RunUntil(() => !a.Protocol.TryConnection(b.Peer, out _), 2));
    }
}
