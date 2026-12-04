using System.Numerics;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    [Theory]
    [InlineData(5, 512, 60)]
    [InlineData(4, 513, 60)]
    [InlineData(4, 512, 60.01)]
    [InlineData(0, 1, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 1, double.NaN)]
    public void RejectsOutOfRangeLimitsAtRegistration(int payer, int live, double seconds)
    {
        var rules = new Rules { MaxPerPayer = payer, MaxLiveHolds = live, MaxSeconds = seconds };
        var kit = new NetKit(0);
        Assert.Throws<ArgumentException>(() => kit.Server.Holds.Register(Source, rules));
    }

    [Theory]
    [InlineData(1, 8, 30, 1, 1)]
    [InlineData(4, 1, 30, 2, 1)]
    [InlineData(4, 8, 1, 1, 0)]
    public void ServerEnforcesItsOwnPayerScopeAndDurationLimits(int perPayer, int live, double seconds, int clients, int expectedDebits)
    {
        var kit = new NetKit(clients);
        var rules = new Rules { MaxPerPayer = perPayer, MaxLiveHolds = live, MaxSeconds = seconds };
        kit.Server.Holds.Register(Source, rules);
        var scopes = kit.Clients.Select(c => c.Holds.Register(Source, new Rules())).ToArray();
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == clients && kit.Clients.All(c => c.Ready.Count == 1), 2));
        int paid = 0, aborted = 0;
        for (int n = 0; n < 3; n++)
        {
            var i = n % clients;
            var body = kit.Spawn("body", default, kit.Clients[i]);
            Assert.True(kit.RunUntilServerHas(body));
            scopes[i].Request(body.Key, Array.Empty<byte>(), 15, () => { paid++; return true; }, _ => { },
                o => { if (o.Kind == HoldOutcomeKind.Aborted) aborted++; });
        }
        Assert.True(kit.RunUntil(() => paid + aborted == 3, 2));
        Assert.Equal(expectedDebits, paid);
        Assert.Equal(3 - paid, aborted);
    }

    [Fact]
    public void RegistrationBudgetFollowsOneReportedPayerAcrossConnections()
    {
        var kit = new NetKit(2);
        kit.Clients[1].ReportedPlayerId = kit.Clients[0].ReportedPlayerId;
        kit.Server.Holds.Register(Source, new Rules());
        var scopes = kit.Clients.Select(c => c.Holds.Register(Source, new Rules())).ToArray();
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && kit.Clients.All(c => c.Ready.Count == 1), 2));
        Assert.True(kit.RunUntilServerHasCharacters());
        int paid = 0, refused = 0;
        for (int i = 0; i < 5; i++)
        {
            var ix = i % 2;
            var b = kit.Spawn("body", default, kit.Clients[ix]);
            Assert.True(kit.RunUntilServerHas(b));
            scopes[ix].Request(b.Key, Array.Empty<byte>(), 8, () => { paid++; return true; }, _ => { },
                h => { if (h.Kind == HoldOutcomeKind.Aborted) refused++; });
        }
        Assert.True(kit.RunUntil(() => paid + refused == 5, 2));
        Assert.Equal(4, paid);
    }

    [Fact]
    public void FrameCodecChecksVersionSizeOpcodeAndEachNumericLimit()
    {
        var good = new HoldFrame { Op = HoldOp.Live, Payload = new byte[1024], Data = new byte[1024], Reason = new string('ä', 128) };
        var bytes = good.Encode();
        Assert.Equal(good.Reason, HoldFrame.Decode(bytes).Reason);
        Assert.Null(HoldFrame.Decode(bytes.Append((byte)0).ToArray()));
        Assert.Null(HoldFrame.Decode(bytes[..^1]));
        bytes[0] = 2;
        Assert.Null(HoldFrame.Decode(bytes));
        bytes[0] = 1; bytes[1] = 255;
        Assert.Null(HoldFrame.Decode(bytes));
        good.Reason += "a";
        Assert.Equal("Refused", HoldFrame.Decode(good.Encode()).Reason);
        good.Payload = new byte[1025];
        Assert.Null(HoldFrame.Decode(good.Encode()));
        good.Payload = Array.Empty<byte>(); good.Data = new byte[1025];
        Assert.Null(HoldFrame.Decode(good.Encode()));
        foreach (var frame in new[] { new HoldFrame { Start = double.NaN }, new HoldFrame { Deadline = double.NaN },
            new HoldFrame { Seconds = double.PositiveInfinity }, new HoldFrame { ConfirmFor = double.NaN },
            new HoldFrame { Probe = double.NaN }, new HoldFrame { Op = HoldOp.Probe, Probe = double.NaN } })
            Assert.Null(HoldFrame.Decode(frame.Encode()));
        Assert.Null(HoldFrame.Decode(new HoldFrame { Op = HoldOp.Probe }.Encode().Append((byte)0).ToArray()));
    }

    [Fact]
    public void ServerRequestWindowAcceptsEachOfTheLast512NumbersOnce()
    {
        var w = new BodyHoldScope.RequestWindow();
        Assert.False(w.Take(0)); Assert.False(w.Take(-1));
        Assert.True(w.Take(520)); Assert.True(w.Take(9));
        Assert.False(w.Take(8)); Assert.False(w.Take(7)); Assert.False(w.Take(9)); Assert.False(w.Take(520));
        Assert.True(w.Take(521)); Assert.False(w.Take(9)); Assert.False(w.Take(521));
    }

    [Fact]
    public void RelayAndPayerPermissionsAreCheckedAtTheRoleBoundary()
    {
        var s = new Setup(stationary: true);
        var t = s.Start();
        var terms = s.O.Last;
        var fromPayer = s.Kit.Server.Protocol.Connection(s.Payer.Peer);
        var unrelated = new HoldFrame { Op = HoldOp.Release, Session = s.Kit.Server.Peer, WorldUid = s.Kit.WorldUid,
            Target = s.Body.Key, Id = t.Id, Revision = terms.Revision };
        // A receipt belongs only to the payer. A server-side decision with an unrelated key leaves the reservation in place.
        s.ServerScope.Receive(fromPayer, false, unrelated);
        Assert.Equal(1, CountEntries(s.ServerScope, "operations"));
        var instruction = unrelated.Copy(HoldOp.Revoke);
        s.OwnerScope.Receive(s.Owner.Protocol.Connection(s.Kit.Server.Peer), false, instruction);
        var writes = s.Body.Loaded(s.Owner).Motion.Writes;
        s.Kit.Step();
        Assert.Equal(writes + 1, s.Body.Loaded(s.Owner).Motion.Writes);
        Assert.Equal(1, s.OwnerScope.Read(s.Body.Key, new()));
        foreach (var op in new[] { HoldOp.Offer, HoldOp.Live, HoldOp.Revoke })
            Assert.All(s.Kit.Trace.Where(e => e.Kind == "send" && e.To == s.Owner.Peer).Select(Message).Where(m => m?.Op == op),
                m => Assert.Equal(Guid.Empty, m.Receipt));
        Assert.All(s.Kit.Trace.Where(e => e.Kind == "send" && e.To == s.Payer.Peer).Select(Message).Where(m => m?.Op == HoldOp.Confirm),
            m => { Assert.Empty(m.Payload); Assert.Empty(m.Data); });
    }

    [Fact]
    public void OldWorldSessionOrConnectionCannotDecideALiveTicket()
    {
        var s = new Setup();
        var ticket = s.Start();
        var server = s.Payer.Protocol.Connection(s.Kit.Server.Peer);
        var end = ticket.Frame.Copy(HoldOp.Ended);
        end.Session++;
        s.PayerScope.Receive(server, true, end);
        end.Session--; end.WorldUid++;
        s.PayerScope.Receive(server, true, end);
        end.WorldUid--;
        s.PayerScope.Receive(default, true, end);
        Assert.Equal(new[] { HoldOutcomeKind.Committed }, s.Outcomes);
        Assert.True(s.PayerScope.Release(ticket.Id));
    }

    [Fact]
    public void RevocationAcknowledgementMustMatchTheOutstandingGrant()
    {
        var s = new Setup(stationary: true);
        s.Start();
        var service = s.Kit.Server.Holds.Service;
        var f = new HoldFrame { Target = s.Body.Key, Id = s.O.Last.HoldId, Revision = s.O.Last.Revision };
        var owner = s.Kit.Server.Protocol.Connection(s.Owner.Peer);
        var other = s.Kit.Server.Protocol.Connection(s.Payer.Peer);
        var now = service.World.Now;
        service.Authority.Acknowledge(s.ServerScope, f, owner);
        Assert.True(service.Authority.Wait(f.Target, now) > 0);
        service.Authority.Withdraw(s.ServerScope, f);
        service.Authority.Acknowledge(s.ServerScope, f, other);
        Assert.True(service.Authority.Wait(f.Target, now) > 0);
        var old = f.Copy(HoldOp.Revoked); old.Revision--;
        service.Authority.Acknowledge(s.ServerScope, old, owner);
        Assert.True(service.Authority.Wait(f.Target, now) > 0);
        service.Authority.Acknowledge(s.ServerScope, f, owner);
        Assert.Equal(0, service.Authority.Wait(f.Target, now));
    }

    [Fact]
    public void ALongRunningHoldStillFencesASilentFormerOwner()
    {
        var s = new Setup(stationary: true);
        s.Start(); s.Kit.RunUntil(() => false, 3.1f);
        int writes = s.O.Steps;
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        TransferLeavingFormerViewStale(s);
        s.Kit.RunUntil(() => false, .7f);
        Assert.True(s.O.Steps > writes);
        Assert.Equal(0, s.P.Steps);
        Assert.True(s.Kit.RunUntil(() => s.P.Steps > 0, 1.5f));
    }

    [Fact]
    public void AReplicatedNoteExpiresInTheObserversClockAndRequiresALoadedInstance()
    {
        var s = new Setup(stationary: true);
        s.Start();
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        Assert.Equal(0, s.PayerScope.Read(s.Body.Key, new()));
        s.Kit.Load(s.Payer, s.Body);
        Assert.Equal(1, s.PayerScope.Read(s.Body.Key, new()));
        Assert.False(s.PayerScope.Refresh(s.Body.Key));
        var note = s.Body.DataSeenBy(s.Payer, HoldNote.Name);
        var mismatch = (byte[])note.Clone();
        mismatch[64] ^= 1;
        Assert.False(s.ServerScope.MatchesNote(s.Body.Key, mismatch));
        var bad = new HoldFrame { Id = s.O.Last.HoldId, Start = 1, Deadline = 61.01, Session = 1, WorldUid = 1 };
        Assert.False(HoldNote.Live(HoldNote.Encode(bad, 1), 1, 1, 2));
        s.Payer.ClockOffset = 60;
        Assert.Equal(0, s.PayerScope.Read(s.Body.Key, new()));
        Assert.NotNull(s.Body.DataSeenBy(s.Payer, HoldNote.Name));
    }

    [Fact]
    public void AnOmittedHoldNoteClearsWhileAnOmittedVanillaByteFieldCanRemain()
    {
        var s = new Setup();
        s.Start();
        s.Kit.SetData(s.Body, s.Owner, "other", new byte[] { 23 });
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, "other") != null, 1));
        Assert.NotNull(s.Body.DataSeenBy(s.Payer, HoldNote.Name));
        s.Kit.RemoveData(s.Body, s.Owner, "other");
        Assert.True(s.ServerScope.Release(s.O.Last.HoldId));
        // Native movement after release produces a full object update from the owner.
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Owner, HoldNote.Name) == null, 1));
        s.Kit.SetPosition(s.Body, s.Owner, new Vector3(5, 0, 0));
        Assert.True(s.Kit.RunUntil(() => s.Body.PositionSeenBy(s.Payer)?.X == 5, 1));
        Assert.Null(s.Body.DataSeenBy(s.Payer, HoldNote.Name));
        Assert.Equal(new byte[] { 23 }, s.Body.DataSeenBy(s.Payer, "other"));
    }

    [Fact]
    public void AnExpiredFullSnapshotCannotRestoreEvenBeforeTheFirstPhysicsTick()
    {
        var s = new Setup(stationary: true); s.Start();
        var live = Message(s.Kit.Trace.First(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Live));
        s.Kit.Unload(s.Owner, s.Body); s.Kit.Load(s.Owner, s.Body);
        s.Owner.ClockOffset = 30;
        s.OwnerScope.Receive(s.Owner.Protocol.Connection(s.Kit.Server.Peer), true, live);
        Assert.Equal(0, s.O.Restorations);
        Assert.Equal(0, s.Body.Loaded(s.Owner).Motion.Writes);
    }

    [Fact]
    public void PendingReceiptRequiresItsOriginalKeyForSettlement()
    {
        var s = new Setup();
        var t = s.Request(.75);
        Assert.True(s.Kit.RunUntil(() => s.Debits > 0, 1));
        s.Kit.Link(s.Kit.Server, s.Payer).Hold();
        Assert.True(s.Kit.RunUntil(() => CountEntries(s.ServerScope, "receipts") == 1, 2));
        var connection = s.Kit.Server.Protocol.Connection(s.Payer.Peer);
        var settled = t.Frame.Copy(HoldOp.Settled);
        settled.Receipt = default;
        s.ServerScope.Receive(connection, false, settled);
        Assert.Equal(1, CountEntries(s.ServerScope, "receipts"));
        s.ServerScope.Receive(connection, false, t.Frame.Copy(HoldOp.Settled));
        Assert.Equal(0, CountEntries(s.ServerScope, "receipts"));
    }

    [Fact]
    public void TheReservationAnswerMustBelongToTheSelectedOwner()
    {
        var s = new Setup();
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.S.Admissions == 1, .4f));
        var offer = Message(s.Kit.Trace.First(e => e.Kind == "send" && Message(e)?.Op == HoldOp.Offer));
        s.ServerScope.Receive(s.Kit.Server.Protocol.Connection(s.Payer.Peer), false, offer.Copy(HoldOp.Ready));
        s.Kit.RunUntil(() => false, .2f);
        Assert.Equal(0, s.O.Reservations);
        Assert.Equal(0, s.Debits);
        Assert.True(t.Pending);
        s.Kit.Link(s.Kit.Server, s.Owner).Release();
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 2));
        Assert.Equal(1, s.O.Reservations);
        Assert.Equal(1, s.Debits);
    }

    [Fact]
    public void LiveRenewalRepairsDisplacedNoteOnTheStillAuthorisedOwner()
    {
        var s = new Setup(stationary: true); var t = s.Start();
        var old = s.Body.DataSeenBy(s.Owner, HoldNote.Name);
        s.Kit.RemoveData(s.Body, s.Owner, HoldNote.Name);
        Assert.Null(s.Body.DataSeenBy(s.Owner, HoldNote.Name));
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Owner, HoldNote.Name) != null, .6f));
        Assert.Equal(old, s.Body.DataSeenBy(s.Owner, HoldNote.Name));
        Assert.Equal(t.Id, s.O.Last.HoldId);
        Assert.Equal(0, s.O.Restorations);
        Assert.Equal(1, s.Debits);
    }
}
