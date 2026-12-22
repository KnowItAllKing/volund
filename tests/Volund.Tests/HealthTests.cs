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
    public void TheRememberedHealthIsWrittenOnlyForAnAdmittedHealAndARestoredVictim()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var methods = dll.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToList();
        var writer = Assert.Single(methods, m => !m.IsConstructor && m.Body.Instructions.Any(i =>
            i.Operand is Mono.Cecil.FieldReference { Name: "LastHealth", DeclaringType.Name: "Health" }));
        Assert.Equal("RememberHealth", writer.Name);
        Assert.Contains(writer.Body.Instructions, i => i.Operand is Mono.Cecil.MethodReference { Name: "Set" });
        var callers = methods.Where(m => m.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference { Name: "RememberHealth" })).ToList();
        Assert.Equal(2, callers.Count);
        var admitted = Assert.Single(callers, m => m.Name != "AliveBeforeWrite");
        var makers = methods.SelectMany(m => m.Body.Instructions
            .Where(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ldftn && ((Mono.Cecil.MethodReference)i.Operand).Resolve() == admitted).Select(_ => m)).ToList();
        Assert.Contains(Assert.Single(makers).Body.Instructions, i => i.Operand is Mono.Cecil.MethodReference { Name: "Admit", DeclaringType.Name: "HealAdmission" });
    }
}

public class RepeatedHitTests
{
    private readonly CallbackGuard _guard = new(_ => { });
    private readonly DamageRules _rules;
    private readonly DamageDeliveries<object, object> _deliveries = new();
    private readonly object _victim = new(), _hit = new();
    private readonly CreditLedger _ledger = new();
    private readonly List<DamageCause> _ruled = new();
    private readonly List<string> _payers = new();
    private readonly List<KillReport> _reports = new();
    private string _death = "";
    private float _health = 100;
    private bool _owned = true;
    private Action _duringWrite, _beforeCheckpoint, _effects;

    public RepeatedHitTests() => _rules = new DamageRules(_guard, _ => { });

    private bool Ready(object _) => _owned && _health > 0;

    private DamageCause Cause()
    {
        var delivery = _deliveries.Get(_victim, _hit);
        return new DamageCause(_victim, null, "Hit", 0, false, delivery.Id, delivery.Marker, false, "", delivery.Credit?.PlayerId ?? 0);
    }

    /// <summary>The game's ApplyDamage with Volund's steps in it, as the hooks run them.</summary>
    private void ApplyDamage(float amount)
    {
        var begun = _deliveries.Next(_victim, _hit);
        if (!begun.BeginApply()) return;
        try
        {
            if (!Ready(_victim)) return;
            var ruled = _deliveries.Get(_victim, _hit);
            amount = _rules.Run(DamageStage.Final, Cause(), amount, Ready, ruled);
            if (amount == 0 && Ready(_victim) && ruled.PaymentAccepted) ruled.Applied = true;
            if (!(amount > 0)) return;
            float before = _health;
            SetHealth(Math.Max(0, before - amount));
            _duringWrite?.Invoke();
            var delivery = _deliveries.Get(_victim, _hit);
            delivery.Applied = true;
            if (_health <= 0)
            {
                _death = $"{delivery.Id:N}|Hit|0:0|0|{delivery.Marker}";
                Assert.True(LethalHit.TryRead(_death, out var lethal));
                _ledger.Freeze(lethal.HitId, new Volund.Contracts.ObjectKey(1, 1), 0, 0, 0, default);
                if (_ledger.Report(lethal) is { } report) _reports.Add(report);
            }
        }
        finally { begun.Settle(_guard, _ => { }); }
    }

    private void SetHealth(float health)
    {
        _health = health;
        if (health <= 0 || _death.Length == 0) return;
        _death = "";
        _ledger.Recover();
    }

