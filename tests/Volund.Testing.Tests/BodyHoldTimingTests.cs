using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PhysicsStepChecksLeaseAndWorldDeadlineBeforeTheNextProtocolUpdate(bool worldDeadline)
    {
        var s = new Setup(stationary: true); s.Start();
        var motion = s.Body.Loaded(s.Owner).Motion;
        int before = motion.Writes;
        if (worldDeadline) s.Owner.ClockOffset = 20;
        else s.Kit.Elapsed += 3;
        motion.Tick(.02f);
        Assert.Equal(before, motion.Writes);
    }

    [Fact]
    public void OwnerDataAndPrivateReceiptGoOnlyToTheirIntendedRoles()
    {
        var s = new Setup(); s.O.DataSize = 91; var t = s.Start();
        var outgoing = s.Kit.Trace.Where(e => e.Kind == "send" && e.From == s.Kit.Server.Peer);
        var offer = Message(outgoing.First(e => e.To == s.Owner.Peer && Message(e)?.Op == HoldOp.Offer));
        Assert.Equal(Guid.Empty, offer.Receipt);
        Assert.Equal(new byte[] { 77 }, offer.Payload);
        var confirm = Message(outgoing.First(e => e.To == s.Payer.Peer && Message(e)?.Op == HoldOp.Confirm));
        Assert.Equal(t.Frame.Receipt, confirm.Receipt);
        Assert.Empty(confirm.Payload);
        Assert.Empty(confirm.Data);
        var live = Message(outgoing.First(e => e.To == s.Owner.Peer && Message(e)?.Op == HoldOp.Live));
        Assert.Equal(Guid.Empty, live.Receipt);
        Assert.Equal(91, live.Data.Length);
    }

    [Fact]
    public void ServerReportsCommittedAtStartAndAgainWhenThePayerAsks()
    {
        var s = new Setup(); var t = s.Start();
        var first = s.Kit.Trace.First(e => e.Kind == "receive" && Message(e)?.Op == HoldOp.Started);
        var answer = s.Kit.Trace.First(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Committed);
        Assert.Equal(first.Time, answer.Time);
        Assert.Equal(t.Frame.Deadline, Message(answer).Deadline);
        s.Kit.RunUntil(() => false, 1.5f);
        Assert.True(s.Kit.Trace.Count(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Committed) >= 2);
        s.ServerScope.Release(t.Id);
        Assert.Equal(0, CountEntries(s.ServerScope, "receipts"));
    }

    [Fact]
    public void ServerRetriesAnUnsettledReceiptEverySecondWhileItsConnectionIsCurrent()
    {
        var s = new Setup();
        var t = s.Request(.7);
        Assert.True(s.Kit.RunUntil(() => s.Debits > 0, 1));
        s.Kit.Link(s.Kit.Server, s.Payer).Hold();
        s.Kit.Link(s.Payer, s.Kit.Server).Hold();
        // Paid was already queued. Release its direction just long enough for the server to accept it.
        s.Kit.Link(s.Payer, s.Kit.Server).Release();
        Assert.True(s.Kit.RunUntil(() => s.O.Steps > 0, 1));
        s.Kit.Link(s.Payer, s.Kit.Server).Hold();
        s.Kit.RunUntil(() => false, 3.2f);
        var times = s.Kit.Trace.Where(e => e.Kind == "send" && e.To == s.Payer.Peer && Message(e)?.Op == HoldOp.Ended)
            .Select(e => e.Time).Distinct().ToArray();
        Assert.True(times.Length >= 3);
        foreach (var gap in times.Zip(times.Skip(1), (a,b) => b-a)) Assert.InRange(gap, 1, 1.03);
        Assert.True(t.Pending);
    }

    [Fact]
    public void LostRevocationRetriesWithinOneQuarterSecond()
    {
        var s = new Setup(stationary: true); var t = s.Start();
        s.Kit.Link(s.Kit.Server, s.Owner).Disconnected = true;
        s.ServerScope.Release(t.Id);
        s.Kit.Step();
        s.Kit.Link(s.Kit.Server, s.Owner).Disconnected = false;
        Assert.True(s.Kit.RunUntil(() => s.Kit.Trace.Any(e => e.Kind == "receive" && e.From == s.Owner.Peer &&
            Message(e)?.Op == HoldOp.Revoked), .28f));
    }

    [Fact]
    public void ManyRegisteredScopesShareOneOwnerClockProbe()
    {
        var s = new Setup(stationary: true);
        for (int i = 0; i < 70; i++) s.Owner.Holds.Register(new Source("example", "scope" + i), new Rules());
        s.Start();
        var cut = s.Kit.Trace.Count;
        s.Kit.RunUntil(() => false, 1);
        int probes = s.Kit.Trace.Skip(cut).Count(e => e.Kind == "send" && e.From == s.Owner.Peer && Message(e)?.Op == HoldOp.Probe);
        Assert.InRange(probes, 3, 5);
        Assert.Equal(0, s.Kit.Server.RateDrops);
    }

    [Fact]
    public void EmptyAnswerSettlesPendingAndCommittedTicketsDifferently()
    {
        var s = new Setup(); var t = s.Request();
        s.PayerScope.Receive(s.Payer.Protocol.Connection(s.Kit.Server.Peer), true, t.Frame.Copy(HoldOp.Missing));
        Assert.False(t.Pending);
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
        Assert.False(s.PayerScope.Release(t.Id));
    }

    [Fact]
    public void ServerAdmissionCreatesNoLiveNoteDuringPreparation()
    {
        var s = new Setup(stationary: true);
        s.Kit.JumpWorldTime(-1);
        s.Kit.Link(s.Kit.Server, s.Payer).Hold();
        var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.O.Reservations > 0, .5f));
        var offer = Message(s.Kit.Trace.First(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Offer));
        var bytes = HoldNote.Encode(offer, s.ServerScope.ScopeId);
        Assert.True(HoldNote.Live(bytes, s.Kit.WorldUid, s.Kit.Server.Peer, s.Kit.WorldTime));
        Assert.False(s.ServerScope.MatchesNote(s.Body.Key, bytes));
        Assert.True(t.Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingDuringSuccessfulDebitRefundsOnceAfterTheCallbackReturns(bool stopService)
    {
        var s = new Setup();
        var t = s.PayerScope.Request(s.Body.Key, Array.Empty<byte>(), 2, () =>
        {
            s.Debits++;
            if (stopService) s.Payer.Holds.Service.Close();
            else s.PayerScope.Dispose();
            return true;
        }, _ => s.Refunds++, o => s.Outcomes.Add(o.Kind));
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 1));
        Assert.Equal(1, s.Debits); Assert.Equal(1, s.Refunds);
        Assert.Equal(new[] { HoldOutcomeKind.Aborted }, s.Outcomes);
        Assert.Equal(0, s.O.Steps);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("revision")]
    [InlineData("owner")]
    [InlineData("scope")]
    [InlineData("withdrawal")]
    public void AnExistingGrantCanOnlyConfirmTheSameLiveTerms(string changed)
    {
        var s = new Setup(stationary: true); s.Start();
        var service = s.Kit.Server.Holds.Service;
        var owner = s.Kit.Server.Protocol.Connection(s.Owner.Peer);
        var f = new HoldFrame { Target = s.Body.Key, Id = s.O.Last.HoldId, Revision = s.O.Last.Revision };
        var scope = s.ServerScope;
        Assert.True(service.Authority.Allows(scope, f, owner, service.World.Now));
        switch (changed)
        {
            case "id": f.Id = Guid.NewGuid(); break;
            case "revision": f.Revision++; break;
            case "owner": owner = s.Kit.Server.Protocol.Connection(s.Payer.Peer); break;
            case "scope": scope = s.Kit.Server.Holds.Register(new Source("example", "other"), new Rules()); break;
            case "withdrawal": service.Authority.Withdraw(scope, f); break;
        }
        Assert.False(service.Authority.Allows(scope, f, owner, service.World.Now));
        Assert.True(service.Authority.Wait(f.Target, service.World.Now) > 0);
    }

    [Fact]
    public void UnansweredOfferExpiresAfterOnePreparePeriodAndNoPayment()
    {
        var s = new Setup();
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        var t = s.Request();
        s.Kit.RunUntil(() => false, .9f);
        Assert.True(t.Pending);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, .25f));
        Assert.Equal(0, s.Debits);
        Assert.Equal(new[] { HoldOutcomeKind.Aborted }, s.Outcomes);
    }

    [Fact]
    public void AFirstRestoreRefusalEndsTheHoldOnItsFirstRoundTrip()
    {
        var s = new Setup(stationary: true); s.Start();
        s.O.Allow = false;
        s.Kit.Unload(s.Owner, s.Body); s.Kit.Load(s.Owner, s.Body);
        Assert.True(s.OwnerScope.Refresh(s.Body.Key));
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), .25f));
        Assert.Equal(1, s.O.Restorations);
    }

    [Fact]
    public void ClearErasesOnlyItsRevisionAndAStaleClearLeavesTheNextDriverAlone()
    {
        var s = new Setup(stationary: true); var first = s.Start();
        var old = Message(s.Kit.Trace.First(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Live)).Copy(HoldOp.Empty);
        var server = s.Owner.Protocol.Connection(s.Kit.Server.Peer);
        s.OwnerScope.Receive(server, true, old);
        Assert.Null(s.Body.DataSeenBy(s.Owner, HoldNote.Name));
        Assert.True(s.ServerScope.Release(first.Id));
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 1));
        var next = s.Request();
        Assert.True(s.Kit.RunUntil(() => !next.Pending, 1));
        int before = s.O.Steps;
        s.OwnerScope.Receive(server, true, old);
        s.Kit.Step();
        Assert.Equal(before + 1, s.O.Steps);
        Assert.Equal(next.Id, s.O.Last.HoldId);
    }

    [Fact]
    public void AnotherOperationsRevocationCannotDisposeALiveClaim()
    {
        var s = new Setup(stationary: true); s.Start();
        var existing = s.O.Last;
        var other = new HoldFrame { Op = HoldOp.Revoke, Target = s.Body.Key, Id = Guid.NewGuid(),
            Revision = existing.Revision, WorldUid = s.Kit.WorldUid, Session = s.Kit.Server.Peer };
        int before = s.O.Steps;
        s.OwnerScope.Receive(s.Owner.Protocol.Connection(s.Kit.Server.Peer), true, other);
        s.Kit.Step();
        Assert.Equal(before + 1, s.O.Steps);
        Assert.Equal(existing.HoldId, s.O.Last.HoldId);
    }

    [Fact]
    public void RepeatedFullSnapshotRenewsExistingDriverWhileStartReceiptIsOutstanding()
    {
        var s = new Setup(stationary: true); s.Start();
        var server = s.Owner.Protocol.Connection(s.Kit.Server.Peer);
        var live = Message(s.Kit.Trace.First(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Live));
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        for (int i = 0; i < 4; i++)
        {
            s.Kit.RunUntil(() => false, .65f);
            var sample = Message(s.Kit.Trace.Last(e => e.Kind == "receive" && e.From == s.Owner.Peer && Message(e)?.Op == HoldOp.Probe));
            live.Probe = sample.Probe;
            live.ProbeEpoch = sample.ProbeEpoch;
            s.OwnerScope.Receive(server, true, live);
        }
        int before = s.O.Steps;
        s.Kit.Step();
        Assert.Equal(before + 1, s.O.Steps);
        Assert.Equal(0, s.O.Restorations);
    }

    [Fact]
    public void AClosingScopeIgnoresLiveTermsAlreadyInTransit()
    {
        var s = new Setup(stationary: true); s.Start();
        var live = Message(s.Kit.Trace.First(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Live));
        var pending = s.OwnerScope.Request(s.Kit.Spawn("body", default, s.Owner).Key, Array.Empty<byte>(), 2,
            () => true, _ => { }, _ => { });
        Assert.True(pending.Pending);
        s.OwnerScope.Dispose();
        var before = s.O.Steps;
        s.OwnerScope.Receive(s.Owner.Protocol.Connection(s.Kit.Server.Peer), true, live);
        s.Body.Loaded(s.Owner).Motion.Tick(.02f);
        Assert.Equal(before, s.O.Steps);
        Assert.Null(s.Body.DataSeenBy(s.Owner, HoldNote.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AConfirmationAlreadyInFlightCannotOutlastTheServersGrant(bool requestFull)
    {
        var s = new Setup(stationary: true); s.Start();
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        var down = s.Kit.Link(s.Kit.Server, s.Owner);
        down.Delay = 1.05;
        int before = s.Kit.Trace.Count;
        if (requestFull) Assert.True(s.OwnerScope.Refresh(s.Body.Key));
        bool ConfirmationSent() => s.Kit.Trace.Skip(before).Any(e => e.Kind == "send" && e.To == s.Owner.Peer &&
            (requestFull ? Message(e)?.Op == HoldOp.Live : IsRenewal(e)));
        Assert.True(s.Kit.RunUntil(ConfirmationSent, .6f));
        // The confirmation keeps its arrival time. Later traffic, including revocation, takes longer.
        down.Delay = 6;
        TransferLeavingFormerViewStale(s);
        s.Kit.RunUntil(() => false, 1.3f);
        Assert.Equal(0, s.P.Steps);
        Assert.True(s.Kit.RunUntil(() => s.P.Steps > 0, .9f));
        int stopped = s.O.Steps;
        s.Kit.RunUntil(() => false, .3f);
        Assert.Equal(stopped, s.O.Steps);
        Assert.Equal(1, s.Debits);
    }

    private static bool IsRenewal(KitTrace e)
    {
        var bytes = Convert.FromBase64String(e.Data);
        return bytes.Length >= 32 && bytes[0] == 2 && bytes[9] == 21 &&
            System.Text.Encoding.UTF8.GetString(bytes, 11, 21) == "6/volundholds.renew.1" && bytes[33] <= 4;
    }
}
