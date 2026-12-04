using System.Collections;
using System.Reflection;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Exercise the decoded state machine independently of transport validation and requester-side limits.
public class OwnerTransitionTests
{
    private static readonly Source Key = new("fixture", "transition");
    private readonly NetKit k = new(3);
    private KitMachine Caller => k.Clients[0];
    private KitMachine Owner => k.Clients[1];
    private readonly KitObject body;
    public OwnerTransitionTests()
    {
        for (int i = 0; i < 8; i++) k.Step();
        body = k.Spawn("body", default, Owner);
        Assert.True(k.RunUntilServerHas(body));
    }

    private static object Field(object value, string name) =>
        value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(value);
    private static IDictionary Table(KitMachine machine, string name) => (IDictionary)Field(machine.Requests.Router, name);
    private OwnerWire Request(Guid id = default) => new() { Id = id == default ? Guid.NewGuid() : id, Remaining = 2,
        Target = body.Key, Op = OwnerOp.Start, Key = Key };
    private void Input(KitMachine destination, KitMachine source, OwnerWire transition)
    {
        destination.Requests.Router.Receive(transition, destination.Protocol.Connection(source.Peer), source == k.Server);
    }
    private OwnerRequestTicket Pending(List<OwnerAnswer> answers, Action<OwnerAnswer> ended = null) =>
        Caller.Requests.Send(Key, body.Key, Array.Empty<byte>(), 3, answers.Add, ended);
    private static Guid OnlyToken(KitMachine machine) => Assert.Single(Table(machine, "routes").Keys.Cast<Guid>());

