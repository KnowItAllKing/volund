using System.Numerics;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    [Fact]
    public void BoundedReceiptsChargeTheirOwnPayerAndLeaveScopeAdmissionAvailable()
    {
        var s = new Setup();
        var peer = s.Kit.Server.Protocol.Connection(s.Owner.Peer);
        for (int i = 0; i < 1025; i++)
        {
            s.ServerScope.RememberReceipt(Guid.NewGuid(), Guid.NewGuid(), peer, (true, -i), 12, "");
            if (i == 0) s.Kit.Step();
        }
        Assert.Equal(1024, CountEntries(s.ServerScope, "receipts"));
        Assert.Equal(0, s.ServerScope.Count((true, 0), default));
        Assert.Equal(1, s.ServerScope.Count((true, -1024), default));
        s.Start();
    }

    [Fact]
    public void FullSocketOrIneligibleTargetsDoNotSpendTheDispatchBudget()
    {
        var dispatch = new HoldDispatch();
        var owner = new PeerConnection(1, 1, new object());
        for (uint i = 1; i <= 100; i++) dispatch.Track(new ObjectKey(1, i), owner, 0, .5);
        var sent = new List<uint>();
        dispatch.Tick(0, (_, key, _) =>
        {
            if (key.Id <= 50) return false;
            sent.Add(key.Id);
            return true;
        });
        Assert.Equal(Enumerable.Range(51, 50).Select(x => (uint)x), sent);
    }

    [Fact]
    public void OwnerRefreshesAreCoalescedAndNeverReviveReleasedOrExpiredHolds()
    {
        var s = new Setup(stationary: true); var ticket = s.Start();
        Assert.True(s.OwnerScope.Refresh(s.Body.Key));
        int before = LiveSends(s, s.Owner);
        Assert.True(s.Kit.RunUntil(() => LiveSends(s, s.Owner) > before, .2f));
        for (int i = 0; i < 10; i++) { Assert.True(s.OwnerScope.Refresh(s.Body.Key)); s.Kit.Step(); }
        Assert.Equal(before + 1, LiveSends(s, s.Owner));
        s.ServerScope.Release(ticket.Id);
        Assert.True(s.Kit.RunUntil(() => s.OwnerScope.Read(s.Body.Key, new()) == 0, 1));
        Assert.False(s.OwnerScope.Refresh(s.Body.Key));
        var next = s.Request(.5);
        Assert.True(s.Kit.RunUntil(() => !next.Pending, 1));
        s.Kit.RunUntil(() => false, 1);
        Assert.False(s.OwnerScope.Refresh(s.Body.Key));
        Assert.Equal(2, s.Debits);
    }

    [Theory]
    [InlineData("unpaid")]
    [InlineData("release")]
    [InlineData("late")]
    public void WithheldConfirmationCanBeCancelledWithoutADebit(string what)
    {
        var s = new Setup();
        var ticket = s.Request();
        s.Kit.Link(s.Kit.Server, s.Payer).Hold();
        Assert.True(s.Kit.RunUntil(() => s.O.Reservations == 1, 1));
        if (what == "release")
        {
            Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Any(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Confirm), .4f));
            s.PayerScope.Release(ticket.Id);
        }
        if (what == "late") s.Kit.Step(5.1f);
        if (what == "unpaid") s.Kit.Disconnect(s.Payer);
        s.Kit.Link(s.Kit.Server, s.Payer).Release();
        if (what == "unpaid") s.Kit.Relog(s.Payer);
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 2));
        Assert.Equal(0, s.Debits);
        Assert.Equal(0, s.Refunds);
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
        Assert.Equal(0, CountEntries(s.PayerScope, "tickets"));
    }

    [Fact]
    public void ReleasingBeforeTheRequestArrivesPreventsLateAdmission()
    {
        var s = new Setup();
        s.Kit.Link(s.Payer, s.Kit.Server).Reorder = .1;
        // Handle the two normal messages in the order a resumed link can deliver them.
        var t = s.Request();
        Assert.True(s.PayerScope.Release(t.Id));
        var sender = s.Kit.Server.Protocol.Connection(s.Payer.Peer);
        s.ServerScope.Receive(sender, false, t.Frame.Copy(HoldOp.Release));
        s.ServerScope.Receive(sender, false, t.Frame);
        Assert.Equal(0, s.S.Admissions);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 1));
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReservationEndsImmediatelyWhenItsPayerOrOwnerLeaves(bool payerLeaves)
    {
        var s = new Setup();
        s.Kit.Link(s.Kit.Server, s.Payer).Hold();
        var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.O.Reservations > 0, 1));
        s.Kit.RunUntil(() => false, .1f);
        if (payerLeaves) s.Kit.Disconnect(s.Payer);
        else s.Kit.Handoff(s.Body, s.Payer, s.Kit.Server);
        s.Kit.Step();
        Assert.Equal(0, CountEntries(s.ServerScope, "operations"));
        Assert.Equal(0, s.Debits);
        Assert.Equal(0, s.O.Steps);
    }

    [Theory]
    [InlineData("reservation expired")]
    [InlineData("owner moved")]
    [InlineData("world deadline")]
    public void ChargeAndStartRecheckTheirConditionsInTheArrivalUpdate(string changed)
    {
        var s = new Setup(stationary: true); var t = s.Request(.6);
        Assert.True(s.Kit.RunUntil(() => s.Debits == 1, 1));
        if (changed == "reservation expired")
            s.Kit.Step(1.01f);
        else if (changed == "owner moved")
        {
            s.Kit.Load(s.Payer, s.Body);
            s.Kit.Handoff(s.Body, s.Payer, s.Kit.Server);
            s.Kit.Step();
            Assert.Equal(0, CountEntries(s.ServerScope, "operations"));
        }
        else
        {
            Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Any(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Started), .5f));
            s.Kit.JumpWorldTime(1);
        }
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 2));
        Assert.Equal(new[] { HoldOutcomeKind.Aborted }, s.Outcomes);
        Assert.Equal(1, s.Refunds);
    }

    [Fact]
    public void OwnerPreparationRepeatsOnlyAfterTheResendIntervalWhenReadyWasLost()
    {
        var s = new Setup();
        var ticket = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Any(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Offer), .3f));
        s.Kit.Link(s.Owner, s.Kit.Server).Disconnected = true;
        Assert.True(s.Kit.RunUntil(() => s.O.Reservations == 1, .1f));
        s.Kit.Link(s.Owner, s.Kit.Server).Disconnected = false;
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 2));
        Assert.Equal(HoldOutcomeKind.Committed, Assert.Single(s.Outcomes));
        Assert.Equal(1, s.O.Reservations);
        var first = s.Kit.Trace.First(e => e.Kind == "drop" && e.From == s.Owner.Peer);
        var next = s.Kit.Trace.First(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Ready);
        Assert.InRange(next.Time - first.Time, .49, .85);
    }

    [Fact]
    public void OwnerRefusalIsCachedAndReportedAgainWhenItsFirstReplyWasLost()
    {
        var s = new Setup(stationary: true);
        s.Start();
        s.O.Allow = false;
        s.Kit.Unload(s.Owner, s.Body); s.Kit.Load(s.Owner, s.Body);
        Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Any(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Refresh), .6f));
        s.Kit.Step();
        s.Kit.Link(s.Owner, s.Kit.Server).Disconnected = true;
        Assert.True(s.Kit.RunUntil(() => s.O.Restorations > 0, .2f));
        s.Kit.Link(s.Owner, s.Kit.Server).Disconnected = false;
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), .9f));
        Assert.Equal(1, s.O.Restorations);
        Assert.Equal(0, s.Refunds);
    }

    [Fact]
    public void AnOversizedPreparationIsDeclinedBeforeTheServerTimesOut()
    {
        var s = new Setup(); s.O.DataSize = 1025;
        var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => !t.Pending, .4f));
        Assert.Contains(s.Kit.Trace, e => e.Kind == "send" && Message(e)?.Op == HoldOp.Decline);
        Assert.Equal(0, s.Debits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScopeDisposalCleansItsOwnSideBeforeAnyNetworkRoundTrip(bool server)
    {
        var s = new Setup(stationary: true); s.Start();
        if (server)
        {
            s.ServerScope.Dispose();
            Assert.Equal(1, CountEntries(s.ServerScope, "emptyRecords"));
            Assert.Equal(0, CountEntries(s.ServerScope, "operations"));
            Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), .4f));
        }
        else
        {
            s.OwnerScope.Dispose();
            Assert.Null(s.Body.DataSeenBy(s.Owner, HoldNote.Name));
            Assert.Equal(0, CountEntries(s.OwnerScope, "drivers"));
        }
    }

    [Fact]
    public void ClearedOwnerAcknowledgementRetiresServerResends()
    {
        var s = new Setup(stationary: true); var t = s.Start();
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        Assert.True(s.ServerScope.Release(t.Id));
        s.Kit.RunUntil(() => false, 1);
        Assert.Equal(1, CountEntries(s.ServerScope, "emptyRecords"));
        s.Kit.Link(s.Kit.Server, s.Owner).Release();
        Assert.True(s.Kit.RunUntil(() => CountEntries(s.ServerScope, "emptyRecords") == 0, .2f));
        Assert.Null(s.Body.DataSeenBy(s.Owner, HoldNote.Name));
        Assert.Contains(s.Kit.Trace, e => e.Kind == "receive" && e.From == s.Owner.Peer && Message(e)?.Op == HoldOp.Seen);
    }

    [Fact]
    public void MovingOwnerRelinquishesAndTheSuccessorRestoresTheOriginalDeadline()
    {
        var s = new Setup(); s.Start();
        Assert.True(s.Kit.RunUntil(() => s.Body.PositionSeenBy(s.Payer)?.X > 0, 1));
        double deadline = s.O.Last.Deadline;
        var old = s.Body.Loaded(s.Owner);
        int writes = old.Motion.Writes;
        s.Kit.Load(s.Payer, s.Body);
        s.Kit.Handoff(s.Body, s.Payer, s.Owner);
        Assert.True(s.Kit.RunUntil(() => s.P.Steps > 0, 1));
        Assert.Equal(writes, old.Motion.Writes);
        Assert.Equal(deadline, s.P.Last.Deadline);
        Assert.Equal(1, s.Debits);
        Assert.True(s.PayerScope.Release(s.P.Last.HoldId));
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 1));
        Assert.Equal(0, s.Refunds);
    }
}
