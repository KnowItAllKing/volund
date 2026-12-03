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

    [Fact]
    public void ADeclinedPaymentIsNotAskedAgainOnADuplicateConfirmation()
    {
        var f = new Setup();
        f.Kit.Link(f.Kit.Server, f.Payer).Duplicate = 1;
        int asked = 0, refunds = 0;
        var outcomes = new List<HoldOutcomeKind>();
        var t = f.PayerScope.Request(f.Body.Key, new byte[] { 1 }, 5, () => { asked++; return asked > 1; }, _ => refunds++, o => outcomes.Add(o.Kind));
        Assert.True(f.Kit.RunUntil(() => !t.Pending, 4));
        f.Kit.RunUntil(() => false, 1);
        Assert.Equal(1, asked);
        Assert.Equal(0, refunds);
        Assert.Equal(new[] { HoldOutcomeKind.Aborted }, outcomes);
    }

    [Theory]
    [InlineData("other connection, right secret")]
    [InlineData("payer connection, wrong secret")]
    public void APaymentAnswerNeedsThePayersConnectionAndTheSecret(string forged)
    {
        var f = new Setup();
        int debits = 0;
        var t = f.PayerScope.Request(f.Body.Key, new byte[] { 1 }, 5, () =>
        {
            debits++;
            f.Kit.Link(f.Payer, f.Kit.Server).Hold();
            return true;
        }, _ => { }, _ => { });
        Assert.True(f.Kit.RunUntil(() => debits == 1, 3));
        Assert.Equal("Confirming", ServerPhase(f.ServerScope, t.Id));
        var paid = t.Frame.Copy(HoldOp.Paid);
        long from = f.Payer.Peer;
        if (forged == "other connection, right secret") from = f.Owner.Peer;
        else paid.Receipt = Guid.NewGuid();
        f.ServerScope.Receive(f.Kit.Server.Protocol.Connection(from), false, paid);
        Assert.Equal("Confirming", ServerPhase(f.ServerScope, t.Id));
    }

    [Fact]
    public void AClearIsAcknowledgedOnlyByTheBodysOwner()
    {
        var f = new Setup();
        var t = f.PayerScope.Request(f.Body.Key, new byte[] { 1 }, 20, () => true, _ => { }, _ => { });
        Assert.True(f.Kit.RunUntil(() => !t.Pending, 4));
        f.Kit.Link(f.Owner, f.Kit.Server).Hold();
        Assert.True(f.ServerScope.Release(t.Id));
        f.Kit.Step();
        var clears = (System.Collections.IDictionary)typeof(BodyHoldScope).GetField("emptyRecords", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f.ServerScope);
        Assert.Single(clears);
        object entry = clears[f.Body.Key];
        var clear = (HoldFrame)entry.GetType().GetField("Item1").GetValue(entry);
        f.ServerScope.Receive(f.Kit.Server.Protocol.Connection(f.Payer.Peer), false, clear.Copy(HoldOp.Seen));
        Assert.Single(clears);
    }

    [Fact]
    public void SettlingARunningHoldNeedsTheReceiptSecret()
    {
        var f = new Setup();
        var t = f.PayerScope.Request(f.Body.Key, new byte[] { 1 }, 20, () =>
        {
            f.Kit.Link(f.Kit.Server, f.Payer).Hold();
            return true;
        }, _ => { }, _ => { });
        Assert.True(f.Kit.RunUntil(() => ServerPhase(f.ServerScope, t.Id) == "Running", 4));
        var forged = new HoldFrame { Op = HoldOp.Settled, Id = t.Id, Target = f.Body.Key, Session = f.Kit.Server.Peer,
            WorldUid = f.Kit.WorldUid, Receipt = Guid.NewGuid() };
        f.ServerScope.Receive(f.Kit.Server.Protocol.Connection(f.Payer.Peer), false, forged);
        Assert.True(f.ServerScope.Release(t.Id));
        Assert.Equal(1, CountEntries(f.ServerScope, "receipts"));
    }

    private static string ServerPhase(BodyHoldScope scope, Guid id)
    {
        var operations = (System.Collections.IDictionary)typeof(BodyHoldScope)
            .GetField("operations", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(scope);
        var operation = operations[id];
        return operation?.GetType().GetField("Phase", BindingFlags.NonPublic | BindingFlags.Instance)
            .GetValue(operation).ToString();
    }
}