    [Fact]
    public void OnlyServerControlsClientExecutionAndCompletion()
    {
        var answers = new List<OwnerAnswer>();
        var ticket = Pending(answers);
        var m = Request(ticket.Id); m.Op = OwnerOp.Offer; m.Token = Guid.NewGuid();
        Input(Caller, Owner, m);
        Assert.Empty(Table(Caller, "offers"));
        m.Op = OwnerOp.Final; m.Kind = OwnerAnswerKind.Admitted;
        Input(Caller, Owner, m);
        Assert.True(ticket.Pending); Assert.Empty(answers);
        m.Kind = OwnerAnswerKind.Ended; Input(Caller, k.Server, m);
        Assert.True(ticket.Pending);
        m.Kind = OwnerAnswerKind.Refused; Input(Caller, k.Server, m);
        Assert.Equal(OwnerAnswerKind.Refused, Assert.Single(answers).Kind);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("sender")]
    [InlineData("generation")]
    public void EndBindsAllThreePartsOfAdmission(string change)
    {
        var ends = new List<OwnerAnswer>();
        Owner.Requests.Handle(Key, _ => OwnerVerdict.Admit());
        var t = Pending(new(), ends.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        var valid = t.Owner;
        var m = Request(t.Id); m.Op = OwnerOp.End; m.Token = t.Token;
        var sender = Owner;
        if (change == "sender") sender = k.Clients[2];
        if (change == "token") m.Token = Guid.NewGuid();
        // A new connection with the same peer number can be current before the listener's next sweep.
        if (change == "generation") t.Owner = new PeerConnection(valid.Peer, valid.Generation - 1, valid.Scope);
        Input(Caller, sender, m);
        Assert.Empty(ends);
        t.Owner = valid; m.Token = t.Token; Input(Caller, Owner, m);
        Assert.Equal(OwnerAnswerKind.Ended, Assert.Single(ends).Kind);
    }

    [Fact]
    public void OnlyEightEarlyEndsAreRetained()
    {
        var t = Pending(new(), _ => { });
        for (int i = 0; i < 9; i++)
        {
            var m = Request(t.Id); m.Op = OwnerOp.End; m.Token = Guid.NewGuid(); Input(Caller, Owner, m);
        }
        Assert.Equal(8, t.EarlyEnds.Count);
    }

    [Fact]
    public void ServerCountsPendingByConnectionIgnoresDuplicateAndFreesDepartedCaller()
    {
        var m = Request(); Input(k.Server, Caller, m); Input(k.Server, Caller, m);
        Assert.Single(Table(k.Server, "routes"));
        for (int i = 0; i < 9; i++) Input(k.Server, Caller, Request());
        Assert.Equal(8, Table(k.Server, "routes").Count);
        Input(k.Server, k.Clients[2], Request());
        Assert.Equal(9, Table(k.Server, "routes").Count);
        var handle = k.Server.Protocol.Connection(Caller.Peer);
        Assert.True(Table(k.Server, "callers").Contains(handle));
        k.Disconnect(Caller); k.Step();
        Assert.False(Table(k.Server, "callers").Contains(handle));
        Assert.Single(Table(k.Server, "routes"));
    }

    [Fact]
    public void ServerCapsReportedRemainingTimeAndChecksDeadlineBeforeServicingMessages()
    {
        var m = Request(); m.Remaining = 1;
        Input(k.Server, Caller, m);
        var token = OnlyToken(k.Server);
        var route = Table(k.Server, "routes")[token];
        double deadline = (double)Field(route, "Deadline");
        var permit = Request(m.Id); permit.Op = OwnerOp.Permit; permit.Token = token; permit.Remaining = 10;
        Input(k.Server, Owner, permit);
        Assert.False((bool)Field(route, "Permitted"));
        Input(k.Server, Caller, permit);
        Assert.Equal(deadline, (double)Field(route, "Deadline"));
        k.Step();
        token = OnlyToken(k.Server);
        var verdict = Request(m.Id); verdict.Op = OwnerOp.Verdict; verdict.Token = token;
        verdict.Kind = OwnerAnswerKind.Admitted;
        Input(k.Server, Caller, verdict);
        Assert.Single(Table(k.Server, "routes"));
        k.Elapsed += 1; Input(k.Server, Owner, verdict);
        Assert.Single(Table(k.Server, "routes")); // Expired traffic cannot complete this route ahead of Update.
        k.Step(); Assert.Empty(Table(k.Server, "routes"));
    }

    [Fact]
    public void ServerAttributesAdmissionToRespondingConnection()
    {
        var answers = new List<OwnerAnswer>(); var t = k.Server.Requests.Send(Key, body.Key, Array.Empty<byte>(), 2, answers.Add);
        k.Step();
        var m = Request(t.Id); m.Op = OwnerOp.Verdict; m.Token = OnlyToken(k.Server);
        m.Kind = OwnerAnswerKind.Admitted; m.Seen = Caller.Peer;
        Input(k.Server, Owner, m);
        Assert.Equal(Owner.Peer, Assert.Single(answers).OwnerSeen);
        Assert.Equal(k.Server.Protocol.Connection(Owner.Peer), answers[0].Connection);
    }

    [Fact]
    public void OfferAndExecutedTokenExpireAtTenSecondsIndependentlyOfHandledId()
    {
        var m = Request(); m.Op = OwnerOp.Offer; m.Token = Guid.NewGuid();
        Input(Owner, k.Server, m);
        k.Step(9.9f); Assert.Single(Table(Owner, "offers"));
        k.Step(.11f); Assert.Empty(Table(Owner, "offers"));
        int count = 0;
        Owner.Requests.Handle(Key, _ => { count++; return OwnerVerdict.Admit(); });
        void Execute(Guid token, Guid id)
        {
            var offer = Request(id); offer.Token = token; offer.Op = OwnerOp.Offer;
            Input(Owner, k.Server, offer);
            var exec = Request(id); exec.Op = OwnerOp.Execute; exec.Token = token; exec.Reason = offer.Reason;
            Input(Owner, k.Server, exec);
        }
        var id = Guid.NewGuid(); var tok = Guid.NewGuid(); Execute(tok, id);
        k.Step(.6f);
        var duplicate = Request(); duplicate.Op = OwnerOp.Offer; duplicate.Token = tok; Input(Owner, k.Server, duplicate);
        Assert.Empty(Table(Owner, "offers"));
        Execute(Guid.NewGuid(), id); Assert.Equal(1, count);
        k.Step(9.41f); Execute(tok, id); Assert.Equal(2, count);
        Assert.Equal(2, Owner.GuardedOwnerCalls);
    }

    [Fact]
    public void FullHandledWindowRefusesBeforeEnteringConsumer()
    {
        var handled = Field(Owner.Requests.Router, "handled");
        var remember = handled.GetType().GetMethod("Remember", BindingFlags.Instance | BindingFlags.NonPublic)!;
        double now = new KitMachine.OwnerWorld(Owner).Now;
        for (int i = 0; i < 4096; i++) remember.Invoke(handled, new object[] { Guid.NewGuid(), now });
        Owner.Requests.Handle(Key, _ => OwnerVerdict.Admit());
        var answers = new List<OwnerAnswer>(); var t = Pending(answers);
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        Assert.Equal("Duplicate or full request window", Assert.Single(answers).Reason);
        Assert.Equal(0, Owner.GuardedOwnerCalls);
    }

    [Fact]
    public void UnsupportedOwnerDeliversUnavailableBeforeTimeout()
    {
        var world = new NetKit(2, options: new NetKitOptions { ClientVersions = new[] { 1, 0 } });
        for (int i = 0; i < 8; i++) world.Step();
        var o = world.Spawn("body", default, world.Clients[1]);
        Assert.True(world.RunUntilServerHas(o));
        var answers = new List<OwnerAnswer>();
        var t = world.Server.Requests.Send(Key, o.Key, Array.Empty<byte>(), 5, answers.Add);
        Assert.True(world.RunUntil(() => !t.Pending, 1));
        Assert.Equal(OwnerAnswerKind.Unavailable, Assert.Single(answers).Kind);
    }

    [Fact]
    public void SweepUsesServerCopyEvenAfterAnotherMachineHasClaimed()
    {
        k.Step(.11f);
        k.OwnerSyncDelay = double.PositiveInfinity;
        k.Handoff(body, Caller); Owner.ReferencePosition = new(200, 0, 0);
        k.SweepOwnership = true; k.Step(2.01f);
        Assert.Equal(Caller.Peer, body.OwnerSeenBy(k.Server));
    }
    private void Permit(KitMachine caller, Guid id)
    {
        var route = Table(k.Server, "routes").Values.Cast<object>().Single(r => ((OwnerWire)Field(r, "Request")).Id == id);
        Input(k.Server, caller, new OwnerWire { Id = id, Op = OwnerOp.Permit, Token = (Guid)Field(route, "Token"), Remaining = 2 });
    }

    [Fact]
    public void ServerReservesSeparateCallerBudgetsAndDeduplicatesCompletedIds()
    {
        k.DedicatedServer = false; k.Handoff(body, k.Server, k.Server); k.Load(k.Server, body);
        for (int i = 0; i < 20; i++)
        {
            var m = Request(); Input(k.Server, Caller, m); Permit(Caller, m.Id);
            k.Server.Requests.Router.Update();
            Assert.Empty(Table(k.Server, "routes"));
            Input(k.Server, Caller, Request(m.Id));
            Assert.Empty(Table(k.Server, "routes"));
        }
        Input(k.Server, Caller, Request()); Assert.Empty(Table(k.Server, "routes"));
        Input(k.Server, k.Clients[2], Request()); Assert.Single(Table(k.Server, "routes"));
        k.Step(1); Input(k.Server, Caller, Request()); Assert.Equal(2, Table(k.Server, "routes").Count);
    }

    [Fact]
    public void ServerSharesEightActiveAndTwentyStartsPerDestination()
    {
        k.Link(k.Server, Owner).Hold();
        var arrivals = new List<Guid>();
        foreach (var caller in k.Clients)
        for (int i = 0; i < 8; i++)
        {
            var m = Request(); Input(k.Server, caller, m); Permit(caller, m.Id);
            arrivals.Add(m.Id);
        }
        int grants = 0;
        int[] perRound = { 8, 8, 4, 0, 4 };
        for (int i = 0; i < perRound.Length; i++)
        {
            if (i == 4) k.Step(1);
            k.Server.Requests.Router.Update();
            var active = Table(k.Server, "routes").Values.Cast<object>().Where(r => ((PeerConnection)Field(r, "Owner")).Peer == Owner.Peer).ToArray();
            Assert.Equal(perRound[i], active.Length);
            if (i == 0)
            {
                var shares = active.GroupBy(r => (PeerConnection)Field(r, "Caller")).Select(g => g.Count()).Order().ToArray();
                Assert.Equal(new[] { 2, 3, 3 }, shares);
                var first = active.Select(r => ((OwnerWire)Field(r, "Request")).Id).ToHashSet();
                Assert.True(first.SetEquals(new[] { 0, 1, 2, 8, 9, 10, 16, 17 }.Select(i => arrivals[i])));
            }
            foreach (var r in active)
            {
                var m = Request(((OwnerWire)Field(r, "Request")).Id);
                m.Token = (Guid)Field(r, "Token"); m.Op = OwnerOp.Verdict; m.Kind = OwnerAnswerKind.Refused;
                Input(k.Server, Owner, m);
            }
            grants += active.Length;
        }
        Assert.Equal(24, grants);
    }

    [Fact]
    public void OwnerVerdictWaitsForViewToCatchUpBeforeReforward()
    {
        k.OwnerSyncDelay = .6;
        foreach (var c in k.Clients) { k.Link(c, k.Server).Delay = .03; k.Link(k.Server, c).Delay = .03; }
        // The former owner observes relinquishment immediately; replication to its replacement can lag too.
        k.Handoff(body, Caller, Owner); k.Load(Caller, body);
        int runs = 0; Caller.Requests.Handle(Key, _ => { runs++; return OwnerVerdict.Admit(); });
        var answers = new List<OwnerAnswer>();
        var t = k.Server.Requests.Send(Key, body.Key, Array.Empty<byte>(), 5, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 5));
        Assert.Equal(OwnerAnswerKind.Admitted, Assert.Single(answers).Kind);
        Assert.Equal(1, runs);
    }

