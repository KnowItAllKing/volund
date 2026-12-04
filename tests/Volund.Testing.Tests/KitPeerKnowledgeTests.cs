using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// What a machine may send to, and the public outage switches of the kit.
public class KitPeerKnowledgeTests
{
    private static readonly Source Probe = new("example.peers", "probe");

    private sealed class Plain : BodyHoldRules
    {
        public override string ServerAdmit(HoldRequest r) => null;
        public override HoldPrepare OwnerPrepare(HoldRequest r, object body) => HoldPrepare.Ready(new byte[1]);
        public override bool OwnerRestore(HoldSnapshot hold, object body) => true;
        public override Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) => Vector3.Zero;
    }

    // Ready on the server is not enough for a client-to-client send: the sender must first hear from the server that the
    // other client joined. Knows turns true exactly when the send stops returning NoPeerSupport.
    [Fact]
    public void AClientKnowsAnotherClientOnlyAfterTheServerSaysItJoined()
    {
        var kit = new NetKit(2, options: new NetKitOptions { JoinSyncBytes = 30_720, QueueDrainBytesPerSecond = 20_480 })
            { DedicatedServer = true };
        KitMachine a = kit.Clients[0], b = kit.Clients[1];
        var channel = a.Open(Probe, 64, _ => { });
        b.Open(Probe, 64, _ => { });
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && kit.Clients.All(c => c.Ready.Contains(kit.Server.Peer)), 4));
        Assert.Equal(new[] { kit.Server.Peer }, a.Ready.ToArray());
        Assert.True(a.Knows(kit.Server.Peer));
        Assert.True(a.Knows(a.Peer));
        Assert.True(kit.Server.Knows(a.Peer) && kit.Server.Knows(b.Peer));
        Assert.False(a.Knows(0));

        int steps = 0;
        while (true)
        {
            bool knows = a.Knows(b.Peer);
            var result = channel.ToPeer(b.Peer, new byte[] { 1 });
            Assert.Equal(knows, result != SendResult.NoPeerSupport);
            if (knows) { Assert.Equal(SendResult.Sent, result); break; }
            Assert.True(++steps < 200, "the other client never became known");
            kit.Step();
        }
        Assert.True(steps > 0, "known at once; the test no longer shows the wait");
    }

    [Fact]
    public void RunUntilKnownWaitsForTheJoinedNotice()
    {
        var kit = new NetKit(2) { DedicatedServer = true };
        KitMachine a = kit.Clients[0], b = kit.Clients[1];
        kit.Server.Open(Probe, 64, _ => { });
        var channel = a.Open(Probe, 64, _ => { });
        int received = 0;
        b.Open(Probe, 64, _ => received++);
        Assert.True(kit.RunUntilKnown(a, b));
        Assert.Equal(SendResult.Sent, channel.ToPeer(b.Peer, new byte[] { 1 }));
        Assert.True(kit.RunUntil(() => received == 1, 2));
    }

    // Registrations made before a stop are gone after the start: the same names register again.
    [Fact]
    public void TheOutageSwitchesStartTheServicesAfresh()
    {
        var kit = new NetKit(1) { DedicatedServer = true };
        var client = kit.Clients[0];
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 1 && client.Ready.Count > 0, 4));

        client.Holds.Register(Probe, new Plain());
        Assert.Throws<ArgumentException>(() => client.Holds.Register(Probe, new Plain()));
        Assert.Throws<InvalidOperationException>(() => client.StartHolds());
        client.StopHolds();
        Assert.True(client.HoldsStopped);
        client.StartHolds();
        Assert.False(client.HoldsStopped);
        client.Holds.Register(Probe, new Plain());

        client.Requests.Handle(Probe, _ => OwnerVerdict.Admit());
        Assert.Throws<ArgumentException>(() => client.Requests.Handle(Probe, _ => OwnerVerdict.Admit()));
        Assert.Throws<InvalidOperationException>(() => client.StartRequests());
        client.StopRequests();
        Assert.True(client.RequestsStopped);
        client.StartRequests();
        Assert.False(client.RequestsStopped);
        client.Requests.Handle(Probe, _ => OwnerVerdict.Admit());
    }
}
