using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// A hold service that stops on one machine (an outage there) and starts afresh, as the plugin does once the service is
// usable again. Only that machine stops. Nothing from before the stop resumes, a re-registered scope with the same
// source picks up no old operation, and the kit's monitors hold throughout: no body driven by two machines, no hold paid
// twice. Record objects stay on the server.
public partial class BodyHoldTests
{
    private static readonly Source Ledger = new("example", "ledger");

    private static RecordScope Ledgered(NetKit kit, KitMachine payer)
    {
        var records = kit.Server.Records(Ledger);
        Assert.True(kit.RunUntilServerHasCharacter(payer));
        Assert.Equal(RecordWrite.Applied, records.TryApply(RecordSubject.Character(payer.ReportedPlayerId), Guid.NewGuid(), _ => new byte[] { 1 }));
        return records;
    }

    private static void RecordsStayOnTheServer(NetKit kit)
    {
        kit.SaveWorld();
        kit.Step();
        Assert.True(kit.RecordVehicleCount > 0);
        for (int i = 0; i < kit.RecordVehicleCount; i++)
            Assert.All(kit.RecordVehicle(i).Views.Keys, machine => Assert.Same(kit.Server, machine));
    }

    private static void Restart(KitMachine machine, NetKit kit, double gap = .5)
    {
        machine.StopHolds();
        kit.RunUntil(() => false, (float)gap);
        machine.StartHolds();
    }

    // The payer stops while its paid hold runs. Its ticket ends once, charge kept; the server ends the operation on the
    // payer's release; replies for it never reach the scope registered again with the same source, and that scope's own
    // hold on the same body runs and is paid once.
    [Fact]
    public void APayerRestartInAPaidRunningHoldEndsItOnceAndResumesNothing()
    {
        var s = new Setup();
        Ledgered(s.Kit, s.Payer);
        var serverEnds = new List<HoldEnding>();
        s.ServerScope.OperationEnded += serverEnds.Add;
        var ticket = s.Start();

        s.Payer.StopHolds();
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, s.Outcomes);
        Assert.Equal("Body hold service stopped", s.Results[1].Reason);
        Assert.True(s.Kit.RunUntil(() => serverEnds.Count == 1, 2));
        Assert.Equal("Released", serverEnds[0].Reason);
        s.Kit.RunUntil(() => false, .5f);
        s.Payer.StartHolds();

