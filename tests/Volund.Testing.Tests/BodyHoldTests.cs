using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Testing;
using Volund.Net;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    private static readonly Source Source = new("example", "hold");
    private sealed class Rules : BodyHoldRules
    {
        public int Admissions, Reservations, Restorations, Steps;
        public bool Allow = true;
        public string AdmitRefusal;
        public Vector3 Velocity = Vector3.UnitX;
        public int DataSize = 1;
        public object Restored;
        public HoldSnapshot Last;
        public Action<object> Prepared, Restoring;
        public override string ServerAdmit(HoldRequest r) { Admissions++; return Allow ? AdmitRefusal : "Ineligible"; }
        public override HoldPrepare OwnerPrepare(HoldRequest r, object body)
        {
            Reservations++;
            Prepared?.Invoke(body);
            var bytes = new byte[DataSize]; bytes[0] = 93;
            return Allow ? HoldPrepare.Ready(bytes) : HoldPrepare.Refuse("Unavailable");
        }
        public override bool OwnerRestore(HoldSnapshot hold, object body)
        {
            Restorations++; Restored = body; Last = hold;
            Restoring?.Invoke(body);
            return Allow;
        }
        public override Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds)
        {
            Last = Assert.Single(holds);
            Steps++;
            return Velocity;
        }
    }

    private sealed class Setup
    {
        public readonly NetKit Kit = new(2);
        public KitMachine Owner => Kit.Clients[0];
        public KitMachine Payer => Kit.Clients[1];
        public readonly Rules S = new(), O = new(), P = new();
        public readonly BodyHoldScope ServerScope, OwnerScope, PayerScope;
        public readonly KitObject Body;
        public readonly List<HoldOutcomeKind> Outcomes = new();
        public int Debits, Refunds;
        public Setup(double ownerConfirm = 2, bool stationary = false, bool pause = false, bool stopSpin = false,
            double prepare = 1, double serverConfirm = 2, BodyKit.Kind bodyKind = BodyKit.Kind.Both,
            string admitRefusal = null)
        {
            O.ConfirmSeconds = ownerConfirm;
            S.ConfirmSeconds = serverConfirm;
            S.AdmitRefusal = admitRefusal;
            foreach (var r in new[] { S, O, P }) r.PrepareSeconds = prepare;
            foreach (var r in new[] { S, O, P }) { r.PauseLocomotion = pause; r.SuppressSpinWhileDriven = stopSpin; }
            if (stationary) O.Velocity = P.Velocity = Vector3.Zero;
            ServerScope = Kit.Server.Holds.Register(Source, S);
            OwnerScope = Owner.Holds.Register(Source, O);
            PayerScope = Payer.Holds.Register(Source, P);
            Body = Kit.Spawn("body", default, Owner, bodyKind);
            Assert.True(Kit.RunUntilServerHas(Body));
            Assert.True(Kit.RunUntil(() => Kit.Server.Ready.Count == 2 && Owner.Ready.Count > 0 && Payer.Ready.Count > 0, 2));
        }
        public readonly List<HoldOutcome> Results = new();
        public Action Paying;
        public HoldTicket Request(double duration = 10, byte[] bytes = null) =>
            PayerScope.Request(Body.Key, bytes ?? new byte[] { 77 }, duration,
                () => { Paying?.Invoke(); Debits++; return true; }, _ => Refunds++, h => { Outcomes.Add(h.Kind); Results.Add(h); });
        public HoldTicket Start()
        {
            var ticket = Request();
            Assert.True(Kit.RunUntil(() => !ticket.Pending, 3));
            Assert.Equal(new[] { HoldOutcomeKind.Committed }, Outcomes);
            Assert.Equal(1, Debits);
            return ticket;
        }
    }

    // As in the game, a body a client spawns reaches the server only through a later object send, after the request
    // already on the socket: a hold requested in the frame the body was spawned is refused before any payment.
    [Fact]
    public void AHoldRequestedInTheFrameItsBodyWasSpawnedIsRefusedBeforePayment()
    {
        var kit = new NetKit(2);
        var owner = kit.Clients[0];
        kit.Server.Holds.Register(Source, new Rules());
        var scope = owner.Holds.Register(Source, new Rules());
        kit.Clients[1].Holds.Register(Source, new Rules());
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && owner.Ready.Count > 0, 2));
        var body = kit.Spawn("summoned", default, owner);
        var outcomes = new List<HoldOutcome>();
        int debits = 0, refunds = 0;
        scope.Request(body.Key, new byte[] { 1 }, 5, () => { debits++; return true; }, _ => refunds++, outcomes.Add);
        Assert.True(kit.RunUntil(() => outcomes.Count != 0, 5));
        var outcome = Assert.Single(outcomes);
        Assert.Equal((HoldOutcomeKind.Aborted, "No connected body owner"), (outcome.Kind, outcome.Reason));
        Assert.Equal((0, 0), (debits, refunds));
        // Once the server has the body, the same request starts.
        Assert.True(kit.RunUntilServerHas(body));
        scope.Request(body.Key, new byte[] { 1 }, 5, () => { debits++; return true; }, _ => refunds++, outcomes.Add);
        Assert.True(kit.RunUntil(() => outcomes.Count == 2, 5));
        Assert.Equal(HoldOutcomeKind.Committed, outcomes[1].Kind);
        Assert.Equal((1, 0), (debits, refunds));
    }

    [Fact]
    public void AcknowledgedHoldRestoresOnRebuiltInstanceAtOriginalDeadlineAndPrice()
    {
        var s = new Setup();
        s.Kit.Link(s.Owner, s.Kit.Server).Duplicate = 1;
        s.Kit.Link(s.Kit.Server, s.Owner).Duplicate = 1;
        s.Kit.Link(s.Kit.Server, s.Payer).Duplicate = 1;
        var t = s.Start();
        var original = s.O.Last;
        var old = s.Body.Loaded(s.Owner);
        s.Kit.Unload(s.Owner, s.Body);
        s.Kit.Load(s.Owner, s.Body);
        var rebuilt = s.Body.Loaded(s.Owner);
        Assert.NotSame(old, rebuilt);
        Assert.True(s.Kit.RunUntil(() => rebuilt.Motion.Writes > 0, .52f));
        Assert.Same(rebuilt, s.O.Restored);
        Assert.Equal(original.HoldId, s.O.Last.HoldId);
        Assert.Equal(original.Start, s.O.Last.Start);
        Assert.Equal(original.Deadline, s.O.Last.Deadline);
        Assert.Equal(new byte[] { 77 }, s.O.Last.Payload);
        Assert.Equal(new byte[] { 93 }, s.O.Last.OwnerData);
        s.Kit.RunUntil(() => false, 1.2f);
        Assert.Equal(1, s.O.Restorations);
        Assert.True(s.PayerScope.Release(t.Id));
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 1));
        int writes = rebuilt.Motion.Writes;
        s.Kit.RunUntil(() => false, 1.2f);
        Assert.Equal(writes, rebuilt.Motion.Writes);
        Assert.Equal(1, s.Debits); Assert.Equal(0, s.Refunds);
    }

    [Fact]
    public void OwnerChangeDispatchesBeforeNextIntervalAndObserverReads()
    {
        var s = new Setup();
        var t = s.Start();
        s.Kit.Load(s.Payer, s.Body);
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        var read = new List<HoldObservation>();
        Assert.Equal(1, s.PayerScope.Read(s.Body.Key, read));
        Assert.Equal(t.Id, Assert.Single(read).HoldId);
        var old = s.Body.Loaded(s.Owner);
        s.Kit.Handoff(s.Body, s.Payer, s.Owner);
        Assert.True(s.Kit.RunUntil(() => s.Body.Loaded(s.Payer).Motion.Writes > 0, .85f));
        int writes = old.Motion.Writes;
        s.Kit.RunUntil(() => false, .1f);
        Assert.Equal(writes, old.Motion.Writes);
        Assert.Equal(1, s.P.Restorations);
        Assert.True(s.P.Last.Revision > s.O.Last.Revision);
        Assert.Equal(s.O.Last.Deadline, s.P.Last.Deadline);
        Assert.Equal(1, s.Debits);
    }

    [Fact]
    public void RestorationRefusedEndsAndClearsTheRecord()
    {
        var s = new Setup();
        s.Start();
        s.O.Allow = false;
        s.Kit.Unload(s.Owner, s.Body); s.Kit.Load(s.Owner, s.Body);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 1));
        Assert.Equal(1, s.O.Restorations);
        Assert.Equal(0, s.Body.Loaded(s.Owner).Motion.Writes);
        Assert.Equal(0, s.OwnerScope.Read(s.Body.Key, new()));
        Assert.Equal(0, s.Refunds);
    }

    [Fact]
    public void JumpPastDeadlineStopsAtNextStepAndRewindCannotReviveIt()
    {
        var s = new Setup(); s.Start();
        int before = s.Body.Loaded(s.Owner).Motion.Writes;
        s.Owner.ClockOffset = 20;
        s.Kit.JumpWorldTime(20); s.Kit.Step(); s.Kit.JumpWorldTime(-20); s.Owner.ClockOffset = 0;
        s.Kit.RunUntil(() => false, 1);
        Assert.Equal(before, s.Body.Loaded(s.Owner).Motion.Writes);
        Assert.Equal(0, s.OwnerScope.Read(s.Body.Key, new()));
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, s.Outcomes);
    }

    [Fact]
    public void LostRevocationStopsOwnerAndDelayedSnapshotsCannotRenewLease()
    {
        var s = new Setup(); var t = s.Start();
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        s.Kit.RunUntil(() => false, .6f);
        s.PayerScope.Release(t.Id);
        s.Kit.RunUntil(() => false, 2.1f);
        int before = s.Body.Loaded(s.Owner).Motion.Writes;
        s.Kit.Link(s.Kit.Server, s.Owner).Release();
        s.Kit.RunUntil(() => false, .7f);
        Assert.Equal(before, s.Body.Loaded(s.Owner).Motion.Writes);
        Assert.Equal(0, s.Refunds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PaymentAfterReservationRefundsOnceWithoutAcceptedStart(bool loseStarted)
    {
        var s = new Setup();
        var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.Debits > 0, 1));
        Assert.Equal(1, s.O.Reservations);
        Assert.Equal(1, s.S.Admissions);
        if (loseStarted) s.Kit.Link(s.Owner, s.Kit.Server).Disconnected = true;
        else s.Kit.Unload(s.Owner, s.Body);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 3));
        Assert.Equal(new[] { HoldOutcomeKind.Aborted }, s.Outcomes);
        Assert.Equal(loseStarted, s.O.Steps > 0);
        Assert.Equal(1, s.Debits); Assert.Equal(1, s.Refunds);
    }

    [Fact]
    public void RestartAbortsSurvivingRequesterWithLostReceiptAndRenumbersBody()
    {
        var s = new Setup(); var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.Debits > 0, 1));
        s.Kit.Link(s.Kit.Server, s.Payer).Hold();
        Assert.True(s.Kit.RunUntil(() => s.O.Steps > 0, 1));
        s.Kit.RunUntil(() => false, .2f);
        var old = s.Body.Key;
        s.Kit.RestartServer();
        s.Kit.Link(s.Kit.Server, s.Payer).Release();
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 2));
        Assert.NotEqual(old, s.Body.Key);
        Assert.Equal(new[] { HoldOutcomeKind.Aborted }, s.Outcomes);
        Assert.Equal(1, s.Refunds);
    }

    [Fact]
    public void HostCrashLosesPayerMemoryAndStaleRecordCannotBlockNewOperation()
    {
        var k = new NetKit(0);
        var r = new Rules();
        var scope = k.Server.Holds.Register(Source, r);
        var reports = new List<HoldEnding>();
        scope.OperationEnded += reports.Add;
        var body = k.Spawn("body", default, k.Server);
        int debits = 0, callbacks = 0;
        var ticket = scope.Request(body.Key, new byte[] { 1 }, 12, () => { debits++; return true; }, _ => callbacks++, _ => callbacks++);
        Assert.True(k.RunUntil(() => body.Loaded(k.Server).Motion.Writes > 0, 1));
        Assert.Equal(0, callbacks);
        k.RestartServer();
        Assert.Empty(reports);
        var fresh = k.Server.Holds.Register(Source, new Rules());
        k.Handoff(body, k.Server); k.Load(k.Server, body);
        k.RunUntil(() => false, .4f);
        AssertEnding(reports, ticket, "Body hold session ended", true, true);
        Assert.Equal(0, callbacks); Assert.Equal(1, debits);
        Assert.Equal(0, fresh.Read(body.Key, new()));
        Assert.Equal(0, body.Loaded(k.Server).Motion.Writes);
        var next = fresh.Request(body.Key, Array.Empty<byte>(), 1, () => true, _ => {}, _ => {});
        Assert.True(k.RunUntil(() => !next.Pending, 2));
        Assert.True(body.Loaded(k.Server).Motion.Writes > 0);
    }

    [Theory]
    [InlineData(1024, 60, true)]
    [InlineData(1025, 60, false)]
    [InlineData(1, 60.01, false)]
    [InlineData(1, 0, false)]
    public void TermsHaveHardBounds(int size, double seconds, bool accepted)
    {
        var s = new Setup(); s.O.DataSize = 1024;
        var t = s.Request(seconds, new byte[size]);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 2));
        Assert.Equal(accepted ? HoldOutcomeKind.Committed : HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
        Assert.Equal(accepted ? 1 : 0, s.Debits);
    }

    [Fact]
    public void OversizeOwnerDataAndAdmissionRefusalsLeavePayerUntouched()
    {
        var s = new Setup(); s.S.Allow = false;
        var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 2));
        Assert.Equal(0, s.O.Reservations);
        s.S.Allow = true; s.O.DataSize = 1025;
        t = s.Request();
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 2));
        Assert.Equal(1, s.O.Reservations);
        Assert.Equal(0, s.Debits); Assert.Equal(0, s.Refunds);
    }

    [Theory]
    [InlineData(25, .53f)]
    [InlineData(24, .53f)]
    public void EveryRebuiltTargetReceivesAFirstCommandUnderTheOwnerBudget(int count, float bound)
    {
        var k = new NetKit(8);
        k.Server.Holds.Register(Source, new Rules());
        var scopes = k.Clients.Select(c => c.Holds.Register(Source, new Rules())).ToArray();
        var owner = k.Clients[0];
        Assert.True(k.RunUntil(() => k.Server.Ready.Count == 8 && k.Clients.All(c => c.Ready.Count > 0), 2));
        var records = new List<KitObject>();
        int debits = 0, commits = 0;
        for (int i = 0; i < count; i++)
        {
            var body = k.Spawn("body", default, owner);
            Assert.True(k.RunUntilServerHas(body));
            records.Add(body);
            scopes[1 + i / 4].Request(body.Key, Array.Empty<byte>(), 12, () => { debits++; return true; }, _ => {},
                outcome => { if (outcome.Kind == HoldOutcomeKind.Committed) commits++; });
        }
        Assert.True(k.RunUntil(() => commits == count, 3));
        foreach (var body in records) { k.Unload(owner, body); k.Load(owner, body); }
        Assert.True(k.RunUntil(() => records.All(b => b.Loaded(owner).Motion.Writes > 0), bound));
        Assert.Equal(count, debits);
        Assert.Equal(count, commits);
    }

    [Fact]
    public void ServerRejectsThe513thReservationFromASeparateConnectedPayer()
    {
        var k = new NetKit(129);
        var server = new Rules { PrepareSeconds = 8 };
        var alternate = new Source("example", "second");
        k.Server.Holds.Register(Source, server);
        k.Server.Holds.Register(alternate, server);
        foreach (var c in k.Clients) c.ReferencePosition = new Vector3(500 * (c.Peer % 16), 0, 500 * (c.Peer / 16));
        var scopes = k.Clients.Select(c => c.Holds.Register(c == k.Clients[128] ? alternate : Source, new Rules { PrepareSeconds = 8 })).ToArray();
        Assert.True(k.RunUntil(() => k.Server.Ready.Count == 129 && k.Clients.All(c => c.Ready.Count > 0), 2));
        int commits = 0, debits = 0, aborts = 0;
        var bodies = Enumerable.Range(0, 513).Select(i => k.Spawn("body", k.Clients[i / 4].ReferencePosition, k.Clients[i / 4])).ToArray();
        Assert.All(bodies, b => Assert.True(k.RunUntilServerHas(b)));
        for (int i = 0; i < 513; i++)
        {
            var index = i / 4;
            var body = bodies[i];
            scopes[index].Request(body.Key, Array.Empty<byte>(), 60, () => { debits++; return true; }, _ => {},
                outcome =>
                {
                    if (outcome.Kind == HoldOutcomeKind.Committed) commits++;
                    if (outcome.Kind == HoldOutcomeKind.Aborted) aborts++;
                });
        }
        Assert.True(k.RunUntil(() => commits + aborts == 513, 5));
        Assert.Equal(512, server.Admissions);
        Assert.Equal(512, commits);
        Assert.Equal(512, debits);
        Assert.Equal(1, aborts);
    }

    [Fact]
    public void CrossScopeReservationsCountAgainstOnePayerAndOneTarget()
    {
        var s = new Setup();
        var second = new Source("example", "second");
        s.Kit.Server.Holds.Register(second, new Rules());
        s.Owner.Holds.Register(second, new Rules());
        var other = s.Payer.Holds.Register(second, new Rules());
        int yes = 0, no = 0;
        void Submit(BodyHoldScope scope, ObjectKey key)
        {
            scope.Request(key, Array.Empty<byte>(), 10, () => true, _ => {}, h =>
            {
                if (h.Kind == HoldOutcomeKind.Aborted) no++;
                if (h.Kind == HoldOutcomeKind.Committed) yes++;
            });
        }
        Submit(s.PayerScope, s.Body.Key);
        Submit(other, s.Body.Key);
        for (int i = 0; i < 4; i++)
        {
            var extra = s.Kit.Spawn("body", default, s.Owner);
            Assert.True(s.Kit.RunUntilServerHas(extra));
            Submit(other, extra.Key);
        }
        Assert.True(s.Kit.RunUntil(() => yes + no == 6, 3));
        Assert.Equal(4, yes);
        Assert.Equal(2, no);
    }

    [Fact]
    public void OwnerDeclineAndUnpaidConfirmationHaveNoRefundOrCommand()
    {
        var s = new Setup(); s.O.Allow = false;
        var refused = s.Request();
        Assert.True(s.Kit.RunUntil(() => !refused.Pending, 2));
        Assert.Equal(0, s.Debits);
        s.O.Allow = true;
        int attempts = 0;
        var unpaid = s.PayerScope.Request(s.Body.Key, Array.Empty<byte>(), 1,
            () => { attempts++; return false; }, _ => s.Refunds++, h => s.Outcomes.Add(h.Kind));
        Assert.True(s.Kit.RunUntil(() => !unpaid.Pending, 2));
        Assert.Equal(1, attempts); Assert.Equal(0, s.Refunds); Assert.Equal(0, s.O.Steps);
        Assert.All(s.Outcomes, h => Assert.Equal(HoldOutcomeKind.Aborted, h));
    }

    [Fact]
    public void AbsentServerRegistrationTimesOutFree()
    {
        var s = new Setup();
        var missing = s.Payer.Holds.Register(new Source("example", "missing"), new Rules());
        var t = missing.Request(s.Body.Key, Array.Empty<byte>(), 1, () => { s.Debits++; return true; },
            _ => s.Refunds++, h => s.Outcomes.Add(h.Kind));
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 5.1f));
        Assert.Equal(HoldOutcomeKind.Aborted, Assert.Single(s.Outcomes));
        Assert.Equal(0, s.Debits); Assert.Equal(0, s.Refunds);
    }

    private static int LiveSends(Setup s, KitMachine owner)
    {
        return s.Kit.Trace.Count(trace =>
        {
            if (trace.Kind != "send" || trace.From != s.Kit.Server.Peer || trace.To != owner.Peer) return false;
            var bytes = Convert.FromBase64String(trace.Data);
            if (bytes.Length < 11 || bytes[0] != 2) return false;
            int nameLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(9));
            var frame = Volund.Net.HoldFrame.Decode(bytes[(11 + nameLength)..]);
            return frame?.Op == Volund.Net.HoldOp.Live;
        });
    }

    [Fact]
    public void RefreshRestoresBeforeNextResendAndCanNeverPayAgain()
    {
        var s = new Setup(); var t = s.Start();
        var original = s.O.Last;
        s.Kit.Unload(s.Owner, s.Body); s.Kit.Load(s.Owner, s.Body);
        Assert.True(s.OwnerScope.Refresh(s.Body.Key));
        Assert.True(s.Kit.RunUntil(() => s.Body.Loaded(s.Owner).Motion.Writes > 0, .15f));
        Assert.True(s.OwnerScope.Refresh(s.Body.Key));
        s.Kit.RunUntil(() => false, .7f);
        Assert.Equal(1, s.O.Restorations);
        Assert.Equal(original.Deadline, s.O.Last.Deadline);
        Assert.Equal(t.Id, s.O.Last.HoldId);
        Assert.Equal(1, s.Debits);
        Assert.Equal(HoldOutcomeKind.Committed, Assert.Single(s.Outcomes));
    }

    [Fact]
    public void DelayedFormerOwnerRefreshCannotAdvanceNewOwnersSchedule()
    {
        var s = new Setup(stationary: true); s.Start();
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        s.Kit.Link(s.Owner, s.Kit.Server).Hold();
        Assert.True(s.OwnerScope.Refresh(s.Body.Key));
        TransferLeavingFormerViewStale(s);
        Assert.True(s.Kit.RunUntil(() => s.P.Steps > 0, 2.5f));
        s.Kit.RunUntil(() => false, .12f);
        var before = LiveSends(s, s.Payer);
        Assert.True(before > 0);
        s.Kit.Link(s.Owner, s.Kit.Server).Release();
        s.Kit.RunUntil(() => false, .15f);
        Assert.Equal(before, LiveSends(s, s.Payer));
        Assert.False(s.OwnerScope.Refresh(s.Body.Key));
    }

    private static void TransferLeavingFormerViewStale(Setup s)
    {
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        // Let the old driver move before and after the claim. Its newer position
        // records are in transit throughout the fence, independently of hold RPCs.
        s.Kit.OwnerSyncDelay = 20;
        var position = s.Body.PositionSeenBy(s.Owner);
        s.O.Velocity = s.P.Velocity = Vector3.UnitX;
        s.Kit.Step();
        Assert.NotEqual(position, s.Body.PositionSeenBy(s.Owner));
        s.Kit.Load(s.Payer, s.Body);
        s.Kit.OwnerSyncDelay = 0;
        s.Kit.Handoff(s.Body, s.Payer);
        s.Kit.OwnerSyncDelay = 20;
        // The claim reaches the server after the link's delay, whatever it is.
        Assert.True(s.Kit.RunUntil(() => s.Body.OwnerSeenBy(s.Kit.Server) == s.Payer.Peer, 1));
        Assert.Equal(s.Owner.Peer, s.Body.OwnerSeenBy(s.Owner));
        Assert.Equal(s.Payer.Peer, s.Body.OwnerSeenBy(s.Payer));
    }

    [Fact]
    public void AcknowledgedRevocationFencesDelayedLiveCopiesWhileBothMachinesSeeOwnership()
    {
        var s = new Setup(stationary: true); s.Start();
        var packet = s.Kit.Trace.Last(t => t.Kind == "send" && t.To == s.Owner.Peer &&
            t.From == s.Kit.Server.Peer && IsLive(Convert.FromBase64String(t.Data)));
        var oldBody = s.Body.Loaded(s.Owner);
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        s.Kit.Link(s.Owner, s.Kit.Server).Hold();
        TransferLeavingFormerViewStale(s);
        s.Kit.RunUntil(() => false, .1f);
        int stopped = oldBody.Motion.Writes;
        s.Kit.RunUntil(() => false, .1f);
        Assert.Equal(stopped, oldBody.Motion.Writes);
        Assert.Equal(0, s.Body.Loaded(s.Payer).Motion.Writes);
        s.Kit.Link(s.Owner, s.Kit.Server).Release();
        Assert.True(s.Kit.RunUntil(() => s.Body.Loaded(s.Payer).Motion.Writes > 0, .25f));
        var link = s.Kit.Link(s.Kit.Server, s.Owner);
        link.Duplicate = 1; link.Reorder = .03;
        s.Kit.Transmit(s.Kit.Server, s.Owner.Peer, Convert.FromBase64String(packet.Data));
        s.Kit.RunUntil(() => false, .2f);
        Assert.Equal(s.Owner.Peer, s.Body.OwnerSeenBy(s.Owner));
        Assert.Equal(stopped, oldBody.Motion.Writes);
    }

    private static bool IsLive(byte[] frame)
    {
        if (frame.Length < 11 || frame[0] != 2) return false;
        int size = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(9));
        return Volund.Net.HoldFrame.Decode(frame[(11 + size)..])?.Op == Volund.Net.HoldOp.Live;
    }

    [Fact]
    public void SilentConnectedFormerOwnerCannotOverlapItsSuccessor()
    {
        var s = new Setup(ownerConfirm: 8, stationary: true); s.Start();
        var lastSend = s.Kit.Trace.Last(t => t.Kind == "send" && t.To == s.Owner.Peer &&
            t.From == s.Kit.Server.Peer && IsLive(Convert.FromBase64String(t.Data))).Time;
        var old = s.Body.Loaded(s.Owner);
        int before = old.Motion.Writes;
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        TransferLeavingFormerViewStale(s);
        s.Kit.RunUntil(() => false, 1);
        Assert.True(old.Motion.Writes > before);
        Assert.Equal(0, s.Body.Loaded(s.Payer).Motion.Writes);
        Assert.True(s.Kit.RunUntil(() => s.Body.Loaded(s.Payer).Motion.Writes > 0, 1.1f));
        var nextSend = s.Kit.Trace.First(t => t.Kind == "send" && t.To == s.Payer.Peer &&
            t.From == s.Kit.Server.Peer && IsLive(Convert.FromBase64String(t.Data))).Time;
        Assert.InRange(nextSend - lastSend, 2, 2.05);
        Assert.Equal(s.Owner.Peer, s.Body.OwnerSeenBy(s.Owner));
        int stopped = old.Motion.Writes;
        s.Kit.Link(s.Kit.Server, s.Owner).Release();
        s.Kit.RunUntil(() => false, .4f);
        Assert.Equal(stopped, old.Motion.Writes);
    }

    [Fact]
    public void ConnectionDepartureOpensFenceWithoutWaitingForItsTimeout()
    {
        var s = new Setup(stationary: true); s.Start();
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        TransferLeavingFormerViewStale(s);
        s.Kit.RunUntil(() => false, .15f);
        Assert.Equal(0, s.Body.Loaded(s.Payer).Motion.Writes);
        s.Kit.Disconnect(s.Owner);
        Assert.True(s.Kit.RunUntil(() => s.Body.Loaded(s.Payer).Motion.Writes > 0, .15f));
        Assert.Equal(1, s.Debits);
    }

    [Theory]
    [InlineData("ack")]
    [InlineData("timeout")]
    [InlineData("leave")]
    public void ReplacementInAnotherScopeWaitsForEarlierAuthority(string opens)
    {
        var s = new Setup(stationary: true); var t = s.Start();
        var oldLive = s.Kit.Trace.Last(e => e.Kind == "send" && e.From == s.Kit.Server.Peer &&
            e.To == s.Owner.Peer && IsLive(Convert.FromBase64String(e.Data)));
        var oldBody = s.Body.Loaded(s.Owner);
        var replacement = new Source("example", "replacement");
        s.Kit.Server.Holds.Register(replacement, new Rules());
        var scope = s.Payer.Holds.Register(replacement, new Rules());
        s.Kit.Link(s.Kit.Server, s.Owner).Hold();
        TransferLeavingFormerViewStale(s);
        Assert.True(s.ServerScope.Release(t.Id));
        int paid = 0;
        var next = scope.Request(s.Body.Key, Array.Empty<byte>(), 10, () => { paid++; return true; }, _ => {}, _ => {});
        s.Kit.RunUntil(() => false, .2f);
        Assert.Equal(0, paid);
        if (opens == "ack") s.Kit.Link(s.Kit.Server, s.Owner).Release();
        else if (opens == "leave") s.Kit.Disconnect(s.Owner);
        else
        {
            s.Kit.RunUntil(() => false, 1);
            Assert.Equal(0, s.Body.Loaded(s.Payer).Motion.Writes);
            Assert.Equal(0, paid);
        }
        Assert.True(s.Kit.RunUntil(() => !next.Pending, opens == "timeout" ? 1.3f : .6f));
        Assert.Equal(1, paid);
        if (opens != "leave")
        {
            var link = s.Kit.Link(s.Kit.Server, s.Owner);
            link.Release(); link.Duplicate = 1; link.Reorder = .02;
            int stopped = oldBody.Motion.Writes;
            s.Kit.Transmit(s.Kit.Server, s.Owner.Peer, Convert.FromBase64String(oldLive.Data));
            s.Kit.RunUntil(() => false, .2f);
            Assert.Equal(s.Owner.Peer, s.Body.OwnerSeenBy(s.Owner));
            Assert.Equal(stopped, oldBody.Motion.Writes);
        }
        Assert.True(s.Body.Loaded(s.Payer).Motion.Writes > 0);
        Assert.Equal(1, s.Debits); Assert.Equal(0, s.Refunds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadRejectsCopiedRecordsFromAnotherWorldOrServer(bool differentWorld)
    {
        var s = new Setup(); s.Start();
        s.Kit.Load(s.Payer, s.Body);
        Assert.True(s.Kit.RunUntil(() => s.PayerScope.Read(s.Body.Key, new()) == 1, 1));
        var bytes = s.Body.DataSeenBy(s.Owner, HoldNote.Name);
        Assert.Equal(72, bytes.Length);
        bytes[differentWorld ? 24 : 32] ^= 1;
        s.Kit.SetData(s.Body, s.Owner, HoldNote.Name, bytes);
        Assert.False(s.OwnerScope.Refresh(s.Body.Key));
        Assert.True(s.Kit.RunUntil(() => s.PayerScope.Read(s.Body.Key, new()) == 0, 1));
    }

    [Theory]
    [InlineData(.199, false)]
    [InlineData(.2, true)]
    [InlineData(2, true)]
    [InlineData(2.001, false)]
    public void RegistrationChecksResendInterval(double interval, bool allowed)
    {
        var k = new NetKit(0);
        var rules = new Rules { ResendSeconds = interval, ConfirmSeconds = 5 };
        if (allowed) k.Server.Holds.Register(Source, rules).Dispose();
        else Assert.Throws<ArgumentException>(() => k.Server.Holds.Register(Source, rules));
    }

    [Fact]
    public void ScopeCanLowerLiveAndPayerLimits()
    {
        var k = new NetKit(2);
        k.Server.Holds.Register(Source, new Rules { MaxLiveHolds = 2, MaxPerPayer = 1 });
        var scopes = k.Clients.Select(c => c.Holds.Register(Source, new Rules())).ToArray();
        Assert.True(k.RunUntil(() => k.Server.Ready.Count == 2 && k.Clients.All(c => c.Ready.Count > 0), 1));
        int charged = 0, aborts = 0;
        foreach (var i in new[] { 0, 0, 1, 1 })
        {
            var body = k.Spawn("body", default, k.Clients[i]);
            Assert.True(k.RunUntilServerHas(body));
            var t = scopes[i].Request(body.Key, Array.Empty<byte>(), 10, () => { charged++; return true; }, _ => {},
                h => { if (h.Kind == HoldOutcomeKind.Aborted) aborts++; });
            Assert.True(k.RunUntil(() => !t.Pending, 2));
        }
        Assert.Equal(2, charged); Assert.Equal(2, aborts);
    }

    [Fact]
    public void ObserverNoteHasFixedCostAndNoPrivateTermsAndIsDeletedWithoutItsWriter()
    {
        var s = new Setup(); s.O.DataSize = 1024;
        var payload = Enumerable.Repeat((byte)0xc3, 1024).ToArray();
        var t = s.Request(10, payload);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 2));
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        var pair = Assert.Single(s.Body.Data);
        Assert.Equal(72, pair.Value.Length);
        Assert.True(s.ServerScope.MatchesNote(s.Body.Key, pair.Value));
        s.Kit.Load(s.Payer, s.Body);
        var notes = new List<HoldObservation>();
        Assert.Equal(1, s.PayerScope.Read(s.Body.Key, notes));
        var note = Assert.Single(notes);
        Assert.Equal(s.O.Last.Deadline, note.Deadline);
        Assert.Equal(s.O.Last.Revision, note.Revision);
        Assert.Equal(s.Payer.ReportedPlayerId, note.PayerPlayerId);
        var other = s.Payer.Holds.Register(new Source("other", "scope"), new Rules());
        Assert.Equal(0, other.Read(s.Body.Key, new()));
        s.Kit.Disconnect(s.Owner);
        Assert.True(s.ServerScope.Release(t.Id));
        Assert.Empty(s.Body.Data);
        Assert.Equal(1, s.PayerScope.Read(s.Body.Key, new()));
        Assert.False(s.ServerScope.MatchesNote(s.Body.Key, pair.Value));
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 2));
        Assert.Equal(0, s.Refunds);
    }

    [Fact]
    public void ClientClockCrossingDeadlineStopsWithoutServerExpiryOrRevivalOnCorrection()
    {
        var s = new Setup(); s.Start();
        var body = s.Body.Loaded(s.Owner);
        int before = body.Motion.Writes;
        s.Owner.ClockOffset = 60;
        s.Kit.Step();
        s.Owner.ClockOffset = 0;
        s.Kit.RunUntil(() => false, 1.2f);
        Assert.Equal(before, body.Motion.Writes);
        Assert.True(s.Kit.WorldTime < s.O.Last.Deadline);
        Assert.Null(s.Body.DataSeenBy(s.Owner, HoldNote.Name));
        Assert.True(s.Kit.RunUntil(() => s.Body.Data.Count == 0, 10));
    }
}
