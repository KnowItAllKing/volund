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
        // A recorded fault lasts for the session; leave none behind for the next test.
        finally { ServiceStates.Reset(Volund.Registry.Catalog.Main.Services.Select(s => s.Id)); }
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
