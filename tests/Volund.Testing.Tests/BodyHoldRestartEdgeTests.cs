using System.Numerics;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Edge cases of body-hold service restart across sessions, repeated outages, renewals, expiry and retirement.
public partial class BodyHoldTests
{
    [Fact]
    public void RestartingHoldServiceWithoutClosingPreviousThrows()
    {
        var s = new Setup();
        Assert.Throws<InvalidOperationException>(() => s.Kit.Server.OpenHolds(s.Kit.Server.Holds.Service));
    }

    [Fact]
    public void RestartAfterPriorSessionChangeDoesNotResetNewServiceOnFirstUpdate()
    {
        var s = new Setup();
        // Advance the owner's session counter via a reconnect so Peers.Session is non-zero.
        s.Kit.Disconnect(s.Owner);
        s.Kit.Step();
        s.Kit.Connect(s.Owner);
        Assert.True(s.Kit.RunUntil(() => s.Owner.Ready.Count > 0, 3));
        Assert.True(s.Owner.Protocol.Session > 0);
        var body2 = s.Kit.Spawn("b2", default, s.Owner);
        Assert.True(s.Kit.RunUntilServerHas(body2));

        s.Owner.StopHolds();
        s.Owner.StartHolds();
        var fresh = new Rules();
        var scope = s.Owner.Holds.Register(Source, fresh);
        // Record a revocation fence on the fresh scope before its first update.
        var serverConn = s.Owner.Protocol.Connection(s.Owner.Protocol.Server);
        var revoke = new HoldFrame
        {
            Op = HoldOp.Revoke, Id = Guid.NewGuid(), Target = body2.Key,
            Session = s.Owner.Protocol.Server, WorldUid = s.Kit.WorldUid, Revision = 50
        };
        scope.Receive(serverConn, true, revoke);
        // First update must NOT call ResetSession (which would wipe the revocation fence).
        s.Kit.Step();
        var staleOffer = new HoldFrame
        {
            Op = HoldOp.Offer, Id = Guid.NewGuid(), Target = body2.Key,
            Session = s.Owner.Protocol.Server, WorldUid = s.Kit.WorldUid, Revision = 50,
            ProbeEpoch = s.Owner.Holds.Service.ProbeEpoch, Probe = s.Owner.Holds.Service.LastProbe, ConfirmFor = 2
        };
        scope.Receive(serverConn, true, staleOffer);
        Assert.Equal(0, fresh.Reservations);
    }

    [Fact]
    public void SecondServerRestartStillRetiresOperationsFromBeforeTheFirst()
    {
        var s = new Setup();
        var ticket = s.Start();
        var oldId = ticket.Id;
        var oldReceipt = ticket.Frame.Receipt;

        s.Kit.Server.StopHolds();
        s.Kit.Server.StartHolds();
        s.Kit.Server.StopHolds();
        s.Kit.Server.StartHolds();

        var serverRules = new Rules();
        var serverScope = s.Kit.Server.Holds.Register(Source, serverRules);
        var payerConn = s.Kit.Server.Protocol.Connection(s.Payer.Peer);
        var late = new HoldFrame
        {
            Op = HoldOp.Request, Id = oldId, Receipt = oldReceipt, Target = s.Body.Key,
            Session = s.Kit.Server.Protocol.Server, WorldUid = s.Kit.WorldUid, Seconds = 5, Sequence = 900_000
        };
        int mark = s.Kit.Trace.Count;
        serverScope.Receive(payerConn, false, late);
        s.Kit.Step();
        Assert.Equal(0, serverRules.Admissions);
        Assert.Contains(s.Kit.Trace.Skip(mark).Select(Message), f => f?.Op == HoldOp.Missing && f.Id == oldId);
    }

    [Fact]
    public void RestartedOwnerIgnoresRenewalsForRetiredOperationsWithoutRefreshing()
    {
        var s = new Setup();
        var ticket = s.Start();
        Assert.True(s.Kit.RunUntil(() => s.O.Steps > 0, 2));

        s.Owner.StopHolds();
        s.Owner.StartHolds();
        var ownerRules = new Rules();
        s.Owner.Holds.Register(Source, ownerRules);
        // Wait for the restarted owner to send a fresh probe and for the server to send renewals stamped with it.
        int mark = s.Kit.Trace.Count;
        s.Kit.RunUntil(() => false, 2.5f);
        Assert.DoesNotContain(s.Kit.Trace.Skip(mark).Select(Message),
            f => f?.Op == HoldOp.Refresh && f.Id == ticket.Id);
        Assert.Equal((0, 0, 0), (ownerRules.Reservations, ownerRules.Restorations, ownerRules.Steps));
    }

