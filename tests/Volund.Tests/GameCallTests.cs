using System.Reflection;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Check;
using Volund.Checking;
using Volund.Control;
using Volund.Registry.Dependencies;

namespace Volund.Tests;

[Collection(SerialState.Name)]
public class GameCallTests : IDisposable
{
    private static readonly string[] Services = Registry.Catalog.Main.Services.Select(s => s.Id).ToArray();
    private readonly List<string> _log = new();
    private readonly CallbackGuard _guard = new(_ => { });
    private readonly DamageDeliveries<object, object> _deliveries = new();
    private readonly DamageRules _rules;
    private readonly object _victim = new(), _hit = new();
    private readonly List<string> _payers = new();
    private float _health = 100;
    private Func<object, bool> _ready = _ => true;
    private Action _beforeFinalRules;

    public GameCallTests()
    {
        ServiceStates.Reset(Services);
        ServiceStates.Publish(Services.Select(s => new ServiceStatus(s, ServiceState.Available, null, "")));
        ServiceStates.Warn = _log.Add;
        GameCalls.Warnings = new RepeatedWarnings(ServiceStates.WarnSafely, () => 0);
        _rules = new DamageRules(_guard, _log.Add);
    }

    public void Dispose()
    {
        ServiceStates.Warn = null;
        ServiceStates.Reset(Services);
    }

    private static bool StaysOn => Services.All(s => Api.GetState(s) == ServiceState.Available);

    /// <summary>The game's ApplyDamage with Volund's steps in it, as the hooks run them.</summary>
    private void ApplyDamage(object hit, Action beforeWrite, Action afterWrite, Action afterRecord)
    {
        var delivery = _deliveries.Next(_victim, hit);
        if (!delivery.BeginApply()) return;
        try
        {
            float fall = ServiceGate.Run(ServiceNames.Health, "applying fall protection before shields", () =>
                Stage(DamageStage.FallBeforeShields, 10, delivery, null), 10);
            float amount = HealthBoundary.Final(fall, () => Stage(DamageStage.Final, fall, delivery, _beforeFinalRules));
            beforeWrite?.Invoke();
            _health -= amount;
            afterWrite?.Invoke();
            delivery.Applied = true;
            afterRecord?.Invoke();
        }
        finally { delivery.Settle(_guard, _log.Add); }
    }

    private float Stage(DamageStage stage, float amount, DamageDelivery delivery, Action beforeRules)
    {
        delivery.BeginStage();
        try
        {
            beforeRules?.Invoke();
            return _rules.Run(stage, new DamageCause(_victim, null, "Hit", 0, false), amount, _ready, delivery);
        }
        catch
        {
            delivery.LoseStage();
            throw;
        }
    }

    private static void ThroughTheRouter(Action call)
    {
        try { call(); }
        catch (Exception e) { throw new TargetInvocationException(e); }
    }

    private bool TryHit(object hit, bool routed, Action beforeWrite = null, Action afterWrite = null, Action afterRecord = null) =>
        ServiceGate.Run(ServiceNames.Health, "submitting owned damage", () => HealthBoundary.Submit(_deliveries, _victim, hit, "Character.Damage", () =>
        {
            if (routed) ThroughTheRouter(() => ApplyDamage(new object(), beforeWrite, afterWrite, afterRecord));
            else ApplyDamage(hit, beforeWrite, afterWrite, afterRecord);
        }), false);

    private void PayHalf() => _rules.Add(new Source("test", "half"), DamageStage.Final, (_, damage) =>
        DamageChange.Paid(damage / 2, () => true, applied => _payers.Add(applied ? "applied" : "not applied")));

