using System.Reflection;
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

    public GameCallTests()
    {
        ServiceStates.Reset(Services);
        ServiceStates.Publish(Services.Select(s => new ServiceStatus(s, ServiceState.Available, null, "")));
        ServiceStates.Warn = _log.Add;
        _rules = new DamageRules(_guard, _log.Add);
    }

    public void Dispose()
    {
        ServiceStates.Warn = null;
        ServiceStates.Reset(Services);
    }

    private static bool StaysOn => Services.All(s => Api.GetState(s) == ServiceState.Available);

    /// <summary>The game's ApplyDamage with Volund's steps in it, as the hooks run them.</summary>
    private void ApplyDamage(object hit, Action beforeWrite, Action afterWrite)
    {
        var delivery = _deliveries.Get(_victim, hit);
        if (!delivery.BeginApply()) return;
        try
        {
            float amount = HealthBoundary.Final(10, () => _rules.Run(DamageStage.Final, new DamageCause(_victim, null, "Hit", 0, false), 10, _ => true, delivery));
            beforeWrite?.Invoke();
            _health -= amount;
            afterWrite?.Invoke();
            delivery.Applied = true;
        }
        finally { delivery.Settle(_guard, _log.Add); }
    }

    private static void ThroughTheRouter(Action call)
    {
        try { call(); }
        catch (Exception e) { throw new TargetInvocationException(e); }
    }

    private bool TryHit(object hit, bool routed, Action beforeWrite = null, Action afterWrite = null) =>
        ServiceGate.Run(ServiceNames.Health, "submitting owned damage", () => HealthBoundary.Submit(_deliveries, _victim, hit, "Character.Damage", () =>
        {
            if (routed) ThroughTheRouter(() => ApplyDamage(new object(), beforeWrite, afterWrite));
            else ApplyDamage(hit, beforeWrite, afterWrite);
        }), false);

    private void PayHalf() => _rules.Add(new Source("test", "half"), DamageStage.Final, (_, damage) =>
        DamageChange.Paid(damage / 2, () => true, applied => _payers.Add(applied ? "applied" : "not applied")));

    private static Action Throws => () => throw new InvalidOperationException("other mod");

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
    [InlineData(false, 0)]
    [InlineData(true, 20)]
    public void AHealCutShortAnswersWhatWasGained(bool afterWrite, float expected)
    {
        float Heal(Action beforeWrite, Action afterWrite) => ServiceGate.Run(ServiceNames.Health, "healing an owned character", () =>
        {
            float before = _health;
            GameCalls.Try("Character.Heal", () => { beforeWrite?.Invoke(); _health += 20; afterWrite?.Invoke(); });
            return _health - before;
        }, 0f);
        _health = 50;
        Assert.Equal(expected, Heal(afterWrite ? null : Throws, afterWrite ? Throws : null));
        Assert.True(StaysOn);
        Assert.Equal(20, Heal(null, null));
        Assert.Contains("the service stays on", Assert.Single(_log));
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
    public void ARoutedCallWrapsWhatItsReceiverThrows()
    {
        using var game = ModuleDefinition.ReadModule(Path.Combine(RegistryTests.Managed, "assembly_valheim.dll"));
        var receivers = game.GetTypes().Where(t => t.Name.StartsWith("RoutedMethod", StringComparison.Ordinal))
            .SelectMany(t => t.Methods).Where(m => m.Name == "Invoke" && m.HasBody).ToList();
        Assert.Contains(receivers, m => m.Body.Instructions.Any(i => i.Operand is MethodReference { Name: "DynamicInvoke" }));
    }

    private static List<(MethodDefinition Method, Instruction Call)> ForgivingCalls(ModuleDefinition dll) => dll.GetTypes().SelectMany(t => t.Methods)
        .Where(m => m.HasBody && m.DeclaringType.FullName is not "Volund.HealthBoundary").SelectMany(m => m.Body.Instructions.Select(i => (m, i)))
        .Where(c => c.i.Operand is MethodReference r && (r.DeclaringType.FullName == "Volund.GameCalls" && r.Name == "Try" ||
            r.DeclaringType.FullName == "Volund.HealthBoundary" && r.Name == "Submit")).ToList();

    [Fact]
    public void OnlyTheGamesOwnCallIsForgiven()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var calls = ForgivingCalls(dll);
        Assert.True(calls.Count >= 3, "Expected damage, routed damage and heal.");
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