    [Fact]
    public void EvictingTheOldestListenerDeliversAnEndToThatTicketOnly()
    {
        Caller.Requests.Handle(Key, _ => OwnerVerdict.Admit());
        var local = k.Spawn("local", default, Caller);
        Assert.True(k.RunUntilServerHas(local));
        var ends = new List<OwnerAnswer>(); var ids = new List<Guid>();
        for (int i = 0; i < 65; i++)
        {
            var t = Caller.Requests.Send(Key, local.Key, Array.Empty<byte>(), 3, _ => { }, ends.Add);
            ids.Add(t.Id); k.Step(.06f);
            Assert.False(t.Pending);
        }
        Assert.Equal(64, Table(Caller, "effects").Count);
        Assert.Equal(OwnerAnswerKind.ListenerEnded, Assert.Single(ends).Kind);
        Assert.Equal(ids[0], ends[0].RequestId); Assert.Equal("Untracked", ends[0].Reason);
    }

    [Fact]
    public void RegisteredClaimDoesNotAcceptAnIncorrectChallengeOrSecondEnd()
    {
        OwnerRequest admitted = null;
        Owner.Requests.Handle(Key, r => { admitted = r; return OwnerVerdict.Admit(); });
        var id = Guid.NewGuid(); var token = Guid.NewGuid();
        var offer = Request(id); offer.Token = token; offer.Op = OwnerOp.Offer; Input(Owner, k.Server, offer);
        var exec = Request(id); exec.Op = OwnerOp.Execute; exec.Token = token;
        exec.From = new KitMachine.OwnerWorld(k.Server).Identity(Caller.Peer);
        Input(Owner, k.Server, exec); Assert.Null(admitted);
        exec.Reason = offer.Reason; Input(Owner, k.Server, exec); Assert.NotNull(admitted);
        Owner.Requests.NotifyEnded(admitted, "done"); int messages = k.Trace.Count;
        Owner.Requests.NotifyEnded(admitted, "again"); Assert.Equal(messages, k.Trace.Count);
    }

