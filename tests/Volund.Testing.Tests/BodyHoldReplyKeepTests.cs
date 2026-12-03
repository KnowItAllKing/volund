using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// How long the server keeps a hold reply that found no queue room, and which replies it keeps.
public class BodyHoldReplyKeepTests
{
    private static readonly Source HoldSource = new("example.replies", "holds");
    private static readonly byte[] One = { 1 };

    private sealed class Rules : BodyHoldRules
    {
        public Func<HoldRequest, string> Admit = _ => null;
        public override string ServerAdmit(HoldRequest r) => Admit(r);
        public override HoldPrepare OwnerPrepare(HoldRequest r, object body) => HoldPrepare.Ready();
        public override bool OwnerRestore(HoldSnapshot hold, object body) => true;
        public override Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) => Vector3.Zero;
    }

    private static (NetKit Kit, KitMachine Owner, KitMachine Payer, KitObject Body) World()
    {
        var kit = new NetKit(2);
        var owner = kit.Clients[0];
        var payer = kit.Clients[1];
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && owner.Ready.Count > 0 && payer.Ready.Count > 0, 2));
        var body = kit.Spawn("boar", Vector3.Zero, owner);
        Assert.True(kit.RunUntilServerHas(body, 2));
        return (kit, owner, payer, body);
    }

    // A kept reply waits at most 3P + C, the time its requester still waits for it: with the default rules it is
    // dropped five seconds after it was kept, not at the channel layer's 30-second ceiling.
    [Theory]
    [InlineData(1, 2, 5)]
    [InlineData(.5, 2, 3.5)]
    public void AKeptAbortedReplyIsDroppedAfterThreeSetupPhasesAndOneConfirmation(double prepare, double confirm, double expected)
    {
        var (kit, owner, payer, body) = World();
        Rules Make() => new Rules { PrepareSeconds = prepare, ConfirmSeconds = confirm };
        var serverRules = Make();
        serverRules.Admit = _ => "no";
        using var serverScope = kit.Server.Holds.Register(HoldSource, serverRules);
        using var ownerScope = owner.Holds.Register(HoldSource, Make());
        using var payerScope = payer.Holds.Register(HoldSource, Make());

        kit.Link(kit.Server, payer).QueuedBytes = 10240;
        var outcomes = new List<HoldOutcome>();
        payerScope.Request(body.Key, One, 5, () => true, _ => { }, outcomes.Add);
        Assert.True(kit.RunUntil(() => kit.Server.Protocol.KeptCount == 1, 1));
        double kept = kit.Elapsed;
        Assert.Equal(0, kit.Server.LibraryKeptDrops);
        Assert.True(kit.RunUntil(() => kit.Server.LibraryKeptDrops == 1, (float)expected + 1));
        Assert.InRange(kit.Elapsed - kept, expected - .05, expected + .05);
        Assert.Equal(0, kit.Server.Protocol.KeptCount);
    }

    // Only the one Committed made when the hold started is kept. The answers to the payer's repeated queries are not:
    // they would otherwise fill the reply reserve of that connection within four seconds of a blocked queue.
    [Fact]
    public void AnswersToRepeatedQueriesAreNotKeptBesideTheOneCommitted()
    {
        var (kit, owner, payer, body) = World();
        using var serverScope = kit.Server.Holds.Register(HoldSource, new Rules());
        using var ownerScope = owner.Holds.Register(HoldSource, new Rules());
        using var payerScope = payer.Holds.Register(HoldSource, new Rules());

        var toPayer = kit.Link(kit.Server, payer);
        var outcomes = new List<HoldOutcome>();
        var ticket = payerScope.Request(body.Key, One, 20, () => { toPayer.QueuedBytes = 10240; return true; }, _ => { }, outcomes.Add);
        Assert.True(kit.RunUntil(() => kit.Server.Protocol.KeptCount == 1, 3));
        long refusals = kit.Server.QueueRefusals;
        kit.RunUntil(() => false, 3);
        Assert.True(ticket.Pending);
        Assert.Equal(1, kit.Server.Protocol.KeptCount);
        Assert.True(kit.Server.QueueRefusals > refusals, "the payer's queries were answered and refused for room");

        toPayer.QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => !ticket.Pending, 2));
        Assert.Equal(HoldOutcomeKind.Committed, Assert.Single(outcomes).Kind);
        Assert.Equal(1, kit.Server.LibraryKeptSent);
    }
}
