using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    private static readonly Source GateOwner = new("fixture", "gate");
    private static IDisposable Gate(KitInstance body, Func<bool> veto) =>
        body.Motion.Subject.Gate(GateOwner, new[] { Source }, _ => veto() ? "busy" : null);

    [Fact]
    public void WithoutThePauseAReservationLeavesTheCreatureToItsAi()
    {
        var s = new Setup(stationary: true);
        bool? suppressed = null;
        s.Paying = () => suppressed = s.Body.Loaded(s.Owner).Motion.SuppressesAi;
        s.Start();
        Assert.False(suppressed);
        Assert.Equal(0, s.Body.Loaded(s.Owner).Motion.LocomotionStops);
        Assert.Equal(0, s.Body.Loaded(s.Owner).Motion.SpinStops);
    }

    [Fact]
    public void ThePauseIsTakenBeforePaymentAndKeptWhileTheHoldRuns()
    {
        var s = new Setup(stationary: true, pause: true);
        var body = s.Body.Loaded(s.Owner).Motion;
        bool? suppressed = null; int stops = -1, writes = -1;
        s.Paying = () => { suppressed = body.SuppressesAi; stops = body.LocomotionStops; writes = body.Writes; };
        var t = s.Start();
        Assert.Equal((true, 1, 0), (suppressed, stops, writes));
        s.Kit.RunUntil(() => false, 1);
        Assert.True(body.SuppressesAi);
        Assert.True(body.Writes > 0);
        Assert.True(s.PayerScope.Release(t.Id));
        Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 1));
        Assert.True(s.Kit.RunUntil(() => !body.SuppressesAi, .5f));
    }

    [Fact]
    public void APauseThatCannotBeTakenIsANamedRefusalBeforePayment()
    {
        var s = new Setup(stationary: true, pause: true);
        bool veto = false;
        using var gate = Gate(s.Body.Loaded(s.Owner), () => veto);
        s.O.Prepared = _ => veto = true;
        var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 3));
        var outcome = Assert.Single(s.Results);
        Assert.Equal((HoldOutcomeKind.Aborted, HoldOutcome.PauseRefused), (outcome.Kind, outcome.Reason));
        Assert.Equal((0, 0), (s.Debits, s.Refunds));
        Assert.Equal(0, s.Body.Loaded(s.Owner).Motion.Writes);
        Assert.False(s.Body.Loaded(s.Owner).Motion.SuppressesAi);
        s.O.Prepared = null;
        veto = false;
        s.O.Allow = false;
        s.Results.Clear();
        var refused = s.Request();
        Assert.True(s.Kit.RunUntil(() => !refused.Pending, 3));
        Assert.Equal("Unavailable", Assert.Single(s.Results).Reason);
    }

    [Fact]
    public void AConsumerRefusalWithTheReservedTextIsRewritten()
    {
        var s = new Setup(stationary: true, pause: true);
        var rules = new ReservedTextRules();
        var kit = new NetKit(2);
        var owner = kit.Clients[0]; var payer = kit.Clients[1];
        kit.Server.Holds.Register(Source, rules);
        owner.Holds.Register(Source, rules);
        var scope = payer.Holds.Register(Source, rules);
        var body = kit.Spawn("body", default, owner);
        Assert.True(kit.RunUntilServerHas(body));
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && payer.Ready.Count > 0, 2));
        var outcomes = new List<HoldOutcome>();
        scope.Request(body.Key, new byte[] { 1 }, 5, () => true, _ => { }, outcomes.Add);
        Assert.True(kit.RunUntil(() => outcomes.Count == 1, 3));
        Assert.Equal((HoldOutcomeKind.Aborted, "Preparation refused"), (outcomes[0].Kind, outcomes[0].Reason));
    }

    private sealed class ReservedTextRules : BodyHoldRules
    {
        public override string ServerAdmit(HoldRequest r) => null;
        public override HoldPrepare OwnerPrepare(HoldRequest r, object body) => HoldPrepare.Refuse(HoldOutcome.PauseRefused);
        public override bool OwnerRestore(HoldSnapshot snapshot, object body) => true;
        public override System.Numerics.Vector3 Step(Volund.Bodies.BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) => default;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APauseLostBetweenPrepareAndPaymentIsTakenAgainOrRefunded(bool available)
    {
        var s = new Setup(stationary: true, pause: true);
        var reports = new List<HoldEnding>();
        s.ServerScope.OperationEnded += reports.Add;
        var old = s.Body.Loaded(s.Owner).Motion;
        var toPayer = s.Kit.Link(s.Kit.Server, s.Payer);
        toPayer.Hold();
        var t = s.Request();
        Assert.True(s.Kit.RunUntil(() => old.SuppressesAi, 2));
        s.Kit.Unload(s.Owner, s.Body);
        s.Kit.Load(s.Owner, s.Body);
        var rebuilt = s.Body.Loaded(s.Owner).Motion;
        bool veto = false;
        using var gate = Gate(s.Body.Loaded(s.Owner), () => veto);
        if (!available) s.O.Restoring = _ => veto = true;
        toPayer.Release();
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 4));
        s.Kit.RunUntil(() => false, 1);
        Assert.Equal(0, old.Writes);
        Assert.False(old.SuppressesAi);
        Assert.Equal(1, s.Debits);
        if (available)
        {
            Assert.Empty(reports);
            Assert.Equal(new[] { HoldOutcomeKind.Committed }, s.Outcomes);
            Assert.Equal(0, s.Refunds);
            Assert.True(rebuilt.Writes > 0);
            Assert.True(rebuilt.SuppressesAi);
            Assert.Equal(1, rebuilt.LocomotionStops);
        }
        else
        {
            var outcome = Assert.Single(s.Results);
            Assert.Equal((HoldOutcomeKind.Aborted, HoldOutcome.PauseRefused), (outcome.Kind, outcome.Reason));
            AssertEnding(reports, t, HoldOutcome.PauseRefused, true, true);
            Assert.Equal(1, s.Refunds);
            Assert.Equal(0, rebuilt.Writes);
            Assert.False(rebuilt.SuppressesAi);
        }
    }

    [Theory]
    [InlineData("release")]
    [InlineData("deadline")]
    [InlineData("restore refused")]
    [InlineData("service stop")]
    [InlineData("owner leaves")]
    [InlineData("handoff")]
    [InlineData("rebuild")]
    public void EveryEndingReleasesThePause(string ending)
    {
        var s = new Setup(stationary: true, pause: true);
        var t = ending == "deadline" ? StartFor(s, 1) : s.Start();
        var first = s.Body.Loaded(s.Owner);
        Assert.True(s.Kit.RunUntil(() => first.Motion.Writes > 0, 1));
        Assert.True(first.Motion.SuppressesAi);
        switch (ending)
        {
            case "release": Assert.True(s.PayerScope.Release(t.Id)); break;
            case "deadline": break;
            case "restore refused":
                s.P.Allow = false;
                s.Kit.Load(s.Payer, s.Body);
                s.Kit.Handoff(s.Body, s.Payer, s.Owner);
                break;
            case "service stop": s.OwnerScope.Dispose(); break;
            case "owner leaves": s.Kit.Disconnect(s.Owner); break;
            case "handoff":
                s.Kit.Load(s.Payer, s.Body);
                s.Kit.Handoff(s.Body, s.Payer, s.Owner);
                break;
            case "rebuild":
                s.Kit.Unload(s.Owner, s.Body);
                s.Kit.Load(s.Owner, s.Body);
                break;
        }
        bool moved = ending is "handoff" or "rebuild";
        var successor = ending == "handoff" ? s.Body.Loaded(s.Payer) : ending == "rebuild" ? s.Body.Loaded(s.Owner) : null;
        if (moved)
        {
            Assert.True(s.Kit.RunUntil(() => successor.Motion.Writes > 0, 2));
            Assert.True(successor.Motion.SuppressesAi);
            Assert.Equal(1, successor.Motion.LocomotionStops);
            Assert.True(s.PayerScope.Release(t.Id));
        }
        Assert.True(s.Kit.RunUntil(() => !first.Motion.SuppressesAi && (successor == null || !successor.Motion.SuppressesAi), 4),
            $"{ending}: first {first.Motion.SuppressesAi}, successor {successor?.Motion.SuppressesAi}");
        if (ending is not ("owner leaves" or "service stop")) Assert.True(s.Kit.RunUntil(() => s.Outcomes.Contains(HoldOutcomeKind.Ended), 4));
        foreach (var machine in new[] { s.Owner, s.Payer })
            if (s.Body.Loaded(machine) is { } instance) Assert.False(instance.Motion.SuppressesAi);
    }

    private static HoldTicket StartFor(Setup s, double seconds)
    {
        var ticket = s.Request(seconds);
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 3));
        Assert.Equal(new[] { HoldOutcomeKind.Committed }, s.Outcomes);
        return ticket;
    }

    [Fact]
    public void OverflowLeavesNoBodyPaused()
    {
        var group = new Population(HoldDispatch.OwnerLimit + 3, true, pause: true);
        Assert.All(group.Outcomes, o => Assert.Equal(HoldOutcomeKind.Committed, o.Result.Kind));
        foreach (var body in group.Bodies)
        {
            group.Kit.Handoff(body, group.Destination);
            group.Kit.Load(group.Destination, body);
        }
        Assert.True(group.Kit.RunUntil(() => group.Outcomes.Count(o => o.Result.Kind == HoldOutcomeKind.Ended) == 3, 8));
        foreach (var body in group.Bodies.Skip(HoldDispatch.OwnerLimit))
            foreach (var machine in group.Kit.Clients)
                if (body.Loaded(machine) is { } instance) Assert.False(instance.Motion.SuppressesAi);
        Assert.All(group.Bodies.Take(HoldDispatch.OwnerLimit), b => Assert.True(b.Loaded(group.Destination).Motion.SuppressesAi));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuppressSpinWhileDrivenStopsSpinOnEveryAppliedCommand(bool stopSpin)
    {
        var s = new Setup(stopSpin: stopSpin);
        s.Start();
        var body = s.Body.Loaded(s.Owner).Motion;
        Assert.True(s.Kit.RunUntil(() => body.Writes > 10, 1));
        Assert.Equal(stopSpin ? body.Writes : 0, body.SpinStops);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BothHoldSettingsRespectTheBodysCapabilities(bool loose)
    {
        var s = new Setup(pause: true, stopSpin: true, bodyKind: loose ? BodyKit.Kind.Loose : BodyKit.Kind.Creature);
        var body = s.Body.Loaded(s.Owner).Motion;
        s.Start();
        Assert.True(s.Kit.RunUntil(() => body.Writes > 10, 1));
        if (!loose) Assert.True(body.SuppressesAi);
        Assert.Equal(loose ? 0 : 1, body.LocomotionStops);
        Assert.Equal(loose ? body.Writes : 0, body.SpinStops);
        Assert.True(s.Body.PositionSeenBy(s.Owner)?.X > 0);
    }

    [Fact]
    public void NeitherSettingChangesAFrameOrTheNote()
    {
        (string[] Frames, byte[] Note) Run(bool on)
        {
            var s = new Setup(stationary: true, pause: on, stopSpin: on);
            var t = s.Start();
            s.Kit.RunUntil(() => false, 1.5f);
            var note = s.Body.DataSeenBy(s.Owner, HoldNote.Name);
            s.PayerScope.Release(t.Id);
            s.Kit.RunUntil(() => false, 1);
            return (s.Kit.Trace.Where(e => e.Kind == "send").Select(e => $"{e.Time:F3} {e.From}>{e.To} {e.Data}").ToArray(), note);
        }
        var off = Run(false);
        var on = Run(true);
        Assert.Equal(HoldNote.Size, on.Note.Length);
        Assert.Equal(off.Note, on.Note);
        Assert.Equal(off.Frames, on.Frames);
    }

    [Fact]
    public void AServerAdmitRefusalWithTheReservedTextIsRewritten()
    {
        var s = new Setup(admitRefusal: HoldOutcome.PauseRefused);
        var reports = new List<HoldEnding>();
        s.ServerScope.OperationEnded += reports.Add;
        var ticket = s.Request();
        Assert.True(s.Kit.RunUntil(() => !ticket.Pending, 4));
        var outcome = Assert.Single(s.Results);
        Assert.Equal((HoldOutcomeKind.Aborted, "Ineligible"), (outcome.Kind, outcome.Reason));
        Assert.Equal(0, s.Debits);
        Assert.Equal("Ineligible", Assert.Single(reports).Reason);
    }
}
