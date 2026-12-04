using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class PeerSessionKnowledgeTests
{
    [Fact]
    public void ClientMembershipTracksDepartureRelogAndServerRestart()
    {
        var world = new NetKit(2);
        var sender = world.Clients[0];
        var target = world.Clients[1];
        var channel = sender.Open(new Source("example", "membership"), 32, _ => { });
        Assert.True(world.RunUntilKnown(sender, target));
        long oldPeer = target.Peer;
        world.Disconnect(target);
        Assert.True(world.RunUntil(() => !sender.Knows(oldPeer), 2));
        Assert.Equal(SendResult.NoPeerSupport, channel.ToPeer(oldPeer, new byte[1]));
        world.Relog(target);
        Assert.True(world.RunUntilKnown(sender, target));
        Assert.False(sender.Knows(oldPeer));
        Assert.Equal(SendResult.Sent, channel.ToPeer(target.Peer, new byte[1]));
        long oldServer = world.Server.Peer;
        world.RestartServer();
        Assert.False(sender.Knows(oldServer));
        Assert.False(sender.Knows(target.Peer));
        Assert.True(world.RunUntilKnown(sender, target));
        Assert.Equal(SendResult.Sent, channel.ToPeer(target.Peer, new byte[1]));
    }
}
