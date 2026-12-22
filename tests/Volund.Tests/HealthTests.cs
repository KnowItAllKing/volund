using Volund.Control;

namespace Volund.Tests;

public class HealthTests
{
    private readonly CallbackGuard guard = new(_ => { });
    private readonly List<string> warnings = new();
    private readonly DamageCause fall = new(new object(), null, "Fall", 0, false);

    [Theory]
    [InlineData(false, 6)]
    [InlineData(true, 2)]
    public void RankedRulesSeeResidualAndDebitOnce(bool accepts, float expected)
    {
        var rules = new DamageRules(guard, warnings.Add);
        int debits = 0;
        rules.Add(new Source("b", "shield"), DamageStage.Final, (_, damage) =>
        {
            Assert.Equal(6, damage);
            return DamageChange.Paid(2, () => { debits++; return accepts; });
        });
        rules.Add(new Source("a", "scaling"), DamageStage.Final, (_, damage) => DamageChange.Replace(damage - 4));
        Assert.Equal(expected, rules.Run(DamageStage.Final, fall, 10, _ => true));
        Assert.Empty(warnings);
        Assert.Equal(1, debits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OwnerLossOrDestructionDuringQuoteStopsBeforePayment(bool destroy)
    {
        bool exists = true, owned = true;
        int debits = 0;
        var rules = new DamageRules(guard, warnings.Add);
        rules.Add(new Source("a","rule"), DamageStage.Final, (_, damage) =>
        {
            if (destroy) exists = false;
            else owned = false;
            return DamageChange.Paid(0, () => { debits++; return true; });
        });
        Assert.Equal(0, rules.Run(DamageStage.Final, fall, 10, _ => exists && owned));
        Assert.Equal(0, debits);
    }

    [Fact]
    public void LossDuringAcceptedDebitStopsRemainingRulesAndWrite()
    {
        var rules = new DamageRules(guard, warnings.Add);
        bool owned = true;
        int debits = 0, later = 0;
        rules.Add(new Source("a","pay"), DamageStage.Final, (_, damage) => DamageChange.Paid(1, () =>
        {
            debits++;
            owned = false;
            return true;
        }));
        rules.Add(new Source("b","later"), DamageStage.Final, (_, damage) => { later++; return DamageChange.Keep; });
        Assert.Equal(0, rules.Run(DamageStage.Final, fall, 10, _ => owned));
        Assert.Equal(1, debits);
        Assert.Equal(0, later);
    }

    [Fact]
    public void OnlyALiveFallRegistrationEnablesTheFallPrefix()
    {
        var rules = new DamageRules(guard, warnings.Add);
        rules.Add(new Source("test", "final"), DamageStage.Final, (_, _) => DamageChange.Keep);
        Assert.False(rules.HasFallRules);
        using (rules.Add(new Source("test", "fall"), DamageStage.FallBeforeShields, (_, _) => DamageChange.Keep))
            Assert.True(rules.HasFallRules);
        Assert.False(rules.HasFallRules);
    }

    [Fact]
    public void RoutedHitAndReissuedHitEnterEachStageOnlyOnce()
    {
        var hit = new DamageDelivery();
        Assert.True(hit.Enter(DamageStage.BeforeResistance));
        Assert.True(hit.Enter(DamageStage.Final));
        Assert.False(hit.Enter(DamageStage.BeforeResistance));
        Assert.False(hit.Enter(DamageStage.Final));
        var tick = new DamageDelivery();
        Assert.NotEqual(tick.Id, hit.Id);
        Assert.True(tick.Enter(DamageStage.Final));
    }

    [Fact]
    public void NestedDispatchSkipsCallbacksAndThrowingRuleLeavesItsInput()
    {
        var rules = new DamageRules(guard, warnings.Add);
        int calls = 0;
        rules.Add(new Source("a","broken"), DamageStage.Final, (_, damage) =>
        {
            calls++;
            Assert.Equal(7, rules.Run(DamageStage.Final, fall, 7, _ => true));
            throw new InvalidOperationException("broken rule");
        });
        Assert.Equal(9, rules.Run(DamageStage.Final, fall, 9, _ => true));
        Assert.Contains("broken rule", Assert.Single(warnings));
        Assert.Equal(1, calls);
    }

    private readonly DamageCause burn = new(new object(), new object(), "EnemyHit", 0, true);
    private static readonly DamageSplit Offered = new(30, 10, 20, 5);

    [Fact]
    public void PaidAtStatusDamageLowersEveryPartByOneFraction()
    {
        var rules = new DamageRules(guard, warnings.Add);
        int debits = 0;
        rules.Add(new Source("test", "armour"), DamageStage.BeforeStatusDamage, (cause, amount) =>
        {
            Assert.Equal(60, amount);
            Assert.Equal(Offered, cause.Split);
            return DamageChange.Paid(15, () => { debits++; return true; });
        });
        Assert.Equal(new DamageSplit(7.5f, 2.5f, 5, 5), rules.RunSplit(burn, Offered, _ => true));
        Assert.Equal(1, debits);
        Assert.Empty(warnings);
    }

    [Fact]
    public void AFiniteRaiseKeepsEveryPartFiniteAndEmptyPartsEmpty()
    {
        var rules = new DamageRules(guard, warnings.Add);
        var later = new List<DamageSplit>();
        rules.Add(new Source("a", "raise"), DamageStage.BeforeStatusDamage, (_, _) => DamageChange.Replace(float.MaxValue));
        rules.Add(new Source("b", "watch"), DamageStage.BeforeStatusDamage, (cause, _) => { later.Add(cause.Split); return DamageChange.Keep; });
        var after = rules.RunSplit(burn, new DamageSplit(0.5f, 0, 0), _ => true);
        Assert.Equal(new DamageSplit(float.MaxValue, 0, 0), after);
        Assert.Equal(new[] { new DamageSplit(float.MaxValue, 0, 0) }, later);
        Assert.Equal(float.MaxValue, DamageSplit.Scale(2, float.MaxValue, 0.5f));
        Assert.Equal(0, DamageSplit.Scale(0, float.MaxValue, 0.5f));
        Assert.Equal(20, DamageSplit.Scale(40, 10, 20));
    }

    [Theory]
    [InlineData(1f, 6f, 3f, 7f)]
    [InlineData(1f, 1f, 7f, 3f)]
    public void AWatchingOrKeepingRuleLeavesTheReplacedPartsAlone(float fire, float spirit, float poison, float replaced)
    {
        var offered = new DamageSplit(fire, spirit, poison);
        DamageSplit Run(Func<DamageCause, float, DamageChange> later)
        {
            var rules = new DamageRules(guard, warnings.Add);
            rules.Add(new Source("a", "replace"), DamageStage.BeforeStatusDamage, (_, _) => DamageChange.Replace(replaced));
            if (later != null) rules.Add(new Source("b", "later"), DamageStage.BeforeStatusDamage, later);
            return rules.RunSplit(burn, offered, _ => true);
        }
        var alone = Run(null);
        Assert.Equal(alone, Run((_, _) => DamageChange.Keep));
        Assert.Equal(alone, Run((cause, _) => DamageChange.Replace(cause.Split.Total)));
        Assert.Equal(alone, Run((_, amount) => DamageChange.Replace(amount)));
    }

    [Fact]
    public void RefusedDebitKeepsEveryPart()
    {
        var rules = new DamageRules(guard, warnings.Add);
        var payment = new DamageDelivery();
        rules.Add(new Source("test", "armour"), DamageStage.BeforeStatusDamage, (_, _) => DamageChange.Paid(0, () => false));
        Assert.Equal(Offered, rules.RunSplit(burn, Offered, _ => true, payment));
        Assert.False(payment.PaymentAccepted);
    }

    [Fact]
    public void LaterRuleSeesPartsLeftByEarlierRule()
    {
        var rules = new DamageRules(guard, warnings.Add);
        var seen = new List<(DamageSplit, float)>();
        rules.Add(new Source("a", "armour"), DamageStage.BeforeStatusDamage, (_, amount) => DamageChange.Paid(amount / 2, () => true));
        rules.Add(new Source("b", "observe"), DamageStage.BeforeStatusDamage, (cause, amount) =>
        {
            seen.Add((cause.Split, amount));
            return DamageChange.Keep;
        });
        Assert.Equal(new DamageSplit(15, 5, 10, 5), rules.RunSplit(burn, Offered, _ => true));
        Assert.Equal(new[] { (new DamageSplit(15, 5, 10, 5), 30f) }, seen);
    }

    [Fact]
    public void SplitDebitDoesNotLimitFinalReplace()
    {
        var rules = new DamageRules(guard, warnings.Add);
        var hit = new DamageDelivery();
        var payment = new DamageDelivery();
        rules.Add(new Source("a", "armour"), DamageStage.BeforeStatusDamage, (_, _) => DamageChange.Paid(0, () => true));
        rules.Add(new Source("b", "raise"), DamageStage.Final, (_, _) => DamageChange.Replace(12));
        Assert.Equal(new DamageSplit(0, 0, 0, 5), rules.RunSplit(burn, Offered, _ => true, payment));
        Assert.Equal(12, rules.Run(DamageStage.Final, burn, 10, _ => true, hit));
        Assert.True(payment.PaymentAccepted);
        Assert.False(hit.PaymentAccepted);
    }

    [Fact]
    public void NoPositivePartCallsNoRule()
    {
        var rules = new DamageRules(guard, warnings.Add);
        int calls = 0;
        rules.Add(new Source("test", "armour"), DamageStage.BeforeStatusDamage, (_, _) => { calls++; return DamageChange.Replace(0); });
        var remainderOnly = new DamageSplit(0, 0, 0, 40);
        Assert.Equal(remainderOnly, rules.RunSplit(burn, remainderOnly, _ => true));
        Assert.Equal(0, calls);
        Assert.True(rules.HasSplitRules);
    }

    [Fact]
    public void StatusDamageEnteredOncePerHit()
    {
        var hit = new DamageDelivery();
        Assert.True(hit.Enter(DamageStage.BeforeResistance));
        Assert.True(hit.Enter(DamageStage.BeforeStatusDamage));
        Assert.True(hit.Enter(DamageStage.Final));
        Assert.False(hit.Enter(DamageStage.BeforeStatusDamage));
        var rules = new DamageRules(guard, warnings.Add);
        var payment = new DamageDelivery();
        int calls = 0;
        rules.Add(new Source("test", "count"), DamageStage.BeforeStatusDamage, (_, _) => { calls++; return DamageChange.Keep; });
        rules.RunSplit(burn, Offered, _ => true, payment);
        rules.RunSplit(burn, Offered, _ => true, payment);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void PaidByEquipmentCommitsAtStatusDamage()
    {
        var kit = new Volund.Testing.ItemsKit();
        var health = new Volund.Testing.HealthKit(kit);
        kit.Session.Register(new Source("test", "ward"), 1, out var schema);
        var bag = kit.Bag(1);
        var chest = bag.Add(1);
        bag.Capture(schema, chest, out var charge);
        kit.Session.Commit(Guid.NewGuid(), charge, "10");
        bag.TryEquip(chest, "chest");
        bag.Capture(schema, chest, out charge);
        var edit = new EquipmentEdit(new[] { charge }, new[] { "4" });
        health.Intercept(new Source("test", "ward"), DamageStage.BeforeStatusDamage, (_, amount) =>
        {
            Assert.Equal(ItemResult.Busy, edit.Commit());
            return DamageChange.PaidByEquipment(amount / 4, edit);
        });
        Assert.Equal(new DamageSplit(10, 0, 5, 0), health.SplitHit("EnemyHit", new DamageSplit(40, 0, 20, 0)));
        bag.Capture(schema, chest, out var after);
        Assert.Equal("4", after.Value);
        Assert.Equal(ItemResult.AlreadyCommitted, edit.Commit());
        Assert.Empty(health.Warnings);
    }
}

[Collection(SerialState.Name)]
public class HealthFailureTests
{
    [Theory]
    [InlineData("early")]
    [InlineData("final")]
    [InlineData("heal")]
    public void AdapterFaultLeavesNativeOperationIntact(string hook)
    {
        string health = ServiceNames.Health;
        ServiceStates.Reset(new[] { health });
        ServiceStates.Publish(new[] { new ServiceStatus(health, ServiceState.Available, null, "available") });
        var fault = new InvalidOperationException("missing game member");
        try
        {
            switch (hook)
            {
                case "early": Assert.True(HealthBoundary.BeforeResistance(() => throw fault)); break;
                case "final": Assert.Equal(17, HealthBoundary.Final(17, () => throw fault)); break;
                case "heal":
                    float requested = 6, afterShield = 2;
                    Assert.Equal(requested, HealAdmission.Amount(HealScaling.Exact, requested, afterShield));
                    Assert.Equal(afterShield, HealthBoundary.AdmitHeal(afterShield, () => throw fault));
                    break;
            }
            Assert.Equal(ServiceState.Disabled, Api.GetState(health));
        }
        finally { ServiceStates.Reset(Volund.Registry.Catalog.Main.Services.Select(s => s.Id)); }
    }
}

public class HealAdmissionTests
{
    /// <summary>The game's SetHealth, which skips a value equal to the last one this machine wrote.</summary>
    private sealed class Wounded
    {
        internal float Health, LastHealth;
        internal void SetHealth(float health)
        {
            if (health.Equals(LastHealth)) return;
            LastHealth = health;
            Health = health;
        }
    }

    private readonly CallbackGuard _guard = new(_ => { });
    private readonly List<string> _log = new();
    private readonly Wounded _victim = new() { Health = 60, LastHealth = 100 };
    private bool _valid = true;

    private float Heal(float amount, Func<float, bool> tryPay)
    {
        float before = _victim.Health;
        var payment = tryPay == null ? null : ConsumerFunc<float, Source, bool>.Narrowed<float>(tryPay);
        float admitted = HealAdmission.Admit(before, 100, amount, payment, new Source("test", "heal"), _guard, _ => _valid, _victim, _log.Add,
            health => { _log.Add("remembered " + health); _victim.LastHealth = health; });
        if (admitted > 0) _victim.SetHealth(before + admitted);
        return _victim.Health - before;
    }

    [Theory]
    [InlineData(1000, 40)]
    [InlineData(40, 40)]
    [InlineData(10, 10)]
    public void APaidHealGainsWhatWasPaidOverAStaleHealth(float amount, float expected)
    {
        float paid = 0;
        Assert.Equal(expected, Heal(amount, gain => { _log.Add("paid"); paid += gain; return true; }));
        Assert.Equal(expected, paid);
        Assert.Equal(new[] { "paid", "remembered 60" }, _log);
    }

    [Fact]
    public void AnAdmittedHealWithoutAPaymentIsWrittenOverAStaleHealth()
    {
        Assert.Equal(40, Heal(1000, null));
        Assert.Equal(new[] { "remembered 60" }, _log);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("throws")]
    [InlineData("invalid")]
    public void AHealThatIsNotAdmittedLeavesTheRememberedHealth(string payment)
    {
        Assert.Equal(0, Heal(1000, _ =>
        {
            if (payment == "throws") throw new InvalidOperationException("payment");
            _valid = payment != "invalid";
            return payment == "invalid";
        }));
        Assert.Equal(100, _victim.LastHealth);
        Assert.DoesNotContain(_log, l => l.StartsWith("remembered", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHealAtFullHealthLeavesTheRememberedHealth(bool paid)
    {
        _victim.Health = 100;
        _victim.LastHealth = 80;
        Assert.Equal(0, Heal(10, paid ? _ => true : null));
        Assert.Equal(80, _victim.LastHealth);
        Assert.Empty(_log);
    }

    [Fact]
    public void TheGameSideWritesTheRememberedHealthOnlyThroughTheAdmission()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var users = dll.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody && !m.IsConstructor && m.Body.Instructions.Any(i =>
            i.Operand is Mono.Cecil.FieldReference { Name: "LastHealth", DeclaringType.Name: "Health" })).ToList();
        var writer = Assert.Single(users);
        Assert.Contains(writer.Body.Instructions, i => i.Operand is Mono.Cecil.MethodReference { Name: "Set" });
        var makers = dll.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions
            .Where(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ldftn && ((Mono.Cecil.MethodReference)i.Operand).Resolve() == writer).Select(_ => m)).ToList();
        Assert.Contains(Assert.Single(makers).Body.Instructions, i => i.Operand is Mono.Cecil.MethodReference { Name: "Admit", DeclaringType.Name: "HealAdmission" });
    }
}

public class LethalMarkerTests
{
    private static readonly string[] IllFormed = { "\uD800", "\uDC00", "mark\uD800", "\uDC00\uD800", "\uD800mark" };
    private const string Emoji = "\uD83D\uDE00";

    private static void WritesStrictly(string text)
    {
        using var writer = new BinaryWriter(new MemoryStream(), new System.Text.UTF8Encoding(false, true));
        writer.Write(text);
    }

    [Fact]
    public void IllFormedMarkersBecomeEmptyWithOneWarning()
    {
        var warnings = new List<string>();
        var markers = new LethalMarkers(warnings.Add);
        foreach (var marker in IllFormed)
        {
            Assert.False(WellFormed.Text(marker));
            Assert.Throws<System.Text.EncoderFallbackException>(() => WritesStrictly(marker));
            string kept = markers.Accept(marker);
            Assert.Equal("", kept);
            WritesStrictly(FormattableString.Invariant($"{Guid.NewGuid():N}|Hit|0:0|0|{kept}"));
        }
        Assert.Single(warnings);
    }

    [Fact]
    public void WellFormedMarkersAreKeptWithoutAWarning()
    {
        var warnings = new List<string>();
        var markers = new LethalMarkers(warnings.Add);
        foreach (var marker in new[] { Emoji, "mark" + Emoji, "", null, "plain" })
        {
            Assert.True(WellFormed.Text(marker));
            Assert.Same(marker, markers.Accept(marker));
            if (marker != null) WritesStrictly(marker);
        }
        Assert.Empty(warnings);
    }
}

public class HealthSettlementTests
{
    [Theory]
    [InlineData(false, false, 9)]
    [InlineData(true, false, 9)]
    [InlineData(true, true, 3)]
    public void ShutdownPreservesDamageAtLastAcceptedDecision(bool duringPayment, bool accepted, float expected)
    {
        var guard = new CallbackGuard(_ => { });
        var rules = new DamageRules(guard, _ => { });
        rules.Add(new Source("test", "rule"), DamageStage.Final, (_, _) =>
        {
            if (!duringPayment) guard.RequestShutdown(() => { });
            return DamageChange.Paid(3, () =>
            {
                guard.RequestShutdown(() => { });
                return accepted;
            });
        });
        Assert.Equal(expected, rules.Run(DamageStage.Final, default, 9, _ => true));
    }

    [Theory]
    [InlineData(true, 4)]
    [InlineData(false, 12)]
    public void LaterRuleCannotUndoAcceptedPayment(bool accepts, float expected)
    {
        var guard = new CallbackGuard(_ => { });
        var rules = new DamageRules(guard, _ => { });
        rules.Add(new Source("a", "charge"), DamageStage.Final, (_, _) => DamageChange.Paid(4, () => accepts));
        rules.Add(new Source("b", "increase"), DamageStage.Final, (_, _) => DamageChange.Replace(12));
        Assert.Equal(expected, rules.Run(DamageStage.Final, default, 10, _ => true));
    }
}

[Collection(SerialState.Name)]
public class HealthFaultTests : IDisposable
{
    public HealthFaultTests() => Reset();

    public void Dispose() => ServiceStates.Reset(Registry.Catalog.Main.Services.Select(s => s.Id));

    private static void Reset()
    {
        ServiceStates.Reset(Registry.Catalog.Main.Services.Select(s => s.Id));
        ServiceStates.Publish(new[] { ServiceNames.Health, ServiceNames.DamageCredit }
            .Select(s => new ServiceStatus(s, ServiceState.Available, null, "")));
    }

    [Fact]
    public void EveryPayerIsAnsweredOnceWhenAStepOfTheSettlementThrows()
    {
        var delivery = new DamageDelivery();
        var answers = new List<string>();
        delivery.Accepted(new ConsumerAction<bool>(applied => { answers.Add("first " + applied); throw new InvalidOperationException("payer"); }));
        delivery.Accepted(new ConsumerAction<bool>(applied => answers.Add("second " + applied)));
        delivery.Accepted(new ConsumerAction<bool>(applied => answers.Add("third " + applied)));
        delivery.Applied = true;
        var guard = new CallbackGuard(_ => { });
        var thrown = Assert.Throws<InvalidOperationException>(() => delivery.Settle(guard, _ => throw new InvalidOperationException("log")));
        Assert.Equal("log", thrown.Message);
        delivery.Settle(guard, _ => { });
        Assert.Equal(new[] { "first True", "second True", "third True" }, answers);
        Assert.False(guard.InCallback);
    }

    [Fact]
    public void AFaultMetAgainOnEveryHitIsRecordedOnce()
    {
        HealthBoundary.Fault("beginning a hit", new InvalidOperationException("first"));
        HealthBoundary.Fault("beginning a hit", new InvalidOperationException("second"));
        Assert.Contains("first", Assert.Single(Api.GetStatus(ServiceNames.Health).Failures).Detail);
        Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Health));
        Reset();
        var outage = ServiceStates.Inject(ServiceNames.Health, "check");
        HealthBoundary.Fault("beginning a hit", new InvalidOperationException("during an outage"));
        ServiceStates.RestoreInjected(ServiceNames.Health, outage);
        Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Health));
    }

    [Fact]
    public void ARefusedPickupPlanTakesNothing()
    {
        Assert.False(PickupPlan<object>.Refused.Fits);
        Assert.Null(PickupPlan<object>.Refused.Next());
    }
}
