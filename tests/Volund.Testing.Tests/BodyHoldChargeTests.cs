using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// The server's record of an ending says whether the payer keeps its payment.
public class BodyHoldChargeTests
{
    private static readonly Source Scope = new("example", "hold");

    private sealed class Plain : BodyHoldRules
    {
        public int Steps;
        public override string ServerAdmit(HoldRequest r) => null;
        public override HoldPrepare OwnerPrepare(HoldRequest r, object body) => HoldPrepare.Ready(new byte[1]);
        public override bool OwnerRestore(HoldSnapshot hold, object body) => true;
        public override Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) { Steps++; return Vector3.Zero; }
    }

    private sealed class Field
    {
        public readonly NetKit Kit;
        public KitMachine Owner => Kit.Clients[0];
        public KitMachine Payer => Kit.Clients[1];
        public readonly BodyHoldScope ServerScope, OwnerScope, PayerScope;
        public readonly Plain OwnerRules = new();
        public readonly KitObject Body;
        public readonly List<HoldEnding> Endings = new();
        public readonly List<HoldOutcome> Outcomes = new();
        public int Debits, Refunds;
        public Action Paying;
        public Field()
        {
            Kit = new NetKit(2, 1);
            ServerScope = Kit.Server.Holds.Register(Scope, new Plain());
            ServerScope.OperationEnded += Endings.Add;
            OwnerScope = Owner.Holds.Register(Scope, OwnerRules);
            PayerScope = Payer.Holds.Register(Scope, new Plain());
            Assert.True(Kit.RunUntil(() => Kit.Server.Ready.Count == 2 && Owner.Ready.Count > 0 && Payer.Ready.Count > 0, 4));
            Body = Kit.Spawn("body", default, Owner);
            Assert.True(Kit.RunUntilServerHas(Body, 120));
        }
        public HoldTicket Request(double seconds) => PayerScope.Request(Body.Key, new byte[] { 1 }, seconds,
            () => { Debits++; Paying?.Invoke(); return true; }, _ => Refunds++, Outcomes.Add);
    }

    // Paid, granted and driven, but the owner's start receipt never reaches the server in time: the payer is refunded,
    // and the server's record says so although the reason and the other two flags match a hold that ran to its deadline.
    [Fact]
    public void AHoldRefundedAfterPaymentIsNotCharged()
    {
        var f = new Field();
        f.Paying = () => f.Kit.Link(f.Owner, f.Kit.Server).Hold();
        var ticket = f.Request(5);
        Assert.True(f.Kit.RunUntil(() => !ticket.Pending, 6));
        f.Kit.Link(f.Owner, f.Kit.Server).Release();
        f.Kit.RunUntil(() => false, .5f);
        Assert.Equal(new[] { HoldOutcomeKind.Aborted }, f.Outcomes.Select(o => o.Kind));
        Assert.Equal((1, 1), (f.Debits, f.Refunds));
        Assert.True(f.OwnerRules.Steps > 0, "the owner drove the body");
        var ending = Assert.Single(f.Endings);
        Assert.Equal(("Deadline reached", true, true, false),
            (ending.Reason, ending.PaymentConfirmed, ending.DriveGrantSent, ending.PayerCharged));
    }

    [Fact]
    public void AHoldRunToItsDeadlineIsCharged()
    {
        var f = new Field();
        f.Request(1);
        Assert.True(f.Kit.RunUntil(() => f.Outcomes.Count == 2, 6));
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, f.Outcomes.Select(o => o.Kind));
        Assert.Equal((1, 0), (f.Debits, f.Refunds));
        var ending = Assert.Single(f.Endings);
        Assert.Equal(("Deadline reached", true, true, true),
            (ending.Reason, ending.PaymentConfirmed, ending.DriveGrantSent, ending.PayerCharged));
    }

    [Fact]
    public void AHoldRefusedBeforePaymentIsNotCharged()
    {
        var f = new Field();
        var ticket = f.PayerScope.Request(f.Body.Key, new byte[] { 1 }, 1, () => false, _ => f.Refunds++, f.Outcomes.Add);
        Assert.True(f.Kit.RunUntil(() => !ticket.Pending && f.Endings.Count == 1, 6));
        var ending = Assert.Single(f.Endings);
        Assert.False(ending.PaymentConfirmed);
        Assert.False(ending.PayerCharged);
    }
}
