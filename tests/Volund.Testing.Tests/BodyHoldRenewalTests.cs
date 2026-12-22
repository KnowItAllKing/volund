using System.Reflection;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    [Theory]
    [InlineData(1, .2, 1.7)]
    [InlineData(HoldDispatch.OwnerLimit, .2, 1.7)]
    [InlineData(1, .5, 2)]
    [InlineData(HoldDispatch.OwnerLimit, .5, 2)]
    [InlineData(1, 1.5, 4)]
    [InlineData(HoldDispatch.OwnerLimit, 1.5, 4)]
    [InlineData(1, 2, 5)]
    [InlineData(HoldDispatch.OwnerLimit, 2, 5)]
    public void MinimumLeaseKeepsEveryStartedBodyMovingAcrossALostRenewal(int count, double resend, double threshold)
    {
        Assert.Throws<ArgumentException>(() => new Population(count, true, resend, Math.BitDecrement(threshold)));
        var group = new Population(count, true, resend, threshold, moving: true);
        var kit = group.Kit;
        Assert.All(group.Outcomes, o => Assert.Equal(HoldOutcomeKind.Committed, o.Result.Kind));
        foreach (var b in group.Bodies)
        {
            kit.Load(group.Destination, b);
            kit.Handoff(b, group.Destination, kit.Clients[(int)(b.Key.Id - 1) / 4]);
        }
        var motions = group.Bodies.Select(b => b.Loaded(group.Destination).Motion).ToArray();
        var writes = motions.Select(m => m.Writes).ToArray();
        var link = kit.Link(kit.Server, group.Destination);
        bool delayed = false;
        int cut = kit.Trace.Count;
        bool dropped = false;
        double end = kit.Elapsed + 12;
        while (kit.Elapsed < end)
        {
            kit.Step();
            for (int i = 0; i < motions.Length; i++)
            {
                if (writes[i] != 0 && writes[i] + 1 != motions[i].Writes)
                {
                    var history = new List<string>();
                    foreach (var e in kit.Trace.Where(e => e.To == group.Destination.Peer && (e.Kind == "send" || e.Kind == "drop") && IsRenewal(e)))
                        HoldRenewals.Read(Convert.FromBase64String(e.Data)[32..], kit.Server.Peer, kit.WorldUid, (_, f) =>
                        { if (f.Target.Equals(group.Bodies[i].Key)) history.Add($"{e.Kind} {e.Time:F2}/{f.Probe:F2}"); });
                    Assert.Fail($"Target {i} stopped at {kit.Elapsed:F2}: {string.Join(", ", history)}");
                }
                writes[i] = motions[i].Writes;
            }
            if (!delayed && writes.All(w => w > 0))
            {
                delayed = true;
                foreach (var direction in new[] { link, kit.Link(group.Destination, kit.Server) })
                {
                    direction.Delay = count == 1 ? .3 : .1;
                    direction.Jitter = .05;
                }
            }
            if (kit.Elapsed < end - 6 || dropped || writes.Any(w => w == 0)) continue;
            if (kit.Trace.Skip(cut).Any(t => t.Kind == "drop" && t.To == group.Destination.Peer && IsRenewal(t)))
            { link.Loss = 0; dropped = true; }
            else { link.Loss = 1; cut = kit.Trace.Count; }
        }
        Assert.True(dropped);
        Assert.Equal(count, group.Charges);
        Assert.Equal(count, group.Outcomes.Count);
    }

    [Theory]
    [InlineData("renewal")]
    [InlineData("snapshot")]
    [InlineData("clear")]
    public void AnOwnerWhoseSocketIsClosedIsAskedOnceAnIntervalNotEveryUpdate(string frame)
    {
        var group = new Population(1, distributed: frame == "snapshot");
        var kit = group.Kit;
        var owner = group.Destination;
        var link = kit.Link(kit.Server, owner);
        kit.RunUntil(() => false, 1);
        owner.SocketClosed = true;
        if (frame == "snapshot") kit.Handoff(group.Bodies[0], owner, kit.Server);
        if (frame == "clear") Assert.True(kit.RunUntil(() => group.Endings.Count == 1, 40));
        kit.RunUntil(() => false, 3);
        Assert.Equal(owner.Peer, group.Bodies[0].OwnerSeenBy(kit.Server));
        int asked = link.QueueReads;
        kit.RunUntil(() => false, 5);
        Assert.InRange(link.QueueReads - asked, 8, 12);
    }

    [Theory]
    [InlineData(.75, 2.5)]
    [InlineData(.9, 2.8)]
    public void MinimumInTheMiddleBandIsTwiceResendPlusOne(double resend, double minimum)
    {
        Assert.Throws<ArgumentException>(() => new Population(1, false, resend, Math.BitDecrement(minimum)));
        _ = new Population(1, false, resend, minimum);
    }

    [Theory]
    [InlineData(2.5, 60)]
    [InlineData(10, 1000)]
    public void ResendAboveTwoSecondsIsRefused(double resend, double confirm)
    {
        Assert.Throws<ArgumentException>(() => new Population(1, false, Math.BitIncrement(2.0), 60));
        Assert.Throws<ArgumentException>(() => new Population(1, false, resend, confirm));
        _ = new Population(1, false, 2, 5);
    }

    [Theory]
    [InlineData(.2, 1.7)]
    [InlineData(.5, 2)]
    [InlineData(1, 3)]
    [InlineData(1.5, 4)]
    [InlineData(2, 5)]
    public void OneLostRenewalAtEightPhasesKeepsTheDriverAtTheMinimum(double resend, double minimum)
    {
        Assert.Throws<ArgumentException>(() => new Population(1, false, resend, Math.BitDecrement(minimum)));
        for (int phase = 0; phase < 8; phase++)
        {
            var g = new Population(1, false, resend, minimum, moving: true);
            var kit = g.Kit;
            var owner = g.Destination;
            var down = kit.Link(kit.Server, owner);
            foreach (var link in new[] { down, kit.Link(owner, kit.Server) })
            {
                link.Delay = .3;
                link.Jitter = .05;
            }
            var motion = g.Bodies[0].Loaded(owner).Motion;
            int writes = motion.Writes;
            Assert.True(writes > 0);
            double loseAfter = kit.Elapsed + 3 + phase * resend / 8;
            double finish = loseAfter + 3 * resend + 1;
            int lost = 0;
            while (kit.Elapsed < finish)
            {
                if (kit.Elapsed >= loseAfter && lost == 0) down.Loss = 1;
                int cut = kit.Trace.Count;
                kit.Step();
                lost += kit.Trace.Skip(cut).Count(e => e.Kind == "drop" && e.To == owner.Peer && IsRenewal(e));
                if (lost > 0) down.Loss = 0;
                Assert.Equal(++writes, motion.Writes);
            }
            Assert.Equal(1, lost);
        }
    }

    [Fact]
    public void BriefConcentrationOfMovingHoldsDoesNotEndAnyOfThem()
    {
        var g = new Population(120, true, moving: true);
        var kit = g.Kit;
        Assert.True(kit.RunUntil(() => g.Bodies.All(b => b.PositionSeenBy(g.Destination)?.X > 0), 2));
        foreach (var b in g.Bodies)
        {
            kit.Load(g.Destination, b);
            kit.Handoff(b, g.Destination, kit.Server);
        }
        kit.Server.Holds.Service.Update();
        Assert.Equal(120, g.Bodies.Count(b => b.OwnerSeenBy(kit.Server) == g.Destination.Peer));
        Assert.True(kit.RunUntil(() => g.Bodies.All(b => b.OwnerSeenBy(kit.Server) != g.Destination.Peer), .5f));
        kit.RunUntil(() => false, 3);
        Assert.Equal(120, g.Outcomes.Count);
        Assert.All(g.Outcomes, o => Assert.Equal(HoldOutcomeKind.Committed, o.Result.Kind));
        Assert.All(g.Bodies, b => Assert.True(b.PositionSeenBy(kit.Clients[(int)(b.Key.Id - 1) / 4])?.X > 1));
        Assert.Equal(0, g.Refunds);
    }

    [Fact]
    public void UnownedHoldsShareNoDestinationBudgetAndRemainRestorable()
    {
        var g = new Population(101, true);
        foreach (var b in g.Bodies) g.Kit.Handoff(b, null, g.Kit.Clients[(int)(b.Key.Id - 1) / 4]);
        Assert.True(g.Kit.RunUntil(() => g.Bodies.All(b => b.OwnerSeenBy(g.Kit.Server) == 0), 1));
        g.Kit.RunUntil(() => false, 3);
        Assert.Equal(101, g.Outcomes.Count);
        var last = g.Bodies.Last();
        g.Kit.Load(g.Destination, last);
        g.Kit.Handoff(last, g.Destination, g.Kit.Server);
        Assert.True(g.Kit.RunUntil(() => last.Loaded(g.Destination).Motion.Writes > 0, 1));
        Assert.Equal(101, g.Charges);
    }

    [Fact]
    public void UnownedRequestIsRefusedBeforeCallingTheAdmissionPolicy()
    {
        var s = new Setup();
        var b = s.Kit.Spawn("body", default, null);
        var outcomes = new List<HoldOutcome>();
        s.PayerScope.Request(b.Key, Array.Empty<byte>(), 5, () => { s.Debits++; return true; }, _ => {}, outcomes.Add);
        Assert.True(s.Kit.RunUntil(() => outcomes.Count != 0, .5f));
        var result = Assert.Single(outcomes);
        Assert.Equal(HoldOutcomeKind.Aborted, result.Kind);
        Assert.Equal("No connected body owner", result.Reason);
        Assert.Equal(0, s.S.Admissions);
        Assert.Equal(0, s.Debits);
    }

    [Fact]
    public void RenewalAfterLocalOwnershipReturnsFetchesFullTerms()
    {
        var s = new Setup(stationary: true); s.Start();
        int before = s.Kit.Trace.Count;
        s.Kit.OwnerSyncDelay = 10;
        s.Kit.Handoff(s.Body, null, s.Owner);
        s.Kit.Step();
        s.Kit.Handoff(s.Body, s.Owner, s.Owner);
        Assert.True(s.Kit.RunUntil(() => s.O.Restorations == 1, .8f));
        var events = s.Kit.Trace.Skip(before).Where(t => t.Kind == "send").ToList();
        int renewal = events.FindIndex(t => t.To == s.Owner.Peer && IsRenewal(t));
        int request = events.FindIndex(t => t.From == s.Owner.Peer && Message(t)?.Op == HoldOp.Refresh);
        int full = events.FindIndex(t => t.To == s.Owner.Peer && Message(t)?.Op == HoldOp.Live);
        Assert.True(renewal >= 0 && request > renewal && full > request);
        Assert.Equal(1, s.Debits);
    }

    [Theory]
    [InlineData("deadline")]
    [InlineData("dispose")]
    [InlineData("close")]
    public void StaleOwnersLocalCleanupCannotPullTheServerAssignmentBack(string reason)
    {
        var s = new Setup(stationary: true); s.Start();
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        s.Kit.Link(s.Kit.Server, s.Owner).Delay = 1.5;
        s.Kit.Handoff(s.Body, s.Payer, s.Kit.Server);
        var before = s.Body.Views[s.Owner].DataRevision;
        Assert.Equal(s.Owner.Peer, s.Body.OwnerSeenBy(s.Owner));
        switch (reason)
        {
            case "deadline": s.Owner.ClockOffset = 20; s.Kit.Step(); break;
            case "dispose": s.OwnerScope.Dispose(); break;
            case "close": s.Owner.Holds.Service.Close(); break;
        }
        Assert.Null(s.Body.DataSeenBy(s.Owner, HoldNote.Name));
        Assert.Equal(before, s.Body.Views[s.Owner].DataRevision);
        for (int i = 0; i < 75; i++)
        {
            s.Kit.Step();
            Assert.Equal(s.Payer.Peer, s.Body.OwnerSeenBy(s.Kit.Server));
        }
    }

    [Fact]
    public void CurrentOwnerPublishesAbsenceOnceAndTheObserverDropsTheReleasedNote()
    {
        var s = new Setup(stationary: true); var t = s.Start();
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        Assert.True(s.PayerScope.Release(t.Id));
        Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Any(e => e.Kind == "receive" && e.To == s.Owner.Peer &&
            Message(e)?.Op == HoldOp.Empty), 1));
        var clear = Message(s.Kit.Trace.Last(e => e.Kind == "receive" && e.To == s.Owner.Peer && Message(e)?.Op == HoldOp.Empty));
        var revision = s.Body.Views[s.Owner].DataRevision;
        var connection = s.Owner.Protocol.Connection(s.Kit.Server.Peer);
        s.OwnerScope.Receive(connection, true, clear);
        Assert.Equal(revision, s.Body.Views[s.Owner].DataRevision);
        s.Kit.SetData(s.Body, s.Owner, HoldNote.Name, s.Body.DataSeenBy(s.Payer, HoldNote.Name));
        revision = s.Body.Views[s.Owner].DataRevision;
        s.OwnerScope.Receive(connection, true, clear);
        Assert.Null(s.Body.DataSeenBy(s.Owner, HoldNote.Name));
        Assert.Equal(revision, s.Body.Views[s.Owner].DataRevision);
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) == null, 1));
    }

    [Fact]
    public void SixSecondDecisionDelayKeepsTheDebitAndClosingEndsTheCommittedTicket()
    {
        var s = new Setup(); var t = s.Request(20);
        Assert.True(s.Kit.RunUntil(() => s.Debits == 1, 1));
        s.Kit.Link(s.Kit.Server, s.Payer).Hold();
        s.Kit.RunUntil(() => false, 6);
        Assert.True(t.Pending);
        s.Kit.Link(s.Kit.Server, s.Payer).Release();
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 1));
        Assert.Equal(HoldOutcomeKind.Committed, Assert.Single(s.Outcomes));
        s.Payer.Holds.Service.Close();
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, s.Outcomes);
        Assert.Equal(0, s.Refunds);
    }

    [Fact]
    public void DispatchOrdersUrgentRenewalFirstStartRetryOrdinaryRenewalAndClear()
    {
        var s = new Setup(stationary: true);
        var retryBody = s.Kit.Spawn("retry", default, s.Owner);
        var firstBody = s.Kit.Spawn("first", default, s.Owner);
        Assert.True(s.Kit.RunUntilServerHas(retryBody) && s.Kit.RunUntilServerHas(firstBody));
        var ended = s.Start();
        var owner = s.Kit.Server.Protocol.Connection(s.Owner.Peer);
        var service = s.Kit.Server.Holds.Service;
        var clear = s.Body.Key;
        Assert.True(s.ServerScope.Release(ended.Id));
        s.Kit.Link(s.Kit.Server, s.Owner).Loss = 1;
        s.Kit.Step();
        s.Kit.Link(s.Kit.Server, s.Owner).Loss = 0;
        var retry = retryBody.Key;
        s.PayerScope.Request(retry, Array.Empty<byte>(), 10, () => true, _ => {}, _ => {});
        bool LiveSent(ObjectKey key) => s.Kit.Trace.Any(t => t.Kind == "send" && Message(t) is { Op: HoldOp.Live } f && f.Target.Equals(key));
        Assert.True(s.Kit.RunUntil(() => LiveSent(retry), .5f));
        s.Kit.Unload(s.Owner, s.Kit.Find(retry));
        var first = firstBody.Key;
        s.PayerScope.Request(first, Array.Empty<byte>(), 10, () => true, _ => {}, _ => {});
        Assert.True(s.Kit.RunUntil(() => LiveSent(first), .5f));
        var dispatch = service.Dispatch;
        var now = s.Kit.Elapsed;
        var ordinary = new ObjectKey(5, 100);
        var urgent = new ObjectKey(5, 101);
        dispatch.Track(ordinary, owner, now, .5, Source, renew: true);
        dispatch.Track(urgent, owner, now, .5, Source, renew: true, urgentAt: now);
        foreach (var key in new[] { clear, retry, first }) dispatch.Refresh(key, owner, now, Source);
        var order = new List<ObjectKey>();
        dispatch.Tick(now, (_, key, _) => { order.Add(key); return true; },
            (_, batch) => { order.AddRange(batch.Select(t => t.Key)); return batch; });
        Assert.Equal(new[] { urgent, first, retry, ordinary, clear }, order);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverflowRequiresTwoAndAHalfUninterruptedSecondsOnTheSameOwner(bool changeOwner)
    {
        var g = new Population(HoldDispatch.OwnerLimit + 1, true);
        var kit = g.Kit;
        Assert.True(kit.RunUntil(() => g.Bodies.All(b => b.DataSeenBy(g.Destination, HoldNote.Name) != null), 1));
        foreach (var b in g.Bodies)
        {
            kit.Load(g.Destination, b);
            kit.Handoff(b, g.Destination, kit.Server);
        }
        kit.Server.Holds.Service.Update();
        kit.RunUntil(() => false, 2.3f);
        Assert.Equal(HoldDispatch.OwnerLimit + 1, g.Outcomes.Count);
        if (changeOwner)
        {
            var next = kit.Clients[0];
            next.ReferencePosition = g.Destination.ReferencePosition;
            foreach (var body in g.Bodies) kit.Handoff(body, next, kit.Server);
        }
        else
        {
            kit.Handoff(g.Bodies[0], null, kit.Server);
            kit.Step();
            kit.Handoff(g.Bodies[0], g.Destination, kit.Server);
        }
        kit.Server.Holds.Service.Update();
        kit.RunUntil(() => false, 2.46f);
        Assert.Equal(HoldDispatch.OwnerLimit + 1, g.Outcomes.Count);
        Assert.True(kit.RunUntil(() => g.Outcomes.Count == HoldDispatch.OwnerLimit + 2, .15f));
        var end = Assert.Single(g.Outcomes, o => o.Result.Kind == HoldOutcomeKind.Ended);
        Assert.Equal(HoldDispatch.OwnerLimit, end.Index);
        Assert.Equal("Owner renewal capacity reached", end.Result.Reason);
        Assert.Equal(0, g.Refunds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADelayedClearCannotPublishAfterItsAuthorityEnds(bool acknowledge)
    {
        var s = new Setup(stationary: true); var ticket = s.Start();
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        Assert.True(s.ServerScope.Release(ticket.Id));
        bool WasClearSent() => s.Kit.Trace.Any(e => e.Kind == "send" && e.To == s.Owner.Peer && Message(e)?.Op == HoldOp.Empty);
        Assert.True(s.Kit.RunUntil(WasClearSent, .5f));
        var clear = Message(s.Kit.Trace.Last(e => e.Kind == "send" && e.To == s.Owner.Peer && Message(e)?.Op == HoldOp.Empty));
        s.Kit.OwnerSyncDelay = 10;
        var down = s.Kit.Link(s.Kit.Server, s.Owner);
        down.Hold();
        s.Kit.Handoff(s.Body, s.Payer, s.Kit.Server);
        if (acknowledge)
        {
            Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Any(e => e.Kind == "send" && e.To == s.Owner.Peer &&
                Message(e) is { Op: HoldOp.Revoke } f && f.Revision == clear.Revision), .4f));
            var revoke = clear.Copy(HoldOp.Revoke);
            s.OwnerScope.Receive(s.Owner.Protocol.Connection(s.Kit.Server.Peer), true, revoke);
        }
        else s.Kit.RunUntil(() => false, 2.1f);
        Assert.Equal(s.Owner.Peer, s.Body.OwnerSeenBy(s.Owner));
        var revision = s.Body.Views[s.Owner].DataRevision;
        s.OwnerScope.Receive(s.Owner.Protocol.Connection(s.Kit.Server.Peer), true, clear);
        Assert.Equal(revision, s.Body.Views[s.Owner].DataRevision);
        Assert.Equal(s.Payer.Peer, s.Body.OwnerSeenBy(s.Kit.Server));
    }

    [Fact]
    public void AFullOwnerKeepsItsCurrentDriversUntilEarlierArrivalsHaveRoom()
    {
        var g = new Population(HoldDispatch.OwnerLimit + 20, true);
        var kit = g.Kit;
        Assert.True(kit.RunUntil(() => g.Bodies.All(b => b.DataSeenBy(g.Destination, HoldNote.Name) != null), 1));
        void Move(IEnumerable<KitObject> bodies)
        {
            foreach (var b in bodies)
            {
                kit.Load(g.Destination, b);
                kit.Handoff(b, g.Destination, kit.Server);
            }
        }
        var existing = g.Bodies.Skip(20).ToArray();
        Move(existing);
        Assert.True(kit.RunUntil(() => existing.All(b => b.Loaded(g.Destination).Motion.Writes > 0), 5));
        Move(g.Bodies.Take(20));
        var before = existing.Select(b => b.Loaded(g.Destination).Motion.Writes).ToArray();
        for (int step = 1; step <= 120; step++)
        {
            kit.Step();
            for (int i = 0; i < existing.Length; i++)
                Assert.Equal(before[i] + step, existing[i].Loaded(g.Destination).Motion.Writes);
            Assert.All(g.Bodies.Take(20), b => Assert.Equal(0, b.Loaded(g.Destination).Motion.Writes));
        }
        Assert.True(kit.RunUntil(() => g.Bodies.Take(20).All(b => b.Loaded(g.Destination).Motion.Writes > 0), 2));
        g.AssertContinuous(g.Bodies.Take(HoldDispatch.OwnerLimit));
        Assert.Equal(Enumerable.Range(HoldDispatch.OwnerLimit, 20),
            g.Outcomes.Where(o => o.Result.Kind == HoldOutcomeKind.Ended).Select(o => o.Index).Order());
        Assert.Equal(0, g.Refunds);
    }

    [Fact]
    public void RelogBeforePaymentAbortsAtTheConnectionChange()
    {
        var s = new Setup();
        s.Kit.Link(s.Kit.Server, s.Payer).Hold();
        var ticket = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.O.Reservations == 1, .5f));
        s.Kit.Relog(s.Payer);
        s.Kit.Step();
        Assert.False(ticket.Pending);
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
        Assert.Equal(0, s.Debits);
    }

    [Fact]
    public void AdmissionWithdrawsAnUnacknowledgedClearBeforeReservingAgain()
    {
        var s = new Setup(stationary: true);
        var first = s.Start();
        s.ServerScope.Release(first.Id);
        Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Any(e => e.Kind == "send" && e.To == s.Owner.Peer &&
            Message(e)?.Op == HoldOp.Empty), .5f));
        var up = s.Kit.Link(s.Owner, s.Kit.Server);
        up.Loss = 1;
        s.Kit.Step();
        Assert.Contains(s.Kit.Trace, e => e.Kind == "drop" && e.From == s.Owner.Peer);
        up.Loss = 0;
        var next = s.Request();
        Assert.True(s.Kit.RunUntil(() => !next.Pending, .5f));
        Assert.Equal(HoldOutcomeKind.Committed, s.Outcomes.Last());
        Assert.Equal(2, s.Debits);
    }

    [Fact]
    public void FullRestoreInFlightAtReassignmentKeepsTheIdenticalNoteRevision()
    {
        var s = new Setup(stationary: true); s.Start();
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        var before = s.Body.Views[s.Owner].DataRevision;
        s.Kit.Unload(s.Owner, s.Body);
        s.Kit.Load(s.Owner, s.Body);
        s.Kit.Link(s.Kit.Server, s.Owner).Delay = .2;
        var cut = s.Kit.Trace.Count;
        Assert.True(s.OwnerScope.Refresh(s.Body.Key));
        Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Skip(cut).Any(e => e.Kind == "send" &&
            e.To == s.Owner.Peer && Message(e)?.Op == HoldOp.Live), .2f));
        s.Kit.Handoff(s.Body, s.Payer, s.Kit.Server);
        Assert.True(s.Kit.RunUntil(() => s.O.Restorations == 1, .3f));
        Assert.Equal(s.Owner.Peer, s.Body.OwnerSeenBy(s.Owner));
        Assert.Equal(before, s.Body.Views[s.Owner].DataRevision);
        for (int i = 0; i < 40; i++)
        {
            s.Kit.Step();
            Assert.Equal(s.Payer.Peer, s.Body.OwnerSeenBy(s.Kit.Server));
        }
    }

    [Fact]
    public void ARelayedRenewalDoesNotExtendTheOwnersLease()
    {
        var f = new Setup();
        var t = f.PayerScope.Request(f.Body.Key, new byte[] { 1 }, 30, () => true, _ => { }, _ => { });
        Assert.True(f.Kit.RunUntil(() => !t.Pending, 4));
        var body = f.Body.Loaded(f.Owner).Motion;
        f.Kit.RunUntil(() => false, 1);
        var notes = new List<HoldObservation>();
        Assert.Equal(1, f.OwnerScope.Read(f.Body.Key, notes));
        f.Kit.Link(f.Kit.Server, f.Owner).Hold();
        double cut = f.Kit.Elapsed, lastWrite = cut;
        int writes = body.Writes;
        var receive = typeof(HoldService).GetMethod("ReceiveRenewals", BindingFlags.NonPublic | BindingFlags.Instance);
        var service = f.Owner.Holds.Service;
        var relayed = f.Owner.Protocol.Connection(f.Payer.Peer);
        Assert.True(f.Owner.Protocol.IsCurrent(relayed));
        while (f.Kit.Elapsed < cut + 6)
        {
            f.Kit.Step();
            var frame = new HoldFrame { Target = f.Body.Key, Id = notes[0].HoldId, Revision = notes[0].Revision,
                ProbeEpoch = service.ProbeEpoch, Probe = service.LastProbe, ConfirmFor = 2 };
            var bytes = HoldRenewals.Encode(f.Kit.Server.Peer, f.Kit.WorldUid, new List<(ulong, HoldFrame)> { (f.OwnerScope.ScopeId, frame) });
            receive.Invoke(service, new object[] { new ChannelMessage(relayed, false, bytes) });
            if (body.Writes != writes) { writes = body.Writes; lastWrite = f.Kit.Elapsed; }
        }
        Assert.True(lastWrite <= cut + 2 + .04, $"the owner drove {lastWrite - cut:F2} s after the server's last grant");
    }

    [Fact]
    public void LongestConfirmSecondsIsTheLongestEverRegistered()
    {
        var kit = new NetKit(1);
        var longer = kit.Server.Holds.Register(new Source("example", "long"), new Rules { ConfirmSeconds = 4 });
        Assert.Equal(4, kit.Server.Holds.LongestConfirmSeconds);
        kit.Server.Holds.Register(new Source("example", "short"), new Rules { ConfirmSeconds = 2 });
        Assert.Equal(4, kit.Server.Holds.LongestConfirmSeconds);
        longer.Dispose();
        for (int i = 0; i < 8; i++) kit.Step();
        Assert.Equal(4, kit.Server.Holds.LongestConfirmSeconds);
    }
}