    [Fact]
    public void KeysHaveIndependentUtf8LimitsOnReceipt()
    {
        foreach (var key in new[] { new Source(new string('a', 513), "x"), new Source("x", new string('a', 513)) })
        {
            var m = Request(); m.Key = key; Assert.Null(OwnerWire.Decode(m.Encode()));
        }
    }
    [Fact]
    public void RepeatedPermitCannotShortenOrReopenARoute()
    {
        var m = Request(); Input(k.Server, Caller, m); Permit(Caller, m.Id);
        var route = Table(k.Server, "routes")[OnlyToken(k.Server)];
        double deadline = (double)Field(route, "Deadline");
        var permit = Request(m.Id); permit.Op = OwnerOp.Permit; permit.Remaining = .001; permit.Token = OnlyToken(k.Server);
        Input(k.Server, Caller, permit); Assert.Equal(deadline, (double)Field(route, "Deadline"));
    }

    [Fact]
    public void ExpiredTicketReturnsNoPermitEvenBeforeUpdate()
    {
        var t = Pending(new());
        var probe = Request(t.Id); probe.Op = OwnerOp.Probe;
        k.Elapsed += 3; int count = k.Trace.Count;
        Input(Caller, k.Server, probe);
        Assert.Equal(count, k.Trace.Count);
    }

