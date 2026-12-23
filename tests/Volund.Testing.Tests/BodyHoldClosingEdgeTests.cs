using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    [Fact]
    public void IsClosingRemainsTrueInsideFinalOutcomeCallbackUntilCloseRuns()
    {
        var s = new Setup();
        bool? closingInCallback = null;
        Exception registerInCallback = null;
        var outcomes = new List<HoldOutcomeKind>();
        s.PayerScope.Request(s.Body.Key, new byte[] { 1 }, 10, () => true, _ => { }, o =>
        {
            outcomes.Add(o.Kind);
            if (o.Kind == HoldOutcomeKind.Ended)
            {
                closingInCallback = s.Payer.Holds.IsClosing(Source);
                try { s.Payer.Holds.Register(Source, new Rules()); }
                catch (Exception ex) { registerInCallback = ex; }
            }
        });
        Assert.True(s.Kit.RunUntil(() => outcomes.Count == 1, 3));
        s.PayerScope.Dispose();
        Assert.True(s.Payer.Holds.IsClosing(Source));
        Assert.True(s.Kit.RunUntil(() => outcomes.Count == 2, 3));
        Assert.Equal(true, closingInCallback);
        Assert.IsType<ArgumentException>(registerInCallback);
        Assert.False(s.Payer.Holds.IsClosing(Source));
        s.Payer.Holds.Register(Source, new Rules());
    }

    [Fact]
    public void DuplicateCommittedFrameDoesNotExtendLocalEndBound()
    {
        var s = new Setup();
        var ticket = s.Start();
        double committed = s.Kit.Elapsed;
        s.Kit.RunUntil(() => false, 5);

        var serverConn = s.Payer.Protocol.Connection(s.Payer.Protocol.Server);
        var duplicate = new HoldFrame
        {
            Op = HoldOp.Committed, Id = ticket.Id, Receipt = ticket.Frame.Receipt, Target = s.Body.Key,
            Session = s.Payer.Protocol.Server, WorldUid = s.Kit.WorldUid, Deadline = s.Payer.WorldTime + 10
        };
        s.PayerScope.Receive(serverConn, true, duplicate);
        s.Kit.Disconnect(s.Payer);
        s.Payer.WorldGone = true;

        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 10));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.InRange(s.Kit.Elapsed - committed, 11.7, 12.2);
    }

    [Fact]
    public void CommittedTicketWithNoServerUsesRemainingWorldTimeAtCommit()
    {
        var s = new Setup();
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        s.Paying = () => toPayer.QueuedBytes = 10240;
        var ticket = s.Request(10);
        Assert.True(s.Kit.RunUntil(() => s.Kit.Server.Protocol.KeptCount == 1, 3));
        s.Kit.RunUntil(() => false, 4);
        toPayer.QueuedBytes = 0;
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 2));
        Assert.Equal(HoldOutcomeKind.Committed, Assert.Single(s.Outcomes));
        double committed = s.Kit.Elapsed;

        s.Kit.Disconnect(s.Payer);
        s.Payer.WorldGone = true;
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 10));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.InRange(s.Kit.Elapsed - committed, 7.5, 8.6);
    }

    [Fact]
    public void CommittedTicketLocalEndBoundClampsRemainingTimeToRequestedSeconds()
    {
        var s = new Setup();
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        s.Paying = () => toPayer.Hold();
        var ticket = s.Request(4);
        Assert.True(s.Kit.RunUntil(() => s.Debits == 1, 3));

        var serverConn = s.Payer.Protocol.Connection(s.Payer.Protocol.Server);
        var skewed = new HoldFrame
        {
            Op = HoldOp.Committed, Id = ticket.Id, Receipt = ticket.Frame.Receipt, Target = s.Body.Key,
            Session = s.Payer.Protocol.Server, WorldUid = s.Kit.WorldUid, Deadline = s.Payer.WorldTime + 50
        };
        double committed = s.Kit.Elapsed;
        s.PayerScope.Receive(serverConn, true, skewed);
        s.Kit.Disconnect(s.Payer);
        s.Payer.WorldGone = true;

        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 8));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.InRange(s.Kit.Elapsed - committed, 5.8, 6.2);
    }

    private static void ServesTwoHolds(Setup s, BodyHoldScope scope, Rules owner)
    {
        for (int hold = 1; hold <= 2; hold++)
        {
            var body = s.Kit.Spawn("body", default, s.Payer);
            Assert.True(s.Kit.RunUntilServerHas(body));
            var outcomes = new List<HoldOutcome>();
            int debits = 0, refunds = 0;
            var ticket = scope.Request(body.Key, new byte[] { 1 }, 5, () => { debits++; return true; }, _ => refunds++, outcomes.Add);
            Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 3));
            Assert.True(s.Kit.RunUntil(() => outcomes.Count == 2, 7));
            Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, outcomes.Select(o => o.Kind));
            Assert.Equal(DeadlineReached, outcomes[1].Reason);
            Assert.Equal((1, 0), (debits, refunds));
            Assert.Equal(hold, owner.Reservations);
            Assert.Equal(0, owner.Restorations);
        }
    }

    private static void Reconnect(Setup s)
    {
        s.Kit.Connect(s.Payer);
        Assert.True(s.Kit.RunUntil(() => s.Payer.Ready.Count > 0, 3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AScopeRegisteredAgainInTheLastTimedCallbackWorks(bool fromTheRefund)
    {
        var s = new Setup();
        var rules = new Rules();
        BodyHoldScope fresh = null;
        void RegisterAgain()
        {
            s.PayerScope.Dispose();
            Assert.False(s.Payer.Holds.IsClosing(Source));
            fresh = s.Payer.Holds.Register(Source, rules);
        }
        int debits = 0, refunds = 0;
        var outcomes = new List<HoldOutcomeKind>();
        s.PayerScope.Request(s.Body.Key, new byte[] { 1 }, 1, () => { debits++; return true; }, _ =>
        {
            refunds++;
            RegisterAgain();
        }, o =>
        {
            outcomes.Add(o.Kind);
            if (o.Kind == HoldOutcomeKind.Ended) RegisterAgain();
        });
        Assert.True(s.Kit.RunUntil(() => fromTheRefund ? debits == 1 : outcomes.Count == 1, 3));
        s.Kit.Disconnect(s.Payer);
        Assert.True(s.Kit.RunUntil(() => fresh != null, 70));
        Assert.Equal(fromTheRefund ? new[] { HoldOutcomeKind.Aborted } : new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, outcomes);
        Assert.Equal((1, fromTheRefund ? 1 : 0), (debits, refunds));

        Reconnect(s);
        ServesTwoHolds(s, fresh, rules);
        Assert.DoesNotContain(s.Kit.Trace, e => e.Kind == "warning");
    }

    [Fact]
    public void AServerScopeRegisteredAgainInItsEndingListenerWorks()
    {
        var s = new Setup(admitRefusal: "Refused here");
        BodyHoldScope fresh = null;
        s.ServerScope.OperationEnded += _ =>
        {
            s.ServerScope.Dispose();
            fresh = s.Kit.Server.Holds.Register(Source, new Rules());
        };
        var refused = s.Request();
        Assert.True(s.Kit.RunUntil(() => !refused.Pending, 3));
        Assert.True(s.Kit.RunUntil(() => fresh != null, 1));
        ServesTwoHolds(s, s.PayerScope, s.P);
        Assert.DoesNotContain(s.Kit.Trace, e => e.Kind == "warning");
    }

    [Fact]
    public void AScopeDisposedBeforeItsLastTimedCallbackIsStillClosingInsideIt()
    {
        var s = new Setup();
        bool? closing = null;
        Exception refused = null;
        var ticket = s.PayerScope.Request(s.Body.Key, new byte[] { 1 }, 1, () => true, _ => { }, o =>
        {
            if (o.Kind != HoldOutcomeKind.Ended) return;
            closing = s.Payer.Holds.IsClosing(Source);
            refused = Record.Exception(() => s.Payer.Holds.Register(Source, new Rules()));
        });
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 3));
        s.Kit.Disconnect(s.Payer);
        s.PayerScope.Dispose();
        Assert.True(s.Kit.RunUntil(() => closing != null, 5));
        Assert.True(closing);
        Assert.Contains("is still closing", Assert.IsType<ArgumentException>(refused).Message);
        Assert.False(s.Payer.Holds.IsClosing(Source));
        var rules = new Rules();
        var fresh = s.Payer.Holds.Register(Source, rules);
        Reconnect(s);
        ServesTwoHolds(s, fresh, rules);
    }

    [Fact]
    public void ClosingAScopeAgainLeavesTheOneRegisteredAfterIt()
    {
        var s = new Setup();
        s.PayerScope.Dispose();
        var rules = new Rules();
        var fresh = s.Payer.Holds.Register(Source, rules);
        s.PayerScope.Close();
        s.Payer.Holds.Service.Remove(s.PayerScope);
        ServesTwoHolds(s, fresh, rules);
    }
}