    private void TryDamage(float amount, string marker = null, long player = 0)
    {
        var delivery = _deliveries.Next(_victim, _hit);
        if (!delivery.InProgress)
        {
            delivery.Marker = marker;
            delivery.Credit = player == 0 ? null : new CreditTag(player, new Source("test", "credit"));
        }
        ApplyDamage(amount);
    }

    /// <summary>The game's RPC_Damage with Volund's steps in it, as the hooks run them.</summary>
    private void Routed(float amount, float fire = 0)
    {
        var outer = _deliveries.BeginRouted(_victim, _hit);
        bool threw = true;
        try
        {
            var delivery = _deliveries.Next(_victim, _hit);
            float early = _rules.Run(DamageStage.BeforeResistance, Cause(), amount, Ready, delivery);
            if (early > 0)
            {
                if (fire > 0)
                {
                    delivery = _deliveries.Get(_victim, _hit);
                    _rules.RunSplitTotal(Cause(), new DamageSplit(fire, 0, 0), Ready, delivery.SplitPayment ??= new DamageDelivery(), delivery);
                }
                ApplyDamage(early);
                _beforeCheckpoint?.Invoke();
                if (_owned)
                {
                    _deliveries.StatusDamageReached(_victim, _hit);
                    _effects?.Invoke();
                }
            }
            threw = false;
        }
        finally { _deliveries.EndRouted(_victim, _hit, outer, threw, _guard, _ => { }); }
    }

    private static Action Once(Action action)
    {
        bool done = false;
        return () =>
        {
            if (done) return;
            done = true;
            action();
        };
    }

    private void Watch(DamageStage stage = DamageStage.Final) => _rules.Add(new Source("test", "watch " + stage), stage, (cause, _) =>
    {
        _ruled.Add(cause);
        return DamageChange.Keep;
    });

    private void PayHalf(DamageStage stage) => _rules.Add(new Source("test", "pay " + stage), stage, (cause, amount) =>
    {
        string name = $"{stage} {_ruled.Count(c => c.Split.Total > 0) + 1}";
        _ruled.Add(cause);
        return DamageChange.Paid(amount / 2, () => true, applied => _payers.Add(name + (applied ? " applied" : " not applied")));
    });

    [Fact]
    public void TheSameHitAppliedAgainIsANewHitWithItsOwnMarkerAndCredit()
    {
        Watch();
        TryDamage(5, "first", 1);
        TryDamage(5, "second", 2);
        TryDamage(5);
        ApplyDamage(5);
        Assert.Equal(80, _health);
        Assert.Equal(new[] { ("first", 1L), ("second", 2L), (null, 0L), (null, 0L) }, _ruled.Select(c => (c.Marker, c.CreditPlayerId)));
        Assert.Equal(4, _ruled.Select(c => c.HitId).Distinct().Count());
    }

    [Fact]
    public void ARoutedHitSentAgainAsksEveryStageAgain()
    {
        var stages = new[] { DamageStage.BeforeResistance, DamageStage.BeforeStatusDamage, DamageStage.Final };
        var asked = new List<(DamageStage Stage, Guid Hit)>();
        foreach (var stage in stages)
            _rules.Add(new Source("test", "ask " + stage), stage, (cause, _) =>
            {
                asked.Add((stage, cause.HitId));
                return DamageChange.Keep;
            });
        Routed(5, 40);
        Routed(5, 40);
        Assert.Equal(90, _health);
        Assert.Equal(stages.Concat(stages), asked.Select(a => a.Stage));
        Assert.Equal(new[] { 3, 3 }, asked.GroupBy(a => a.Hit).Select(g => g.Count()));
    }

    [Fact]
    public void ADirectHitSentAgainAsksTheFinalRuleAgain()
    {
        Watch();
        ApplyDamage(5);
        ApplyDamage(5);
        Assert.Equal(90, _health);
        Assert.Equal(2, _ruled.Select(c => c.HitId).Distinct().Count());
    }