    private static Action Throws => () => throw new InvalidOperationException("other mod");
    private static Action MissingElsewhere => () => throw new DependencyUnavailableException(Registry.Catalog.Main.Find("body.peers"), "missing");

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AThrowInTheGamesCallCostsThatHitAndTheNextIsRuled(bool routed, bool afterWrite)
    {
        PayHalf();
        Assert.False(TryHit(_hit, routed, afterWrite ? null : Throws, afterWrite ? Throws : null));
        Assert.True(StaysOn);
        Assert.Equal(afterWrite ? 95 : 100, _health);
        Assert.Equal(new[] { "not applied" }, _payers);
        string line = Assert.Single(_log);
        Assert.Contains("Character.Damage", line);
        Assert.Contains("InvalidOperationException: other mod", line);
        Assert.Contains("the service stays on", line);

        Assert.True(TryHit(_hit, routed));
        Assert.Equal(afterWrite ? 90 : 95, _health);
        Assert.Equal(new[] { "not applied", "applied" }, _payers);
        Assert.Single(_log);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void APaymentWhoseReductionTheGateDropsIsNotAppliedAndAnEarlierStagesIs(int finalPayers)
    {
        int debits = 0;
        void Pay(DamageStage stage, string name) => _rules.Add(new Source("test", name), stage, (_, damage) =>
            DamageChange.Paid(damage / 2, () => { debits++; return true; }, applied => _payers.Add(name + (applied ? " applied" : " not applied"))));
        Pay(DamageStage.FallBeforeShields, "fall");
        for (int i = 1; i <= finalPayers; i++) Pay(DamageStage.Final, "final " + i);
        _ready = _ => debits <= finalPayers ? true : throw new InvalidOperationException("other mod");

        Assert.True(TryHit(_hit, routed: false));
        Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Health));
        Assert.Equal(1 + finalPayers, debits);
        Assert.Equal(95, _health);
        Assert.Equal(new[] { "fall applied" }.Concat(Enumerable.Range(1, finalPayers).Select(i => $"final {i} not applied")), _payers);
    }

    [Fact]
    public void AStageThatBreaksOffBeforeItsRulesLeavesAnEarlierStagesPayment()
    {
        _rules.Add(new Source("test", "fall"), DamageStage.FallBeforeShields, (_, damage) =>
            DamageChange.Paid(damage / 2, () => true, applied => _payers.Add(applied ? "applied" : "not applied")));
        _beforeFinalRules = Throws;
        Assert.True(TryHit(_hit, routed: false));
        Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Health));
        Assert.Equal(95, _health);
        Assert.Equal(new[] { "applied" }, _payers);
    }

    [Fact]
    public void EveryStageThatBreaksOffLosesItsPayments()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var health = dll.GetType("Volund.Health");
        var stages = health.NestedTypes.SelectMany(t => t.Methods).Concat(health.Methods).Where(m => m.HasBody && m.Body.Instructions.Any(i =>
            i.Operand is MethodReference { DeclaringType.Name: "DamageRules", Name: "Run" or "RunSplitTotal" })).ToList();
        var paying = stages.Where(m => !m.Name.Contains("Early")).ToList();
        Assert.Equal((4, 3), (stages.Count, paying.Count));
        Assert.All(paying, m =>
        {
            var handler = Assert.Single(m.Body.ExceptionHandlers, h => h.HandlerType == ExceptionHandlerType.Catch);
            var code = m.Body.Instructions;
            int run = code.ToList().FindIndex(i => i.Operand is MethodReference { DeclaringType.Name: "DamageRules", Name: "Run" or "RunSplitTotal" });
            Assert.InRange(run, code.IndexOf(handler.TryStart), code.IndexOf(handler.TryEnd));
            int marked = code.ToList().FindIndex(i => i.Operand is MethodReference { Name: "BeginStage" });
            Assert.InRange(marked, 0, code.IndexOf(handler.TryStart) - 1);
            var caught = code.Skip(code.IndexOf(handler.HandlerStart)).TakeWhile(i => i != handler.HandlerEnd).ToList();
            Assert.Contains(caught, i => i.Operand is MethodReference { Name: "LoseStage" });
            Assert.Contains(caught, i => i.OpCode == OpCodes.Rethrow);
        });
    }

    [Fact]
    public void ALandedHitSentAgainLandsAgainAndEachPaymentIsAnswered()
    {
        PayHalf();
        Assert.True(TryHit(_hit, routed: false));
        Assert.False(TryHit(_hit, routed: false, beforeWrite: Throws));
        Assert.True(TryHit(_hit, routed: false));
        Assert.Equal(90, _health);
        Assert.Equal(new[] { "applied", "not applied", "applied" }, _payers);
        Assert.True(StaysOn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AThrowLaterInTheHitSettlesItsPaymentAsApplied(bool routed)
    {
        PayHalf();
        Assert.False(TryHit(_hit, routed, afterRecord: Throws));
        Assert.True(StaysOn);
        Assert.Equal(95, _health);
        Assert.Equal(new[] { "applied" }, _payers);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 20)]
    public void AHealCutShortAnswersWhatWasGained(bool afterWrite, float expected)
    {
        float Heal(Action beforeWrite, Action afterWrite) => ServiceGate.Run(ServiceNames.Health, "healing an owned character", () =>
        {
            float before = _health;
            GameCalls.Try(ServiceNames.Health, "Character.Heal", () => { beforeWrite?.Invoke(); _health += 20; afterWrite?.Invoke(); });
            return _health - before;
        }, 0f);
        _health = 50;
        Assert.Equal(expected, Heal(afterWrite ? null : Throws, afterWrite ? Throws : null));
        Assert.True(StaysOn);
        Assert.Equal(20, Heal(null, null));
        Assert.Contains("the service stays on", Assert.Single(_log));
    }

    [Fact]
    public void AHealsGainIsReadWhoeverOwnsTheTargetByThen()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var heal = Assert.Single(ForgivingCalls(dll), c => c.Method.Name.Contains("TryHeal"));
        var after = heal.Method.Body.Instructions.SkipWhile(i => i != heal.Call).Skip(1).Select(i => i.Operand)
            .OfType<MethodReference>().Select(m => m.Name).ToList();
        Assert.Contains("Present", after);
        Assert.DoesNotContain("Owned", after);
        Assert.DoesNotContain("Ready", after);
        Assert.DoesNotContain(dll.GetType("Volund.Health").Methods.Single(m => m.Name == "Present").Body.Instructions,
            i => i.Operand is FieldReference { Name: "Owner" });
    }

    [Fact]
    public void ACallThatThrowsEveryTimeIsWrittenOnceUntilItsCountIsDue()
    {
        double now = 0;
        GameCalls.Warnings = new RepeatedWarnings(ServiceStates.WarnSafely, () => now);
        for (int i = 0; i < 4; i++) Assert.False(TryHit(_hit, routed: false, beforeWrite: Throws));
        Assert.True(StaysOn);
        Assert.Contains("InvalidOperationException: other mod", Assert.Single(_log));
        now = RepeatedWarnings.Seconds;
        GameCalls.Warnings.WriteDue();
        Assert.Contains("Character.Damage threw 3 more times, the last time InvalidOperationException: other mod", _log[1]);
        Assert.Contains("the service stays on", _log[1]);
    }

    [Fact]
    public void AFaultOfAGatedStepTurnsHealthOffAndTheHitGoesOn()
    {
        _rules.Add(new Source("test", "rule"), DamageStage.Final, (_, _) => DamageChange.Replace(1));
        Assert.True(TryHit(_hit, routed: false, beforeWrite: () =>
            ServiceGate.TryRun(ServiceNames.Health, "a step", () => throw new InvalidOperationException("Volund's own"))));
        Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Health));
        Assert.Equal(99, _health);
        Assert.DoesNotContain(_log, l => l.Contains("stays on"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMissingMemberInTheGamesCallTurnsHealthOffAndIsNamed(bool wrapped)
    {
        Action missing = () => throw new DependencyUnavailableException(HealthDependencies.MaxHp, "missing");
        Assert.False(TryHit(_hit, routed: wrapped, beforeWrite: missing));
        Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Health));
        Assert.Equal(HealthDependencies.MaxHp.Id, Assert.Single(Api.GetStatus(ServiceNames.Health).Failures).EntryId);
        Assert.DoesNotContain(_log, l => l.Contains("stays on"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMissingMemberOfAnotherServiceCostsTheHitAndHealthStaysOn(bool wrapped)
    {
        Assert.False(TryHit(_hit, routed: wrapped, beforeWrite: MissingElsewhere));
        Assert.True(StaysOn);
        Assert.Contains("body.peers", Assert.Single(_log));
        Assert.Contains("the service stays on", _log[0]);
        Assert.True(TryHit(_hit, routed: false));
    }

    [Fact]
    public void EveryForgivenCallNamesTheServiceItRunsFor()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var calls = dll.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody && m.DeclaringType.FullName != "Volund.GameCalls")
            .SelectMany(m => m.Body.Instructions.Select(i => (Method: m, Call: i)))
            .Where(c => c.Call.Operand is MethodReference { DeclaringType.FullName: "Volund.GameCalls", Name: "Try" or "Forgive" }).ToList();
        Assert.Equal(5, calls.Count);
        Assert.All(calls, c =>
        {
            string outer = c.Method.DeclaringType.FullName;
            string named = (string)c.Method.Body.Instructions.TakeWhile(i => i != c.Call).Last(i => Services.Contains(i.Operand as string)).Operand;
            Assert.Equal(outer.StartsWith("Volund.Item", StringComparison.Ordinal) ? ServiceNames.Items : ServiceNames.Health, named);
        });
    }

    [Fact]
    public void AFailedSecondSubmissionInsideAHitLeavesTheHitBegun()
    {
        var delivery = _deliveries.Get(_victim, _hit);
        Assert.True(TryHit(_hit, routed: false, beforeWrite: () =>
        {
            Assert.False(HealthBoundary.Submit(_deliveries, _victim, _hit, "Character.Damage", Throws));
            Assert.Same(delivery, _deliveries.Get(_victim, _hit));
        }));
        Assert.True(delivery.Applied);
    }

    [Theory]
    [InlineData("", "applied")]
    [InlineData("off", "applied")]
    [InlineData("check throws", "applied")]
    [InlineData("lost", "not applied")]
    [InlineData("hit throws", "not applied")]
    public void AStatusPaymentIsAppliedWhereverTheGameGoesOnToTheEffects(string happens, string answer)
    {
        _rules.Add(new Source("test", "status"), DamageStage.BeforeStatusDamage, (_, damage) =>
            DamageChange.Paid(damage / 2, () => true, applied => _payers.Add(applied ? "applied" : "not applied")));
        bool effects = false;
        void Receive()
        {
            var outer = _deliveries.BeginRouted(_victim, _hit);
            bool threw = true;
            try
            {
                var delivery = _deliveries.Next(_victim, _hit);
                _rules.RunSplitTotal(new DamageCause(_victim, null, "Hit", 0, false), new DamageSplit(40, 0, 0), _ => true,
                    delivery.SplitPayment ??= new DamageDelivery(), delivery);
                ApplyDamage(_hit, happens == "hit throws" ? Throws : null, () =>
                {
                    if (happens == "off") ServiceStates.Fault(ServiceNames.Health, "a step", new InvalidOperationException("Volund's own"));
                }, null);
                effects = HealthBoundary.ContinueRouted(_deliveries, _victim, _hit, _ =>
                    happens == "check throws" ? throw new InvalidOperationException("Volund's own") : happens != "lost");
                threw = false;
            }
            finally { _deliveries.EndRouted(_victim, _hit, outer, threw, _guard, _log.Add); }
        }
        if (happens == "hit throws") Assert.Throws<InvalidOperationException>(Receive);
        else Receive();
        Assert.Equal(answer == "applied", effects);
        Assert.Equal(new[] { answer }, _payers);
        Assert.Equal(happens is "off" or "check throws" ? ServiceState.Disabled : ServiceState.Available, Api.GetState(ServiceNames.Health));
    }

    [Fact]
    public void TheRoutedCheckpointIsTheSharedOne()
    {
        using var dll = CallbackDisciplineTests.Volund();
        Assert.Contains(dll.GetType("Volund.Health").Methods.Single(m => m.Name == "ContinueRouted").Body.Instructions,
            i => i.Operand is MethodReference { Name: "ContinueRouted", DeclaringType.Name: "HealthBoundary" });
    }

    [Theory]
    [InlineData("health.tick.wet")]
    [InlineData("health.tomb")]
    public void APartWhoseCodeDoesNotMatchIsNamedOnceAndHealthGoesOn(string id)
    {
        var part = (Registry.MethodDependency)Registry.Catalog.Main.Find(id);
        var target = id == "health.tomb" ? HealthDependencies.SetupTomb : HealthDependencies.Damage;
        List<Instruction> Rewrite(MethodReference wrapped)
        {
            using var view = new CecilView(RegistryTests.Managed);
            var code = Assert.IsType<MethodDefinition>(EntryChecker.Check(part, view, CheckMode.Offline).Native).Body.Instructions.ToList();
            var native = Assert.IsType<MethodDefinition>(EntryChecker.Check(target, view, CheckMode.Offline).Native);
            bool Calls(Instruction i) => i.OpCode.FlowControl == FlowControl.Call && i.Operand == native;
            int call = HealthRewrite.CallIndex(code, Calls, target, 1);
            if (wrapped != null) code[call] = Instruction.Create(OpCodes.Call, wrapped);
            var result = HealthRewrite.ApplyPart(part, code, () => { HealthRewrite.CallIndex(code, Calls, target, 1); return new List<Instruction>(); });
            Assert.True(result.Count == 0 || ReferenceEquals(result, code));
            return result;
        }

        Assert.Empty(Rewrite(null));
        Assert.True(StaysOn);
        using var other = ModuleDefinition.CreateModule("other", ModuleKind.Dll);
        var wrapper = new MethodReference("Wrapper", other.TypeSystem.Void, other.TypeSystem.Object);
        Assert.NotEmpty(Rewrite(wrapper));
        Assert.NotEmpty(Rewrite(wrapper));
        Assert.NotEmpty(Rewrite(null));
        Assert.Equal(ServiceState.Degraded, Api.GetState(ServiceNames.Health));
        Assert.Equal(id, Assert.Single(Api.GetStatus(ServiceNames.Health).Failures).EntryId);
        Assert.Equal(ServiceState.Available, Api.GetState(ServiceNames.DamageCredit));
        Assert.Contains(id, Assert.Single(_log));
        var report = new CheckReport { Mode = "runtime", Services = Services.Select(Api.GetStatus).ToList() };
        Assert.Equal("degraded", JsonDocument.Parse(report.ToJson()).RootElement.GetProperty("verdict").GetString());

        PayHalf();
        Assert.True(TryHit(_hit, routed: false));
        Assert.Equal(95, _health);
        var floors = new HealthFloors(_guard, _log.Add);
        floors.Add(new Source("test", "floor"), _ => true, 1);
        Assert.Equal(1, floors.Minimum(_victim, _ => true));
        Assert.Equal(5, HealthBoundary.AdmitHeal(20, () => 5));
    }

    [Fact]
    public void APartTheCheckAlreadyNamesIsNotNamedAgain()
    {
        ServiceStates.Publish(new[] { new ServiceStatus(ServiceNames.Health, ServiceState.Degraded,
            new[] { new DependencyFailure("health.tomb", false, "", null, "", "missing", null) }, "health: degraded") });
        HealthRewrite.SwitchOff("health.tomb", "installing the tombstone hook", new InvalidOperationException("missing"));
        Assert.Single(Api.GetStatus(ServiceNames.Health).Failures);
        Assert.Equal(ServiceState.Degraded, Api.GetState(ServiceNames.Health));
    }

    [Fact]
    public void AThrowInTheItemNoticeKeepsTheEditAndItems()
    {
        var kit = new Testing.ItemsKit();
        kit.Session.Health = new ItemBoundary();
        Assert.Equal(ItemResult.Ok, kit.Session.Register(new Source("test", "edge"), 1, out var schema));
        var bag = kit.Bag(1);
        var item = bag.Add(1);
        int told = 0;
        bag.Listeners = () => told++;
        ItemResult Edit(string value, Action notice)
        {
            bag.BeforeListeners = notice;
            bag.Capture(schema, item, out var captured);
            return kit.Session.Commit(Guid.NewGuid(), captured, value);
        }

        Assert.Equal(ItemResult.Ok, Edit("first", Throws));
        Assert.True(StaysOn);
        Assert.Contains("Inventory.Changed threw InvalidOperationException: other mod", Assert.Single(_log));
        Assert.Contains("the service stays on", _log[0]);
        Assert.Equal(ItemResult.Ok, Edit("second", null));
        Assert.Equal(2, told);

        Assert.Equal(ItemResult.Ok, Edit("elsewhere", MissingElsewhere));
        Assert.True(StaysOn);
        Assert.Equal(3, told);

        Assert.Equal(ItemResult.Ok, Edit("third", () => throw new DependencyUnavailableException(ItemDependencies.List, "missing")));
        Assert.Equal(4, told);
        Assert.Contains(item.CustomData.Values, v => v.EndsWith("third", StringComparison.Ordinal));
        Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Items));
        Assert.Equal(ItemDependencies.List.Id, Assert.Single(Api.GetStatus(ServiceNames.Items).Failures).EntryId);
        Assert.Equal(ItemResult.Unusable, Edit("fourth", null));
    }

    /// <summary>The start of the game's ItemData.Load, up to the item's own texts.</summary>
    private static Dictionary<string, string> LoadItem(byte[] bytes)
    {
        using var reader = new BinaryReader(new MemoryStream(bytes));
        reader.ReadInt32();
        reader.ReadBytes(4);
        var texts = new Dictionary<string, string>();
        for (int i = reader.ReadByte(); i > 0; i--) texts[reader.ReadString()] = reader.ReadString();
        return texts;
    }

    private static readonly byte[] ItemStart = { 0, 0, 0, 0, 0, 0, 0, 0x80, 1, 1, (byte)'k' };

    [Theory]
    [InlineData(new byte[] { 200, 1, (byte)'v' }, typeof(EndOfStreamException))]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x0F }, typeof(IOException))]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01 }, typeof(FormatException))]
    public void BytesTheGameCannotLoadCostThatRead(byte[] text, Type thrown)
    {
        ItemResult Read(byte[] bytes, Func<Action<byte[]>> member)
        {
            try
            {
                var load = member();
                return ItemBoundary.Load(() => load(bytes));
            }
            catch (Exception e) { return ItemBoundary.Fault("Read", e); }
        }
        Func<Action<byte[]>> present = () => bytes => Assert.Equal("v", LoadItem(bytes)["k"]);
        byte[] good = [.. ItemStart, 1, (byte)'v'], bad = [.. ItemStart, .. text];
        Assert.Equal(thrown, Record.Exception(() => LoadItem(bad)).GetType());

        Assert.Equal(ItemResult.Invalid, Read(bad, present));
        Assert.True(StaysOn);
        Assert.Contains("ItemDrop.LoadFromZDO threw " + thrown.Name, Assert.Single(_log));
        Assert.Equal(ItemResult.Ok, Read(good, present));

        Assert.Equal(ItemResult.Invalid, ItemBoundary.Load(MissingElsewhere));
        Assert.True(StaysOn);
        Assert.Equal(ItemResult.Unusable, Read(good, () => throw new DependencyUnavailableException(ItemDependencies.Load, "missing")));
        Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Items));
        Assert.Equal(ItemDependencies.Load.Id, Assert.Single(Api.GetStatus(ServiceNames.Items).Failures).EntryId);
    }

    [Fact]
    public void EveryFinishedEditGivesItsNoticeThroughTheSession()
    {
        using var hooks = new HitHooks();
        var bag = hooks.Volund.GetType("Volund.Items/Bag");
        var notifying = hooks.Volund.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody && m.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "Changed", DeclaringType.Name: "ItemBindings" }));
        Assert.All(notifying, m => Assert.Equal(bag, m.DeclaringType));
        IEnumerable<string> Calls(TypeDefinition type, string method) => type.Methods.Single(m => m.Name == method).Body.Instructions
            .Select(i => (i.Operand as MethodReference)?.Name).Where(n => n != null);
        Assert.Contains("Announce", Calls(hooks.Volund.GetType("Volund.Items"), "BeginAddAt"));
        var skipped = Assert.Single(hooks.Installed(), p => p.Target.Id == "items.changed" && p.Kind.Contains("Postfix"));
        Assert.Contains(skipped.Method.Name, Calls(bag, "AfterChanged"));
    }

    [Fact]
    public void ForgivenCallsAreWrittenFromTheUpdateAndNeverInSilence()
    {
        using var dll = CallbackDisciplineTests.Volund();
        bool Calls(MethodDefinition m, string type, string name) => m.Body.Instructions.Any(i =>
            i.Operand is MethodReference r && r.DeclaringType.FullName == type && r.Name == name);
        Assert.True(Calls(dll.GetType("Volund.Game.VolundPlugin").Methods.Single(m => m.Name == "Update"), typeof(RepeatedWarnings).FullName, "WriteDue"));
        Assert.True(Calls(dll.GetType("Volund.Items").Methods.Single(m => m.Name == "Plan"), "Volund.GameCalls", "Forgive"));
    }

    [Theory]
    [InlineData("Plan", "Matches", "Forgive")]
    [InlineData("Plan", "Search", "Forgive")]
    [InlineData("CanAdd", "Plan", "Fault")]
    [InlineData("BeginAddition", "Plan", "Fault")]
    public void NothingThrownWhileAPickupIsPlannedReachesTheGame(string method, string call, string handled)
    {
        using var dll = CallbackDisciplineTests.Volund();
        var body = dll.GetType("Volund.Items").Methods.Single(m => m.Name == method).Body;
        var code = body.Instructions;
        var handler = Assert.Single(body.ExceptionHandlers, h => h.HandlerType == ExceptionHandlerType.Catch && h.CatchType.Name == "Exception");
        int at = code.IndexOf(Assert.Single(code, i => i.Operand is MethodReference m && m.Name == call && m.DeclaringType.Name == "Items"));
        Assert.InRange(at, code.IndexOf(handler.TryStart), code.IndexOf(handler.TryEnd));
        if (call == "Matches") Assert.Equal("ToArray", ((MethodReference)code[at + 1].Operand).Name);
        Assert.Contains(code.Skip(code.IndexOf(handler.HandlerStart)).TakeWhile(i => i != handler.HandlerEnd),
            i => i.Operand is MethodReference m && m.Name == handled);
    }

    [Fact]
    public void DropsOnTheGroundAskTheSharedMergeDecision()
    {
        using var dll = CallbackDisciplineTests.Volund();
        List<string> Calls(string type, string method) => dll.GetType(type).Methods.Single(m => m.Name == method).Body.Instructions
            .Select(i => (i.Operand as MethodReference)?.Name).Where(n => n != null).ToList();
        Assert.Contains("WorldMerge", Calls("Volund.Items", "WorldPair"));
        Assert.Contains("Allow", Calls("Volund.ItemSession", "WorldMerge"));
    }

    [Theory]
    [InlineData("items.stand-attach", "StandOccupied", "StandQueue")]
    [InlineData("items.armor-attach", "ArmorOccupied", "ArmorQueue")]
    public void EachStandAsksTheSplitRuleInPlaceOfItsOwnCheckForAnItem(string id, string occupied, string queue)
    {
        using var hooks = new HitHooks();
        var hook = Assert.Single(hooks.Installed(), p => p.Target.Id == id);
        Assert.Contains("Transpiler", hook.Kind);
        var asks = Assert.Single(HitHooks.Inserted(hook.Method));
        var body = asks.Body;
        Instruction Binding(string name) => Assert.Single(body.Instructions,
            i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference f && f.Name == name && f.DeclaringType.Name == "ItemBindings");
        var gate = Assert.Single(body.ExceptionHandlers);
        Assert.Equal("Exception", gate.CatchType.Name);
        Assert.Contains(body.Instructions.SkipWhile(i => i != gate.HandlerStart), i => i.Operand is MethodReference { Name: "Fault" });
        Assert.False(GateRules.Caught(asks, Binding(occupied)));
        Assert.True(GateRules.Caught(asks, Binding(queue)));
        var rule = Assert.Single(body.Instructions, i => i.Operand is MethodReference { Name: "MaySplit" });
        Assert.True(GateRules.Caught(asks, rule));
        Assert.Equal(Code.Ldc_I4_1, rule.Previous.OpCode.Code);
    }

    [Fact]
    public void DroppingAPartOfAStackAsksTheSameSplitDecisionAsAStand()
    {
        using var dll = CallbackDisciplineTests.Volund();
        Assert.Contains(dll.GetType("Volund.Items").Methods.Single(m => m.Name == "GroundSplit").Body.Instructions,
            i => i.Operand is MethodReference { Name: "MaySplit" });
    }

    [Theory]
    [InlineData("ItemStand")]
    [InlineData("ArmorStand")]
    public void AStandThatLooksTakenWritesNothingAndForgetsItsQueuedItem(string type)
    {
        using var game = ModuleDefinition.ReadModule(Path.Combine(RegistryTests.Managed, "assembly_valheim.dll"));
        var code = game.GetType(type).Methods.Single(m => m.Name == "UpdateAttach").Body.Instructions;
        int Call(string name) => code.IndexOf(code.First(i => i.Operand is MethodReference m && m.Name == name));
        var occupied = Assert.Single(code, i => i.Operand is MethodReference { Name: "HaveAttachment" });
        int at = code.IndexOf(occupied);
        Assert.True(Call("IsOwner") < Call("CancelInvoke") && Call("CancelInvoke") < Call("ContainsItem") && Call("ContainsItem") < at);
        foreach (string write in new[] { "Clone", "Set", "SaveToZDO", "RemoveOneItem" }) Assert.True(at < Call(write), write);
        Assert.Contains(occupied.Next.OpCode.Code, new[] { Code.Brtrue, Code.Brtrue_S });
        var taken = (Instruction)occupied.Next.Operand;
        Assert.Equal(new[] { Code.Ldarg_0, Code.Ldnull, Code.Stfld }, new[] { taken, taken.Next, taken.Next.Next }.Select(i => i.OpCode.Code));
        Assert.Equal("m_queuedItem", ((FieldReference)taken.Next.Next.Operand).Name);
    }

    [Fact]
    public void AStandHookThatCannotBeInstalledCostsOnlyThatStand()
    {
        var kit = new Testing.ItemsKit();
        kit.Session.Health = new ItemBoundary();
        Assert.Equal(ItemResult.Ok, kit.Session.Register(new Source("test", "stand"), 1, out var schema));
        var bag = kit.Bag(1);
        foreach (int off in new[] { 1, 2 })
        {
            string id = off == 1 ? "items.stand-attach" : "items.armor-attach";
            ItemBoundary.SwitchOff(id, "installing the hook on " + id, new InvalidOperationException("other mod"));
            var status = Api.GetStatus(ServiceNames.Items);
            Assert.Equal(ServiceState.Degraded, status.State);
            Assert.Equal(off, status.Failures.Count);
            Assert.Equal(id, status.Failures.Last().EntryId);
            Assert.Contains(id, _log.Last());
        }
        bag.Capture(schema, bag.Add(1), out var captured);
        Assert.Equal(ItemResult.Ok, kit.Session.Commit(Guid.NewGuid(), captured, "value"));

        using var dll = CallbackDisciplineTests.Volund();
        var installs = dll.GetType("Volund.Items").Methods.Single(m => m.Name == "InstallStand");
        Assert.Equal(2, installs.Body.Instructions.Count(i => i.Operand is MethodReference { Name: "get_Resolved" }));
        Assert.Contains(HitHooks.Closures(installs), m => m.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "SwitchOff" }));
    }

    [Theory]
    [InlineData("items.container-load", "AfterChestLoad")]
    [InlineData("items.container-save", "AfterChestSave")]
    public void EachChestHookIsOptionalAndRemembersTheRecordsBytes(string id, string patch)
    {
        using var hooks = new HitHooks();
        var hook = Assert.Single(hooks.Installed(), p => p.Target.Id == id);
        Assert.Equal(("Postfix", patch), (hook.Kind, hook.Method.Name));
        Assert.Equal(Registry.NeedKind.Optional, Assert.Single(hook.Target.Needs).Kind);
        var body = hook.Method.Body;
        var gate = Assert.Single(body.ExceptionHandlers);
        Assert.Contains(body.Instructions.SkipWhile(i => i != gate.HandlerStart), i => i.Operand is MethodReference { Name: "IgnoreStored" });
        var kept = Assert.Single(body.Instructions, i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference { Name: "Bytes" });
        Assert.Equal("Stored", (kept.Previous.Operand as MethodReference)?.Name);
        Assert.Equal(id == "items.container-load", body.Instructions.Any(i => i.OpCode == OpCodes.Ldarg_1));

        var items = hooks.Volund.GetType("Volund.Items");
        Assert.Contains(items.Methods.Single(m => m.Name == "Install").Body.Instructions, i => i.Operand is MethodReference { Name: "InstallChests" });
        var installs = items.Methods.Single(m => m.Name == "InstallChests");
        Assert.Equal(2, HitHooks.Closures(installs).Count(m => m.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "IgnoreStored" })));
        Assert.Contains(installs.Body.Instructions, i => i.Operand is MethodReference { Name: "Dispose" });
        Assert.Contains(items.Methods.Single(m => m.Name == "IgnoreStored").Body.Instructions, i => i.Operand is MethodReference { Name: "SwitchOff" });
    }

    [Fact]
    public void AChestIsCheckedAgainstTheBytesInItsRecord()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var items = dll.GetType("Volund.Items");
        List<string> Names(TypeDefinition type, string method) => type.Methods.Single(m => m.Name == method).Body.Instructions
            .Select(i => i.Operand is MethodReference m ? m.Name : i.Operand is FieldReference { DeclaringType.Name: "ItemBindings" } f ? f.Name : null)
            .Where(n => n != null).ToList();
        Assert.Contains("ShowsStored", Names(dll.GetType("Volund.Items/Bag"), "get_StoredIsLive"));
        var shows = Names(items, "ShowsStored");
        Assert.Contains("TryGetValue", shows);
        Assert.True(shows.IndexOf("TryGetValue") < shows.IndexOf("Stored") && shows.IndexOf("Stored") < shows.IndexOf("Same"));
        foreach (string read in new[] { "ContainerView", "Zdo", "StoredItems", "StoredBytes" }) Assert.Contains(read, Names(items, "Stored"));
        var check = Names(dll.GetType("Volund.ItemSession"), "Check");
        Assert.True(check.IndexOf("get_Owned") < check.IndexOf("get_StoredIsLive") && check.IndexOf("get_StoredIsLive") < check.IndexOf("Contains"));
    }

    [Fact]
    public void OnlyAQuestionWithACountAsksForEveryFreeCell()
    {
        using var dll = CallbackDisciplineTests.Volund();
        MethodDefinition Method(string name) => dll.GetType("Volund.Items").Methods.Single(m => m.Name == name);
        Instruction EveryCell(string caller)
        {
            var plan = Assert.Single(Method(caller).Body.Instructions, i => i.Operand is MethodReference { Name: "Plan", DeclaringType.Name: "Items" });
            Assert.Equal("everyCell", ((MethodReference)plan.Operand).Resolve().Parameters[^2].Name);
            return plan.Previous.Previous;
        }
        Assert.Equal(Code.Cgt, EveryCell("CanAdd").OpCode.Code);
        var pickup = Method("BeginAddition").Body.Instructions;
        var cell = Assert.Single(pickup, i => i.OpCode == OpCodes.Ldflda && i.Operand is FieldReference { Name: "Cell" });
        Assert.Equal(Code.Ldc_I4_0, cell.Previous.Previous.Previous.OpCode.Code);

        var body = Method("Plan").Body;
        var handler = Assert.Single(body.ExceptionHandlers);
        var empty = Assert.Single(body.Instructions, i => i.Operand is FieldReference { Name: "Empty", DeclaringType.Name: "ItemBindings" });
        Assert.InRange(empty.Offset, handler.TryStart.Offset, handler.TryEnd.Offset);
        Assert.Contains(body.Instructions, i => i.Operand is MethodReference { Name: "EmptyRoom" });
        var counted = Assert.Single(body.Instructions, i => i.Operand is MethodReference { Name: "CellsCounted" });
        var apart = body.Instructions.TakeWhile(i => i != counted).TakeLast(6).ToList();
        Assert.Contains(apart, i => i.Operand is MethodReference { Name: "Managed" });
        Assert.Contains(apart, i => i.OpCode.Code is Code.Brtrue or Code.Brtrue_S);
    }

    [Fact]
    public void APickupAndAReturnedUnitUseTheSharedStackSearch()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var items = dll.GetType("Volund.Items");
        var candidates = dll.GetType("Volund.Items/Bag").Methods.Single(m => m.Name == "Candidates");
        foreach (var method in new[] { items.Methods.Single(m => m.Name == "Plan"), candidates })
            Assert.Single(method.Body.Instructions, i => i.Operand is MethodReference { Name: "Search", DeclaringType.Name: "Items" });
        Assert.Contains(candidates.Body.Instructions, i => i.Operand is MethodReference { Name: "InOrder" });
        Assert.Contains(HitHooks.Closures(items.Methods.Single(m => m.Name == "Search")), m => m.Body.Instructions.Any(i =>
            i.Operand is FieldReference { Name: "Find", DeclaringType.Name: "ItemBindings" }));
        Assert.Contains(HitHooks.Closures(items.Methods.Single(m => m.Name == "Plan")), m => m.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Ldarg_2 && i.Next.Operand is MethodReference { Name: "MayJoin" }));
    }

    [Fact]
    public void EveryReachFactorTakesTheKindOfWeaponFromOneMethod()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var driver = dll.GetType("Volund.Game.MeleeReachDriver");
        List<string> Reads(string method) => driver.Methods.Single(m => m.Name == method).Body.Instructions
            .Where(i => i.OpCode == OpCodes.Ldsfld).Select(i => ((FieldReference)i.Operand).Name).Where(n => n is "s_prefab" or "s_shared").ToList();
        Assert.Equal(new[] { "s_prefab", "s_shared" }, Reads("Kind"));
        foreach (string user in new[] { "Hold", "Product", "StartPostfix" })
        {
            Assert.Single(driver.Methods.Single(m => m.Name == user).Body.Instructions,
                i => i.Operand is MethodReference { Name: "Kind", DeclaringType.Name: "MeleeReachDriver" });
            Assert.Empty(Reads(user));
        }
        var bound = driver.Methods.Single(m => m.Name == ".cctor").Body.Instructions.Where(i => i.OpCode == OpCodes.Ldsfld)
            .Select(i => (FieldReference)i.Operand).Where(f => f.DeclaringType.Name == "ItemDependencies").Select(f => f.Name);
        Assert.Equal(new[] { "Prefab", "Shared" }, bound);
    }

    [Fact]
    public void AWeaponWithAPrefabIsNeverToldApartByItsSharedData()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var code = BranchWalk.WithoutNops(dll.GetType("Volund.Game.MeleeReachDriver").Methods.Single(m => m.Name == "Kind"));
        int Read(string field) => BranchWalk.Local(code.SkipWhile(i => i.Operand is not FieldReference f || f.Name != field)
            .First(i => i.OpCode.Name.StartsWith("stloc")));
        int exists = code.FindIndex(i => i.Operand is MethodReference { Name: "op_Implicit" });
        Assert.True(exists >= 0);
        int Given(bool prefab) => BranchWalk.Local(code[BranchWalk.Land(code, exists + 1, prefab)]);
        Assert.Equal((Read("s_prefab"), Read("s_shared")), (Given(prefab: true), Given(prefab: false)));
    }

    [Fact]
    public void ARoutedCallWrapsWhatItsReceiverThrows()
    {
        using var game = ModuleDefinition.ReadModule(Path.Combine(RegistryTests.Managed, "assembly_valheim.dll"));
        var receivers = game.GetTypes().Where(t => t.Name.StartsWith("RoutedMethod", StringComparison.Ordinal))
            .SelectMany(t => t.Methods).Where(m => m.Name == "Invoke" && m.HasBody).ToList();
        Assert.Contains(receivers, m => m.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "DynamicInvoke" }));
    }

    private static List<(MethodDefinition Method, Instruction Call)> ForgivingCalls(ModuleDefinition dll) => dll.GetTypes().SelectMany(t => t.Methods)
        .Where(m => m.HasBody && m.DeclaringType.FullName is not ("Volund.HealthBoundary" or "Volund.ItemBoundary")).SelectMany(m => m.Body.Instructions.Select(i => (m, i)))
        .Where(c => c.i.Operand is MethodReference r && (r.DeclaringType.FullName == "Volund.GameCalls" && r.Name == "Try" ||
            r.DeclaringType.FullName == "Volund.HealthBoundary" && r.Name == "Submit" ||
            r.DeclaringType.FullName == "Volund.ItemBoundary" && r.Name == "Load")).ToList();

    [Fact]
    public void OnlyTheGamesOwnCallIsForgiven()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var calls = ForgivingCalls(dll);
        Assert.True(calls.Count >= 4, "Expected damage, routed damage, heal and an item's load.");
        Assert.All(calls, c =>
        {
            Assert.Equal(OpCodes.Ldftn, c.Call.Previous.Previous.OpCode);
            var inner = ((MethodReference)c.Call.Previous.Previous.Operand).Resolve().Body;
            var only = Assert.Single(inner.Instructions, i => i.OpCode.FlowControl == FlowControl.Call);
            Assert.Equal("Invoke", ((MethodReference)only.Operand).Name);
        });
    }

    [Fact]
    public void WhatAHitOrAHealSetsIsPutBackWhenTheGameThrows()
    {
        using var hooks = new HitHooks();
        var inside = ForgivingCalls(hooks.Volund).Where(c => c.Method.DeclaringType.FullName.StartsWith("Volund.Health/", StringComparison.Ordinal)).ToList();
        foreach (string field in new[] { "routedCredit", "pendingHeal" })
            Assert.Contains(inside, c => c.Method.Body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Finally &&
                h.TryStart.Offset <= c.Call.Offset && c.Call.Offset < h.TryEnd.Offset &&
                c.Method.Body.Instructions.Any(i => i.Offset >= h.HandlerStart.Offset && i.Offset < h.HandlerEnd.Offset &&
                    i.OpCode == OpCodes.Stsfld && ((FieldReference)i.Operand).Name == field)));
        var finalizers = hooks.Installed().Where(p => p.Kind == "Finalizer").Select(p => (p.Target.Id, p.Method.Name)).ToList();
        Assert.Contains(("health.apply", "EndApply"), finalizers);
        Assert.Contains(("health.rpcdamage", "EndRouted"), finalizers);
        Assert.Contains(("health.heal", "EndHeal"), finalizers);
    }
}
