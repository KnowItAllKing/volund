using System.Reflection;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    private static int CountEntries(BodyHoldScope scope, string name) =>
        ((System.Collections.IDictionary)typeof(BodyHoldScope).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(scope)!).Count;

    [Fact]
    public void SlowPayerSendsItsAnswerTwiceAndKeepsTheOriginalTerms()
    {
        var s = new Setup();
        s.Kit.Link(s.Kit.Server, s.Payer).Delay = .2;
        s.Kit.Link(s.Payer, s.Kit.Server).Delay = .2;
        var t = s.Request(8);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 4));
        Assert.Equal(1, s.Debits);
        Assert.Equal(HoldOutcomeKind.Committed, Assert.Single(s.Outcomes));
        var first = s.O.Last;
        Assert.Equal(first.Start + 8, first.Deadline);
        s.Kit.RunUntil(() => false, 1);
        Assert.True(s.Kit.Trace.Count(e => e.Kind == "receive" && e.From == s.Payer.Peer && Message(e)?.Op == HoldOp.Paid) >= 2);
        Assert.Equal(first.Start, s.O.Last.Start);
        Assert.Equal(first.Deadline, s.O.Last.Deadline);
        Assert.Equal(first.Deadline, t.Frame.Deadline);
    }

    [Fact]
    public void PaymentCannotCommitBeforeAnAppliedPhysicsCommand()
    {
        var s = new Setup();
        var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.Debits == 1, 2));
        s.Body.Loaded(s.Owner).Motion.Subject.Gate(new Source("example", "gate"), new[] { Source }, _ => "blocked");
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 3));
        Assert.Equal(0, s.Body.Loaded(s.Owner).Motion.Writes);
        Assert.Equal(1, s.Refunds);
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
    }

    [Fact]
    public void StartReceiptUsesItsArrivalTimeAtTheBoundary()
    {
        bool observedStart = false, observedAbort = false;
        for (int i = 86; i <= 106; i++)
        {
            var s = new Setup();
            var t = s.Request();
            Assert.True(s.Kit.RunUntil(() => s.Debits > 0, 2));
            s.Kit.Link(s.Owner, s.Kit.Server).Delay = i / 100d;
            Assert.True(s.Kit.RunUntil(() => !t.Pending, 4));
            s.Kit.RunUntil(() => false, .3f);
            var paid = s.Kit.Trace.First(e => e.Kind == "receive" && Message(e)?.Op == HoldOp.Paid);
            var started = s.Kit.Trace.First(e => e.Kind == "receive" && Message(e)?.Op == HoldOp.Started);
            bool inTime = started.Time < paid.Time + 1;
            observedStart |= inTime;
            observedAbort |= !inTime;
            Assert.Equal(inTime ? HoldOutcomeKind.Committed : HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
            Assert.Equal(inTime ? 0 : 1, s.Refunds);
        }
        Assert.True(observedStart && observedAbort);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissedReceiptIsRecoveredOnRelogOrExpiresIfThePayerStaysAway(bool returns)
    {
        var s = new Setup(); var t = s.Request(1);
        Assert.True(s.Kit.RunUntil(() => s.Debits == 1, 1));
        s.Kit.Link(s.Kit.Server, s.Payer).Hold();
        Assert.True(s.Kit.RunUntil(() => s.O.Steps > 0, 1));
        s.Kit.RunUntil(() => false, 2);
        Assert.True(t.Pending);
        Assert.Equal(1, CountEntries(s.ServerScope, "receipts"));
        s.Kit.Disconnect(s.Payer);
        s.Kit.Link(s.Kit.Server, s.Payer).Release();
        if (returns)
        {
            s.Kit.Relog(s.Payer);
            Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 2));
            Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, s.Outcomes);
            Assert.Equal(0, s.Refunds);
            s.Kit.RunUntil(() => false, .2f);
        }
        else
        {
            s.Kit.Step(59);
            s.Kit.Step(2);
            Assert.Equal(0, CountEntries(s.ServerScope, "receipts"));
            s.Kit.Step(6);
            Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
            Assert.Equal(1, s.Refunds);
        }
        Assert.Equal(0, CountEntries(s.ServerScope, "receipts"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ServiceStopSettlesPaidPendingTicketEvenWhenDeliveryFails(bool server, bool loseNotice)
    {
        var s = new Setup(); var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.Debits == 1, 1));
        if (loseNotice) s.Kit.Link(s.Kit.Server, s.Payer).Hold();
        (server ? s.Kit.Server : s.Payer).Holds.Service.Close();
        if (loseNotice) s.Kit.Step(76);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 1));
        Assert.Equal(1, s.Debits);
        Assert.Equal(1, s.Refunds);
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
        s.Kit.Link(s.Kit.Server, s.Payer).Release();
        s.Kit.RunUntil(() => false, .4f);
        Assert.Single(s.Outcomes);
    }

    [Fact]
    public void ReleaseDuringStartingRefundsDespiteAppliedCommands()
    {
        var s = new Setup();
        var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.Debits > 0, 1));
        s.Kit.Link(s.Owner, s.Kit.Server).Hold();
        Assert.True(s.Kit.RunUntil(() => s.O.Steps > 0, 1));
        Assert.True(s.PayerScope.Release(t.Id));
        Assert.True(s.Kit.RunUntil(() => !t.Pending, .3f));
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
        Assert.Equal(1, s.Refunds);
    }

    [Fact]
    public void ReleasingAndReplacingInTheSameScopeClearsTheFormerOwnersCopy()
    {
        var s = new Setup(); var original = s.Start();
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        Assert.True(s.ServerScope.Release(original.Id));
        var second = s.PayerScope.Request(s.Body.Key, Array.Empty<byte>(), 10, () => false, _ => { }, _ => { });
        Assert.True(s.Kit.RunUntil(() => s.S.Admissions == 2, 1));
        Assert.NotNull(s.Body.DataSeenBy(s.Owner, HoldNote.Name));
        s.Kit.Link(s.Kit.Server, s.Owner).Release();
        Assert.True(s.Kit.RunUntil(() => !second.Pending, 2));
        Assert.Null(s.Body.DataSeenBy(s.Owner, HoldNote.Name));
        Assert.Empty(s.Body.Data);
        Assert.False(s.OwnerScope.Refresh(s.Body.Key));
        Assert.Equal(0, s.Refunds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SkipAndJumpEndAHoldWhileTheOwnersClockStillTrailsTheServer(bool sleep)
    {
        var s = new Setup(); s.Start();
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        var original = s.O.Last;
        if (sleep) s.Kit.StartSleepSkip(s.Kit.WorldTime + 600);
        else s.Kit.JumpWorldTime(40);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 1));
        Assert.True(s.Owner.Clock.RawNow < original.Deadline);
        Assert.True(s.Kit.WorldTime >= original.Deadline);
        s.Kit.RunUntil(() => false, 2);
        int steps = s.O.Steps;
        s.Kit.Link(s.Kit.Server, s.Owner).Release();
        s.Kit.RunUntil(() => false, .6f);
        Assert.Equal(steps, s.O.Steps);
        Assert.Equal(0, s.Refunds);
    }
}