    [Fact]
    public void StaleConnectionAndStaleRouterSessionCannotAccumulateEarlyEnds()
    {
        var t = Pending(new(), _ => { });
        var current = Caller.Protocol.Connection(Owner.Peer);
        var m = Request(t.Id); m.Op = OwnerOp.End; m.Token = Guid.NewGuid();
        Caller.Requests.Router.Receive(m, new PeerConnection(current.Peer, current.Generation - 1, current.Scope), false);
        Assert.Empty(t.EarlyEnds);
        k.Relog(Caller, Caller.Peer);
        Input(Caller, Caller, m);
        Assert.Empty(t.EarlyEnds);
    }

    [Fact]
    public void RelinquishingEndsTheClaimImmediatelyAndLeavesALoadedReplica()
    {
        var instance = body.Loaded(Owner);
        var ends = new List<string>();
        var claim = instance.Motion.Claim(Key, (_, _) => default, r => ends.Add(r.ToString()));
        Assert.True(claim.Activate());
        k.Handoff(body, Caller, Owner);
        Assert.Equal("OwnershipLost", Assert.Single(ends));
        Assert.Same(instance, new KitMachine.OwnerWorld(Owner).Loaded(body.Key));
    }

    [Fact]
    public void SweepVisitsRejoinedClientLastAndPeerRemovalCleansOrphans()
    {
        var orphan = k.Spawn("drop", default, null, false);
        k.Load(Owner, orphan);
        k.Relog(Caller);
        Assert.Null(k.Find(orphan.Key)); Assert.Null(orphan.Loaded(Owner));
        var waiting = k.Spawn("body", default, null);
        k.SweepOwnership = true; k.Step(2.01f);
        Assert.Equal(Owner.Peer, waiting.OwnerSeenBy(k.Server));
    }
    [Fact]
    public void DelayedAdmissionCannotBindAnEndListenerToReplacementOwner()
    {
        var old = Caller.Protocol.Connection(Owner.Peer);
        var socket = k.Link(k.Server, Caller);
        bool handled = false;
        Owner.Requests.Handle(Key, _ => { handled = true; socket.QueuedBytes = 9000; return OwnerVerdict.Admit(); });
        var ends = new List<OwnerAnswer>(); var answers = new List<OwnerAnswer>(); var t = Pending(answers, ends.Add);
        Assert.True(k.RunUntil(() => handled, 1));
        k.Step(); // The server now holds the final answer while its socket is busy.
        k.Relog(Owner, Owner.Peer);
        Assert.True(k.RunUntil(() => Caller.Protocol.Connection(Owner.Peer).Peer == Owner.Peer &&
            Caller.Protocol.Connection(Owner.Peer) != old, 1));
        Assert.True(t.Pending);
        socket.QueuedBytes = 0;
        Assert.True(k.RunUntil(() => ends.Count > 0, 1));
        Assert.Equal(OwnerAnswerKind.Admitted, Assert.Single(answers).Kind);
        Assert.Equal(default, answers[0].Connection);
        Assert.Equal("OwnerLeft", Assert.Single(ends).Reason);
        Assert.Equal(OwnerAnswerKind.ListenerEnded, ends[0].Kind);
        Assert.Equal(Owner.Peer, ends[0].OwnerSeen);
    }