    [Fact]
    public void HoldServiceUpdateForgetsExpiredKnownIdsBeforeCapacityEviction()
    {
        var s = new Setup();
        var service = s.Kit.Server.Holds.Service;
        var longLived = Guid.NewGuid();
        service.Know(longLived, 300);
        for (int i = 0; i < HoldIds.Limit - 1; i++) service.Know(Guid.NewGuid(), 0.25);

        // Advance past the short entries' expiry so HoldService.Update runs Forget.
        s.Kit.RunUntil(() => false, 1.5f);
        service.Know(Guid.NewGuid(), 300);

        s.Kit.Server.StopHolds();
        s.Kit.Server.StartHolds();
        Assert.True(s.Kit.Server.Holds.Service.Retired(longLived));
    }

    [Fact]
    public void HoldIdsForgetCompactsOrderQueueSoMemoryStaysBounded()
    {
        var ids = new HoldIds();
        double now = 0;
        // Warm up dictionary and queue to ~1024 entries.
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 1000; i++) ids.Remember(Guid.NewGuid(), now + 1);
            now += 2;
            ids.Forget(now);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int round = 0; round < 40; round++)
        {
            for (int i = 0; i < 1000; i++) ids.Remember(Guid.NewGuid(), now + 1);
            now += 2;
            ids.Forget(now);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // Without order-queue compaction, the queue grows past 40,000 Guids (>1 MB).
        Assert.True(allocated < 200_000, $"expected bounded queue allocations, got {allocated} bytes");
    }

    [Fact]
    public void RestartedPayerDoesNotSendSettledForLateRepliesOfRetiredOperations()
    {
        var s = new Setup();
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        s.Paying = () => toPayer.QueuedBytes = 10240;
        var ticket = s.Request(1);
        Assert.True(s.Kit.RunUntil(() => s.Kit.Server.Protocol.KeptCount == 2, 6));

        s.Payer.StopHolds();
        s.Payer.StartHolds();
        s.Payer.Holds.Register(Source, new Rules());

        int mark = s.Kit.Trace.Count;
        toPayer.QueuedBytes = 0;
        s.Kit.RunUntil(() => false, 2);
        Assert.DoesNotContain(s.Kit.Trace.Skip(mark).Select(Message),
            f => f?.Op == HoldOp.Settled && f.Id == ticket.Id);
    }

    [Fact]
    public void RestartedOwnerAppliesAndAcknowledgesLateRevocationAndClear()
    {
        var s = new Setup();
        var ticket = s.Start();
        Assert.True(s.Kit.RunUntil(() => s.O.Steps > 0, 2));
        var oldId = ticket.Id;

        var toOwner = s.Kit.Link(s.Kit.Server, s.Owner);
        toOwner.Hold();
        s.ServerScope.Release(oldId);
        s.Kit.RunUntil(() => false, .3f);

        s.Owner.StopHolds();
        s.Owner.StartHolds();
        var freshRules = new Rules();
        s.Owner.Holds.Register(Source, freshRules);

        int mark = s.Kit.Trace.Count;
        toOwner.Release();
        Assert.True(s.Kit.RunUntil(() =>
            s.Kit.Trace.Skip(mark).Select(Message).Any(f => f?.Op == HoldOp.Revoked && f.Id == oldId) &&
            s.Kit.Trace.Skip(mark).Select(Message).Any(f => f?.Op == HoldOp.Seen && f.Id == oldId), 4));
        Assert.Equal((0, 0, 0), (freshRules.Reservations, freshRules.Restorations, freshRules.Steps));

        var next = s.Request(2);
        Assert.True(s.Kit.RunUntil(() => !next.Pending && !next.Committed, 10));
        Assert.True(freshRules.Steps > 0);
    }
}