        var again = s.Payer.Holds.Register(Source, new Rules());
        // The server's kept Ended and its receipt replays for the old operation are all ignored.
        s.Kit.RunUntil(() => false, 3);
        Assert.Equal(2, s.Outcomes.Count);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));

        int debits = 0, refunds = 0;
        var outcomes = new List<HoldOutcomeKind>();
        again.Request(s.Body.Key, new byte[] { 1 }, 1, () => { debits++; return true; }, _ => refunds++, o => outcomes.Add(o.Kind));
        Assert.True(s.Kit.RunUntil(() => outcomes.Count == 2, 8));
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, outcomes);
        Assert.Equal((1, 0), (debits, refunds));
        Assert.Equal((1, 0), (s.Debits, s.Refunds));
        RecordsStayOnTheServer(s.Kit);
    }

    // The payer stops after paying and before it hears Committed. Its ticket aborts and refunds once, whatever the server
    // does with the payment it had already received; the restarted payer is never asked to pay for it again.
    [Fact]
    public void APayerRestartBetweenPaymentAndCommitRefundsOnceAndNeverPaysAgain()
    {
        var s = new Setup();
        Ledgered(s.Kit, s.Payer);
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        s.Paying = () => toPayer.Held = true;
        var ticket = s.Request();
        Assert.True(s.Kit.RunUntil(() => s.Debits == 1, 3));
        s.Kit.RunUntil(() => false, .3f);
        Assert.True(ticket.Pending);

        s.Payer.StopHolds();
        Assert.Equal(new[] { HoldOutcomeKind.Aborted }, s.Outcomes);
        Assert.Equal((1, 1), (s.Debits, s.Refunds));
        toPayer.Held = false;
        s.Payer.StartHolds();
        var payer = new Rules();
        s.Payer.Holds.Register(Source, payer);
        s.Kit.RunUntil(() => false, 12);
        Assert.Equal((1, 1), (s.Debits, s.Refunds));
        Assert.Single(s.Outcomes);
        RecordsStayOnTheServer(s.Kit);
    }

    // The owner stops while it drives a paid hold. The server, which did not stop, keeps renewing the operation to that
    // owner, now with the owner's new probe stamps; the scope registered again with the same source never restores or
    // drives it. The payer keeps its charge and hears Ended at the deadline. The re-registered owner then runs a new hold
    // on the same body.
    [Fact]
    public void AnOwnerRestartInAPaidRunningHoldNeverDrivesTheOldOperationAgain()
    {
        var s = new Setup();
        Ledgered(s.Kit, s.Payer);
        var ticket = s.Start();
        Assert.True(s.Kit.RunUntil(() => s.O.Steps > 0, 2));
        var deadline = s.Results[0].Deadline;

        Restart(s.Owner, s.Kit);
        var owner = new Rules();
        s.Owner.Holds.Register(Source, owner);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 12));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.Equal("Deadline reached", s.Results[1].Reason);
        Assert.True(s.Owner.WorldTime >= deadline - .1);
        Assert.Equal((0, 0, 0), (owner.Reservations, owner.Restorations, owner.Steps));
        Assert.Equal((1, 0), (s.Debits, s.Refunds));

        var next = s.Request(2);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 4, 10));
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, s.Outcomes.Skip(2));
        Assert.True(owner.Steps > 0);
        Assert.Equal(1, owner.Reservations);
        Assert.Equal((2, 0), (s.Debits, s.Refunds));
        RecordsStayOnTheServer(s.Kit);
    }

    // The server stops while a paid hold runs. The payer hears Ended once, charge kept. The restarted server, with a scope
    // registered again under the same source, answers the old operation's late frames as gone and admits nothing for them;
    // its own revisions stay above the old ones, and its first grant for the body waits for the old grant to lapse, so
    // the owner never drives the body under two grants.
    [Fact]
    public void AServerRestartInAPaidRunningHoldEndsItOnceAndFencesTheBody()
    {
        var s = new Setup();
        Ledgered(s.Kit, s.Payer);
        var ticket = s.Start();
        long oldRevision = s.Kit.Server.Holds.Service.Revision;
        var oldGrant = s.Kit.Server.Holds.Service.Authority.Wait(s.Body.Key, s.Kit.Server.Holds.Service.World.Now);
        Assert.True(oldGrant > 0);

        s.Kit.Server.StopHolds();
        s.Kit.Server.StartHolds();
        var server = new Rules();
        var scope = s.Kit.Server.Holds.Register(Source, server);
        var service = s.Kit.Server.Holds.Service;
        Assert.True(service.Authority.Wait(s.Body.Key, service.World.Now) > 0);
        Assert.Equal(oldRevision, service.Revision);

        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2, 3));
        Assert.Equal(HoldOutcomeKind.Ended, s.Outcomes[1]);
        Assert.Equal((1, 0), (s.Debits, s.Refunds));

        // The old operation's frames, arriving late at the new server: a request, a payment, a start receipt.
        var payer = s.Kit.Server.Protocol.Connection(s.Payer.Peer);
        var owner = s.Kit.Server.Protocol.Connection(s.Owner.Peer);
        var request = new HoldFrame { Op = HoldOp.Request, Id = ticket.Id, Receipt = Guid.NewGuid(), Target = s.Body.Key,
            Session = s.Kit.Server.Protocol.Server, WorldUid = s.Kit.WorldUid, Seconds = 5, Sequence = 1_000_000 };
        int before = s.Kit.Trace.Count;
        scope.Receive(payer, false, request);
        scope.Receive(payer, false, request.Copy(HoldOp.Paid));
        scope.Receive(owner, false, request.Copy(HoldOp.Started));
        s.Kit.RunUntil(() => false, 1);
        Assert.Equal(0, server.Admissions);
        Assert.Contains(s.Kit.Trace.Skip(before).Select(Message), f => f?.Op == HoldOp.Missing && f.Id == ticket.Id);

        var next = s.Request(2);
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 4, 10));
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, s.Outcomes.Skip(2));
        Assert.True(s.Kit.Server.Holds.Service.Revision > oldRevision);
        Assert.Equal(1, server.Admissions);
        Assert.Equal((2, 0), (s.Debits, s.Refunds));
        RecordsStayOnTheServer(s.Kit);
    }

    // A server stop and restart while the body changes owner: the new server grants the body to its new owner only after
    // the old owner's grant has lapsed. The kit's dual-drive monitor fails the step if both machines drive it.
    [Fact]
    public void AServerRestartNeverLetsTwoOwnersDriveOneBody()
    {
        var kit = new NetKit(3);
        var first = kit.Clients[0];
        var second = kit.Clients[1];
        var payer = kit.Clients[2];
        Ledgered(kit, payer);
        var rules = new[] { new Rules(), new Rules { Velocity = default }, new Rules { Velocity = default }, new Rules() };
        kit.Server.Holds.Register(Source, rules[0]);
        first.Holds.Register(Source, rules[1]);
        second.Holds.Register(Source, rules[2]);
        var scope = payer.Holds.Register(Source, rules[3]);
        var body = kit.Spawn("body", default, first);
        Assert.True(kit.RunUntilServerHas(body));
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 3 && kit.Clients.All(c => c.Ready.Count > 0), 2));
        var outcomes = new List<HoldOutcomeKind>();
        int debits = 0, refunds = 0;
        scope.Request(body.Key, new byte[] { 1 }, 20, () => { debits++; return true; }, _ => refunds++, o => outcomes.Add(o.Kind));
        Assert.True(kit.RunUntil(() => outcomes.Count == 1 && rules[1].Steps > 0, 3));
        Assert.Equal(HoldOutcomeKind.Committed, outcomes[0]);

        kit.Server.StopHolds();
        kit.Server.StartHolds();
        var restarted = new Rules();
        kit.Server.Holds.Register(Source, restarted);
        // The first owner's grant is still live: the new server fences the body for it.
        var service = kit.Server.Holds.Service;
        Assert.True(service.Authority.Wait(body.Key, service.World.Now) > 0);
        if (body.Loaded(second) == null) kit.Load(second, body);
        kit.Handoff(body, second, first);
        Assert.True(kit.RunUntil(() => body.OwnerSeenBy(kit.Server) == second.Peer && body.OwnerSeenBy(second) == second.Peer, 2));
        scope.Request(body.Key, new byte[] { 1 }, 3, () => { debits++; return true; }, _ => refunds++, o => outcomes.Add(o.Kind));
        Assert.True(kit.RunUntil(() => outcomes.Count == 4, 12));
        Assert.Equal(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended, HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }, outcomes);
        Assert.True(rules[2].Steps > 0);
        Assert.Equal((2, 0), (debits, refunds));
        RecordsStayOnTheServer(kit);
    }

    // BodyHolds.LongestConfirmSeconds carries across the restart: it never decreases, even before any new registration.
    [Fact]
    public void TheLongestConfirmationCarriesAcrossARestart()
    {
        var s = new Setup(ownerConfirm: 7);
        Assert.Equal(7, s.Owner.Holds.LongestConfirmSeconds);
        Restart(s.Owner, s.Kit);
        Assert.Equal(7, s.Owner.Holds.LongestConfirmSeconds);
        s.Owner.Holds.Register(Source, new Rules { ConfirmSeconds = 2 });
        Assert.Equal(7, s.Owner.Holds.LongestConfirmSeconds);
        Restart(s.Owner, s.Kit);
        Assert.Equal(7, s.Owner.Holds.LongestConfirmSeconds);
    }

    // A restarted payer continues the request numbering, so a server that did not stop admits its first request at once
    // instead of discarding it as a repeat of a number it has seen.
    [Fact]
    public void ARestartedPayerIsAdmittedAtOnce()
    {
        var s = new Setup();
        for (int i = 0; i < 3; i++)
        {
            s.Request(1);
            Assert.True(s.Kit.RunUntil(() => s.Outcomes.Count == 2 * (i + 1), 6));
        }
        Restart(s.Payer, s.Kit);
        var outcomes = new List<HoldOutcome>();
        var again = s.Payer.Holds.Register(Source, new Rules());
        again.Request(s.Body.Key, new byte[] { 1 }, 1, () => true, _ => { }, outcomes.Add);
        Assert.True(s.Kit.RunUntil(() => outcomes.Count != 0, 3));
        Assert.Equal(HoldOutcomeKind.Committed, outcomes[0].Kind);
    }

    // The fence of IDs a stopped service leaves is bounded and lapses.
    [Fact]
    public void RetiredIdsAreBoundedAndLapse()
    {
        var ids = new HoldIds();
        for (int i = 0; i < HoldIds.Limit + 10; i++) ids.Remember(Guid.NewGuid(), 100);
        Assert.Equal(HoldIds.Limit, ids.Count);
        var kept = Guid.NewGuid();
        ids.Remember(kept, 200);
        Assert.True(ids.Contains(kept, 150));
        ids.Forget(150);
        Assert.Equal(1, ids.Count);
        Assert.False(ids.Contains(kept, 200));
    }
}