    [Fact]
    public void ARuleThatPaysToStopAHitPaysForEachApplication()
    {
        int paid = 0;
        _rules.Add(new Source("test", "stop"), DamageStage.Final, (_, _) => DamageChange.Paid(0, () => { paid++; return true; },
            applied => _payers.Add(applied ? "applied" : "not applied")));
        ApplyDamage(5);
        ApplyDamage(5);
        Assert.Equal(100, _health);
        Assert.Equal(2, paid);
        Assert.Equal(new[] { "applied", "applied" }, _payers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSameHitFromInsideItsReceiptIsBlocked(bool throws)
    {
        int again = 0;
        _rules.Add(new Source("test", "receipt"), DamageStage.Final, (cause, amount) =>
        {
            _ruled.Add(cause);
            return DamageChange.Paid(amount / 2, () => true, _ =>
            {
                again++;
                ApplyDamage(30);
                if (throws) throw new InvalidOperationException("receipt");
            });
        });
        ApplyDamage(10);
        Assert.Equal((95f, 1, 1), (_health, again, _ruled.Count));
        ApplyDamage(10);
        Assert.Equal((90f, 2, 2), (_health, again, _ruled.Count));
        Assert.Equal(2, _ruled.Select(c => c.HitId).Distinct().Count());
    }

    [Theory]
    [InlineData(DamageStage.BeforeResistance)]
    [InlineData(DamageStage.BeforeStatusDamage)]
    [InlineData(DamageStage.Final)]
    public void TheSameHitFromInsideARuleIsBlocked(DamageStage stage)
    {
        var ids = new List<Guid>();
        _rules.Add(new Source("test", "nested"), stage, (cause, _) =>
        {
            ids.Add(_deliveries.Get(_victim, _hit).Id);
            ApplyDamage(50);
            ids.Add(_deliveries.Get(_victim, _hit).Id);
            return DamageChange.Keep;
        });
        Routed(5, 1);
        Assert.Equal(95, _health);
        Assert.Equal(2, ids.Count);
        Assert.Single(ids.Distinct());
    }

    [Fact]
    public void TheSameHitDuringItsApplicationIsBlockedAndLeavesItsMarkerAndCredit()
    {
        _duringWrite = Once(() => TryDamage(5, "inner", 2));
        TryDamage(100, "outer", 1);
        Assert.Equal("outer", Assert.Single(_reports).Lethal.Marker);
        Assert.Equal(1, _deliveries.Get(_victim, _hit).Credit?.PlayerId);
    }

    [Fact]
    public void ARoutedHitAbsorbedBeforeItsApplicationIsRuledAgain()
    {
        _rules.Add(new Source("test", "absorb"), DamageStage.BeforeResistance, (cause, _) =>
        {
            _ruled.Add(cause);
            return _ruled.Count == 1 ? DamageChange.Replace(0) : DamageChange.Keep;
        });
        Routed(5);
        Assert.Equal(100, _health);
        Routed(5);
        Assert.Equal(95, _health);
        Assert.Equal(2, _ruled.Select(c => c.HitId).Distinct().Count());
    }

    [Fact]
    public void EachPaidApplicationOfTheSameHitIsSettledOnce()
    {
        PayHalf(DamageStage.Final);
        TryDamage(10);
        TryDamage(10);
        Assert.Equal(90, _health);
        Assert.Equal(new[] { "Final 1 applied", "Final 1 applied" }, _payers);
    }

    [Theory]
    [InlineData(false, false, " applied")]
    [InlineData(false, true, " applied")]
    [InlineData(true, false, " not applied")]
    public void AnOpenStatusPaymentIsAnsweredOnceWhenItsHitIsAppliedAgain(bool loseOwner, bool inEffects, string answer)
    {
        PayHalf(DamageStage.BeforeStatusDamage);
        Action again = Once(() => { TryDamage(5); _owned = !loseOwner; });
        if (inEffects) _effects = again;
        else _beforeCheckpoint = again;
        Routed(5, 40);
        Assert.Equal(90, _health);
        Assert.Equal(new[] { DamageStage.BeforeStatusDamage + " 1" + answer }, _payers);
        TryDamage(5);
        _owned = true;
        Routed(5, 40);
        Assert.Equal(2, _payers.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOpenStatusPaymentIsAnsweredWhenTheHitIsSentAgainAndThrows(bool begun)
    {
        PayHalf(DamageStage.BeforeStatusDamage);
        _effects = Once(() =>
        {
            if (begun)
            {
                _duringWrite = () => throw new InvalidOperationException("other mod");
                Assert.Throws<InvalidOperationException>(() => TryDamage(5));
            }
            else _deliveries.Next(_victim, _hit).Marker = "not begun";
            _deliveries.DropFailed(_victim, _hit);
            Assert.Null(_deliveries.Get(_victim, _hit).Marker);
        });
        Routed(5, 40);
        Assert.Equal(new[] { DamageStage.BeforeStatusDamage + " 1 applied" }, _payers);
    }

    [Fact]
    public void ARoutedHitInsideItsOwnRoutedCallAnswersOnlyItsOwnPayment()
    {
        PayHalf(DamageStage.BeforeStatusDamage);
        _beforeCheckpoint = Once(() =>
        {
            Routed(5, 20);
            Assert.Equal(new[] { DamageStage.BeforeStatusDamage + " 2 applied" }, _payers);
            _owned = false;
        });
        Routed(5, 40);
        Assert.Equal(new[] { DamageStage.BeforeStatusDamage + " 2 applied", DamageStage.BeforeStatusDamage + " 1 not applied" }, _payers);
    }

    [Fact]
    public void ALethalHitAppliedTwiceGivesOneReportAndASecondOnlyAfterARecovery()
    {
        TryDamage(1000, "first");
        string death = _death;
        TryDamage(1000, "second");
        ApplyDamage(1000);
        Assert.Equal("first", Assert.Single(_reports).Lethal.Marker);
        Assert.Equal(death, _death);
        SetHealth(100);
        TryDamage(1000, "third");
        Assert.Equal(new[] { "first", "third" }, _reports.Select(r => r.Lethal.Marker));
        Assert.Equal(2, _reports.Select(r => r.KillId).Distinct().Count());
    }

    [Fact]
    public void OnlyWhatPreparesOrBeginsAnApplicationAsksForTheNextDelivery()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var callers = dll.GetTypes().Where(t => t.FullName.StartsWith("Volund.Health", StringComparison.Ordinal)).SelectMany(t => t.Methods)
            .Where(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference { Name: "Next" } r && r.DeclaringType.Name == "DamageDeliveries`2"))
            .Select(m => m.Name.StartsWith('<') ? m.Name.Substring(1, m.Name.IndexOf('>') - 1) : m.Name).Distinct().OrderBy(n => n, StringComparer.Ordinal);
        Assert.Equal(new[] { "BeginApply", "DecodeStatus", "Early", "MarkTick", "Submit" }, callers);
    }
}

public class LethalWriteTests
{
    private readonly CreditLedger _ledger = new();
    private readonly List<KillReport> _reports = new();
    private string _record = "";
    private float _health = 100, _remembered = 100;

    private static string Record(Guid id) => $"{id:N}|Hit|0:0|0|";

    private KillReport ReadKill() => LethalHit.TryRead(_record, out var lethal) ? _ledger.Report(lethal) : null;

    private void ForgetDeath()
    {
        _record = "";
        _ledger.Recover();
    }

    /// <summary>The game's SetHealth, which skips a value equal to the last one this machine wrote.</summary>
    private void SetHealth(float health)
    {
        if (health.Equals(_remembered)) return;
        _remembered = _health = health;
    }

    /// <summary>The write in the game's ApplyDamage with Volund's steps around it; the prefix and postfix are another mod's.</summary>
    private Guid Hit(float amount, Func<float, float> prefix = null, Action postfix = null, long player = 0)
    {
        var id = Guid.NewGuid();
        float before = _health;
        if (before > 0 && LethalWrite.DropEarlierDeath(this, _record, t => t.ForgetDeath())) _remembered = _health;
        SetHealth(Math.Max(0, prefix == null ? _health - amount : prefix(_health - amount)));
        postfix?.Invoke();
        if (before > 0 && LethalWrite.Records(_health, _record)) _record = Record(id);
        if (!(_health < before)) return id;
        _ledger.Add(player, default, ContributionKind.Hit, "", "", "", 0, before - _health);
        if (_record != Record(id)) return id;
        _ledger.Freeze(id, new Volund.Contracts.ObjectKey(1, 1), 0, 0, 0, default);
        if (ReadKill() is { } report) _reports.Add(report);
        return id;
    }

    [Fact]
    public void AWriteLoweredToZeroIsReported()
    {
        _health = 10;
        var id = Hit(7, left => left <= 5 ? 0 : left);
        Assert.Equal(id, Assert.Single(_reports).KillId);
        Assert.Equal(id, ReadKill().KillId);
    }

    [Fact]
    public void AWriteRaisedAboveZeroIsNotReported()
    {
        Hit(1000, left => left <= 0 ? 5 : left);
        Assert.Equal(5, _health);
        Assert.Empty(_reports);
        Assert.Empty(_record);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeathRecordedDuringTheWriteStays(bool olderRecord)
    {
        if (olderRecord) _record = Record(Guid.NewGuid());
        Guid inner = default;
        var outer = Hit(5, postfix: () => inner = Hit(1000));
        Assert.NotEqual(outer, inner);
        Assert.Equal(inner, Assert.Single(_reports).KillId);
        Assert.Equal(inner, ReadKill().KillId);
    }

    [Fact]
    public void ALifeAfterARecordedDeathHasAReportOfItsOwnHits()
    {
        var first = Hit(1000, player: 1);
        _health = 100;
        Hit(60, player: 2);
        Assert.Empty(_record);
        var second = Hit(60, player: 3);
        Assert.Equal(new[] { first, second }, _reports.Select(r => r.KillId));
        Assert.Equal(new[] { (2L, 60f, 1), (3L, 40f, 1) }, _reports[1].Contributions.Select(c => (c.PlayerId, c.Damage, c.Count)));
        Assert.Equal(second, ReadKill().KillId);
    }

    [Fact]
    public void OneBlowKillsAVictimWhoseHealthWasRestored()
    {
        var first = Hit(1000, player: 1);
        _health = 7;
        var second = Hit(1000, player: 2);
        Assert.Equal(0, _health);
        Assert.Equal(new[] { first, second }, _reports.Select(r => r.KillId));
        Assert.Equal((2L, 7f, 1), _reports[1].Contributions.Select(c => (c.PlayerId, c.Damage, c.Count)).Single());
        Assert.Equal(second, ReadKill().KillId);
    }

    [Fact]
    public void ADeathThatRecoveredDuringTheWriteDoesNotHideTheNext()
    {
        var id = Hit(1000, postfix: () =>
        {
            SetHealth(50);
            Hit(1000);
            SetHealth(50);
            ForgetDeath();
            SetHealth(0);
        });
        Assert.Equal(2, _reports.Count);
        Assert.Equal(id, ReadKill().KillId);
    }

    [Fact]
    public void AHitOnTheDeadKeepsTheRecord()
    {
        var id = Hit(1000);
        Hit(1000);
        Assert.Equal(id, Assert.Single(_reports).KillId);
        Assert.Equal(id, ReadKill().KillId);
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
        Assert.True(delivery.Ended);
        delivery.Settle(guard, _ => { });
        Assert.Equal(new[] { "first True", "second True", "third True" }, answers);
        Assert.False(guard.InCallback);
    }

    [Theory]
    [InlineData(DamageStage.Final, 1)]
    [InlineData(DamageStage.Final, 2)]
    [InlineData(DamageStage.FallBeforeShields, 1)]
    [InlineData(DamageStage.FallBeforeShields, 2)]
    [InlineData(DamageStage.BeforeStatusDamage, 1)]
    [InlineData(DamageStage.BeforeStatusDamage, 2)]
    public void APayerIsToldNotAppliedOnceWhenTheCheckAfterADebitThrows(DamageStage stage, int rules)
    {
        var guard = new CallbackGuard(_ => { });
        var set = new DamageRules(guard, _ => { });
        var answers = new List<string>();
        int debits = 0;
        for (int i = 1; i <= rules; i++)
        {
            string payer = "payer " + i;
            set.Add(new Source("test", payer), stage, (_, amount) =>
                DamageChange.Paid(amount / 2, () => { debits++; return true; }, applied => answers.Add(payer + " " + applied)));
        }
        var delivery = new DamageDelivery();
        var split = new DamageSplit(40, 0, 0);
        Assert.Throws<InvalidOperationException>(() => set.Run(stage, new DamageCause(new object(), null, "Hit", 0, false), 40,
            _ => debits < rules ? true : throw new InvalidOperationException("other mod"), delivery, stage == DamageStage.BeforeStatusDamage ? split : null));
        Assert.Equal(rules, debits);
        Assert.False(delivery.Ruling);
        delivery.Applied = true;
        delivery.Settle(guard, _ => { });
        delivery.Settle(guard, _ => { });
        Assert.Equal(Enumerable.Range(1, rules).Select(i => $"payer {i} False"), answers);
    }

    [Theory]
    [InlineData(DamageStage.FallBeforeShields, true)]
    [InlineData(DamageStage.Final, true)]
    [InlineData(DamageStage.BeforeStatusDamage, true)]
    [InlineData(DamageStage.Final, false)]
    public void APayerIsToldNotAppliedOnceWhenWorkQueuedInItsDebitThrows(DamageStage stage, bool pays)
    {
        var guard = new CallbackGuard(_ => { });
        var set = new DamageRules(guard, _ => { });
        var answers = new List<bool>();
        int debits = 0;
        set.Add(new Source("test", "payer"), stage, (_, amount) => DamageChange.Paid(amount / 2, () =>
        {
            debits++;
            guard.WhenIdle(() => throw new InvalidOperationException("other mod"));
            return pays;
        }, answers.Add));
        var delivery = new DamageDelivery();
        var split = new DamageSplit(40, 0, 0);
        Assert.Throws<InvalidOperationException>(() => set.Run(stage, new DamageCause(new object(), null, "Hit", 0, false), 40,
            _ => true, delivery, stage == DamageStage.BeforeStatusDamage ? split : null));
        Assert.Equal(1, debits);
        Assert.False(delivery.Ruling);
        delivery.Applied = true;
        delivery.Settle(guard, _ => { });
        delivery.Settle(guard, _ => { });
        Assert.Equal(pays ? new[] { false } : Array.Empty<bool>(), answers);
    }

    [Fact]
    public void ARuleThatThrowsBesideAPaymentLeavesItsAnswer()
    {
        var log = new List<string>();
        var guard = new CallbackGuard(_ => { });
        var rules = new DamageRules(guard, log.Add);
        var answers = new List<bool>();
        rules.Add(new Source("a", "pays"), DamageStage.Final, (_, amount) => DamageChange.Paid(amount / 2, () => true, answers.Add));
        rules.Add(new Source("b", "throws"), DamageStage.Final, (_, _) => throw new InvalidOperationException("rule"));
        rules.Add(new Source("c", "debit throws"), DamageStage.Final, (_, amount) => DamageChange.Paid(amount / 2, () => throw new InvalidOperationException("debit")));
        var delivery = new DamageDelivery();
        Assert.Equal(20, rules.Run(DamageStage.Final, default, 40, _ => true, delivery));
        Assert.Equal(2, log.Count);
        delivery.Applied = true;
        delivery.Settle(guard, log.Add);
        Assert.Equal(new[] { true }, answers);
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