    private void Post(KitMachine destination, OwnerWire m, double until)
    {
        var method = typeof(OwnerRouter).GetMethod("Post", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)method.Invoke(k.Server.Requests.Router,
            new object[] { k.Server.Protocol.Connection(destination.Peer), m, until }));
    }

    [Fact]
    public void BusyOutboxReservesCapacityPerConnectionAndReadsItsQueueOncePerUpdate()
    {
        var first = k.Link(k.Server, Owner); var second = k.Link(k.Server, Caller);
        first.QueuedBytes = second.QueuedBytes = 10240;
        double until = new KitMachine.OwnerWorld(k.Server).Now + 2;
        var notices = new List<OwnerWire>();
        for (int i = 0; i < 9; i++)
        {
            var m = Request(); m.Op = OwnerOp.Final; m.Kind = OwnerAnswerKind.RateLimited;
            Post(Owner, m, until); notices.Add(m);
        }
        Assert.Equal(8, Table(k.Server, "outbox").Count);
        for (int i = 0; i < 256; i++)
        {
            var m = Request(); m.Op = OwnerOp.Final; Post(Owner, m, until);
        }
        Assert.Equal(256, Table(k.Server, "outbox").Count);
        var other = Request(); other.Op = OwnerOp.Final; Post(Caller, other, until);
        Assert.Equal(257, Table(k.Server, "outbox").Count);
        int reads1 = first.QueueReads, reads2 = second.QueueReads;
        // An unencodable sentinel proves a full queue never serializes even the first retained frame.
        notices[0].Reason = new string((char)0xd800, 1);
        k.Server.Requests.Router.Update();
        Assert.Equal(reads1 + 1, first.QueueReads);
        Assert.Equal(reads2 + 1, second.QueueReads);
        notices[0].Reason = "";
        second.QueuedBytes = 0;
        k.Server.Requests.Router.Update();
        Assert.Equal(256, Table(k.Server, "outbox").Count);
        Assert.Equal(reads2 + 2, second.QueueReads);
    }

    [Theory]
    [InlineData("Probe")]
    [InlineData("Offer")]
    [InlineData("Execute")]
    public void RetriedControlFramesCarryOnlyTimeStillAvailableAtTransmission(string op)
    {
        var socket = k.Link(k.Server, Caller); socket.QueuedBytes = 10240;
        var start = Request(); Input(k.Server, Caller, start);
        var m = Request(start.Id); m.Token = OnlyToken(k.Server); m.Op = Enum.Parse<OwnerOp>(op);
        double until = new KitMachine.OwnerWorld(k.Server).Now + 2;
        Post(Caller, m, until);
        k.Step(1.5f);
        Assert.Equal(2, m.Remaining);
        socket.QueuedBytes = 0;
        int traceStart = k.Trace.Count;
        k.Server.Requests.Router.Update();
        Assert.Empty(Table(k.Server, "outbox"));
        var messages = k.Trace.Skip(traceStart).Where(e => e.Kind == "send" && e.To == Caller.Peer)
            .Select(e => Convert.FromBase64String(e.Data))
            .Select(frame => OwnerWire.Decode(frame.AsSpan(11 + BitConverter.ToUInt16(frame, 9)).ToArray()));
        var sent = Assert.Single(messages, sent => sent?.Id == m.Id && sent.Op == m.Op);
        Assert.Equal(.5, sent.Remaining, 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortDeadlineRetriesAtOneThirdAndAnObservedHandoffWakesTheRouteSooner(bool handoff)
    {
        var m = Request(); m.Remaining = .3;
        Input(k.Server, Caller, m); Permit(Caller, m.Id);
        k.Server.Requests.Router.Update();
        var route = Table(k.Server, "routes")[OnlyToken(k.Server)];
        var changed = Request(m.Id); changed.Op = OwnerOp.Verdict; changed.Token = OnlyToken(k.Server);
        changed.Kind = OwnerAnswerKind.OwnerChanged; Input(k.Server, Owner, changed);
        var next = k.Clients[2];
        k.Elapsed += .09;
        if (handoff) k.Handoff(body, next, k.Server);
        k.Server.Requests.Router.Update();
        Assert.Equal(handoff ? 2 : 1, Field(route, "Attempts"));
        k.Elapsed += .02;
        k.Server.Requests.Router.Update();
        Assert.Equal(2, Field(route, "Attempts"));
        Assert.Equal((handoff ? next : Owner).Peer, ((PeerConnection)Field(route, "Owner")).Peer);
    }

    [Fact]
    public void OwnerAlreadyAbsentFromServerLinksAnswersOwnerLeft()
    {
        k.Disconnect(Owner);
        var answers = new List<OwnerAnswer>();
        var t = k.Server.Requests.Send(Key, body.Key, Array.Empty<byte>(), 2, answers.Add);
        Assert.True(k.RunUntil(() => !t.Pending, .3f));
        Assert.Equal(OwnerAnswerKind.OwnerLeft, Assert.Single(answers).Kind);
        Assert.Equal(Owner.Peer, answers[0].OwnerSeen);
        Assert.Equal(default, answers[0].Connection);
    }

    [Fact]
    public void ServerRefusalReachesThePendingCallerWhenArrivalsFillItsBudget()
    {
        for (int i = 0; i < 8; i++) Input(k.Server, Caller, Request());
        var answers = new List<OwnerAnswer>();
        var t = Pending(answers);
        Assert.True(k.RunUntil(() => !t.Pending, .5f));
        Assert.Equal(OwnerAnswerKind.RateLimited, Assert.Single(answers).Kind);
        Assert.Equal(default, answers[0].Connection);
    }

    [Fact]
    public void InvalidSubmissionDefersEvenItsOwnRefusal()
    {
        var answers = new List<OwnerAnswer>();
        var t = Caller.Requests.Send(Key, default, Array.Empty<byte>(), 2, answers.Add);
        Assert.True(t.Pending); Assert.Empty(answers);
        k.Step();
        Assert.False(t.Pending); Assert.Equal(OwnerAnswerKind.Unavailable, Assert.Single(answers).Kind);
    }

    [Fact]
    public void LocalDispatchWaitsForFirstUsableSnapshot()
    {
        var fresh = new NetKit(1); var c = fresh.Clients[0];
        c.PlatformUser = new string('a', 2049);
        for (int i = 0; i < 10; i++) fresh.Step();
        var o = fresh.Spawn("owned", default, c);
        Assert.True(fresh.RunUntilServerHas(o));
        var identities = new List<PeerIdentity>();
        c.Requests.Handle(Key, r => { identities.Add(r.From); return OwnerVerdict.Admit(); });
        var t = c.Requests.Send(Key, o.Key, Array.Empty<byte>(), 3, _ => { });
        fresh.Step(.2f);
        Assert.True(t.Pending); Assert.Empty(identities);
        c.PlatformUser = "account";
        Assert.True(fresh.RunUntil(() => !t.Pending, 2));
        Assert.Equal("account", Assert.Single(identities).PlatformUser);
    }

    [Fact]
    public void LocalDispatchKeepsNewestSnapshotAndAcknowledgedCharactersCanChange()
    {
        var local = k.Spawn("owned", default, Caller);
        Assert.True(k.RunUntilServerHas(local));
        var identities = new List<PeerIdentity>();
        Caller.Requests.Handle(Key, r => { identities.Add(r.From); return OwnerVerdict.Admit(); });
        long first = Caller.ReportedPlayerId;
        // The server republishes a changed identity to its client at most once a second.
        Assert.True(k.RunUntilServerHasCharacter(Caller));
        k.RunUntil(() => false, 1.1f);
        void Submit()
        {
            var t = Caller.Requests.Send(Key, local.Key, Array.Empty<byte>(), 2, _ => { });
            Assert.True(k.RunUntil(() => !t.Pending, .2f));
        }
        Submit();
        Assert.Equal(first, identities[0].ReportedPlayerId);
        Caller.ReportedPlayerId = first + 1;
        k.Step(1); k.Step(); k.Step();
        Submit();
        Assert.Equal(first + 1, identities[1].ReportedPlayerId);
        var older = Request(); older.Op = OwnerOp.Identity; older.From = identities[0]; older.Seen = 1;
        Input(Caller, k.Server, older);
        Submit();
        Assert.Equal(identities[1], identities[2]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalHostIdentityAndEffectEndingCarryTheAnsweringHandle(bool remote)
    {
        k.DedicatedServer = false;
        var target = remote ? Owner : k.Server;
        if (!remote) { k.Handoff(body, k.Server, k.Server); k.Load(k.Server, body); }
        OwnerRequest received = null;
        target.Requests.Handle(Key, r => { received = r; return OwnerVerdict.Admit(); });
        var finals = new List<OwnerAnswer>(); var ends = new List<OwnerAnswer>();
        var t = k.Server.Requests.Send(Key, body.Key, Array.Empty<byte>(), 2, finals.Add, ends.Add);
        Assert.True(k.RunUntil(() => !t.Pending, 1));
        Assert.Equal(k.Server.ReportedPlayerId, received.From.ReportedPlayerId);
        Assert.Equal(k.Server.ReportedCharacter, received.From.ReportedCharacter);
        var connection = k.Server.Protocol.Connection(target.Peer);
        Assert.Equal(connection, Assert.Single(finals).Connection);
        target.Requests.NotifyEnded(received, "OwnerLeft");
        Assert.True(k.RunUntil(() => ends.Count == 1, .5f));
        Assert.Equal(OwnerAnswerKind.Ended, ends[0].Kind);
        Assert.Equal(connection, ends[0].Connection);
        Assert.Equal("OwnerLeft", ends[0].Reason);
    }

    [Fact]
    public void ClientSeesTheConnectionThatCheckedTheBodyEvenWhenItReportsAnotherOwner()
    {
        var answers = new List<OwnerAnswer>(); var t = Pending(answers);
        Assert.True(k.RunUntil(() => Table(k.Server, "routes").Values.Cast<object>()
            .Any(r => ((PeerConnection)Field(r, "Owner")).Peer == Owner.Peer), 1));
        for (int i = 0; i < 3; i++)
        {
            var verdict = Request(t.Id); verdict.Op = OwnerOp.Verdict; verdict.Token = OnlyToken(k.Server);
            verdict.Kind = OwnerAnswerKind.OwnerChanged; verdict.Seen = Caller.Peer;
            Input(k.Server, Owner, verdict);
            if (i < 2) { k.Elapsed += .51; k.Server.Requests.Router.Update(); }
        }
        Assert.True(k.RunUntil(() => !t.Pending, .5f));
        Assert.Equal(OwnerAnswerKind.OwnerChanged, Assert.Single(answers).Kind);
        Assert.Equal(Caller.Peer, answers[0].OwnerSeen);
        Assert.Equal(Caller.Protocol.Connection(Owner.Peer), answers[0].Connection);
    }

    [Fact]
    public void ServerFindingNoOwnerReturnsAnEmptyAnsweringConnection()
    {
        k.Handoff(body, null, k.Server);
        var answers = new List<OwnerAnswer>();
        var t = Pending(answers);
        Assert.True(k.RunUntil(() => !t.Pending, .5f));
        Assert.Equal(OwnerAnswerKind.OwnerChanged, Assert.Single(answers).Kind);
        Assert.Equal(0, answers[0].OwnerSeen);
        Assert.Equal(default, answers[0].Connection);
    }
}
