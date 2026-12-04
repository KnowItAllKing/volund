using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Fails on d48cab9 and passes once the end reply is kept like Committed and Aborted (the planned change).
public class BodyHoldEndedReplyTests
{
    private static readonly Source HoldSource = new("example.replies", "ended");

    private sealed class Rules : BodyHoldRules
    {
        public override string ServerAdmit(HoldRequest r) => null;
        public override HoldPrepare OwnerPrepare(HoldRequest r, object body) => HoldPrepare.Ready();
        public override bool OwnerRestore(HoldSnapshot hold, object body) => true;
        public override Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) => Vector3.Zero;
    }

    // A hold that reaches its deadline while its Committed still waits for queue room: the payer hears Committed, then
    // Ended with the server's reason, not the generic answer to a query for an operation that is gone.
    [Fact]
    public void AnEndBehindAKeptCommittedKeepsItsReason()
    {
        var kit = new NetKit(2);
        var owner = kit.Clients[0];
        var payer = kit.Clients[1];
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && owner.Ready.Count > 0 && payer.Ready.Count > 0, 2));
        var body = kit.Spawn("boar", Vector3.Zero, owner);
        Assert.True(kit.RunUntilServerHas(body, 2));
        using var serverScope = kit.Server.Holds.Register(HoldSource, new Rules());
        using var ownerScope = owner.Holds.Register(HoldSource, new Rules());
        using var payerScope = payer.Holds.Register(HoldSource, new Rules());
        var endings = new List<HoldEnding>();
        serverScope.OperationEnded += endings.Add;

        var toPayer = kit.Link(kit.Server, payer);
        var outcomes = new List<HoldOutcome>();
        int refunds = 0;
        var ticket = payerScope.Request(body.Key, new byte[] { 1 }, 1, () => { toPayer.QueuedBytes = 10240; return true; }, _ => refunds++, outcomes.Add);
        Assert.True(kit.RunUntil(() => endings.Count == 1, 6));
        Assert.Equal("Deadline reached", endings[0].Reason);
        Assert.True(ticket.Pending);
        kit.RunUntil(() => false, .5f);

        toPayer.QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => outcomes.Count == 2, 6));
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, outcomes.Select(o => o.Kind));
        Assert.Equal("Deadline reached", outcomes[1].Reason);
        Assert.Equal(0, refunds);
    }
}
