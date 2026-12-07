namespace Volund.Testing.Tests;

public class HealthKitTests
{
    private static readonly Source Source = new("test", "health");

    [Fact]
    public void NestedVanillaHitLandsWithoutReenteringAndReplayCannotDebit()
    {
        var kit = new HealthKit();
        int calls = 0;
        var receipts = new List<bool>();
        var id = new object();
        kit.Intercept(Source, DamageStage.Final, (_, _) =>
        {
            calls++;
            kit.Hit("Impact", 3);
            return DamageChange.Paid(2, () => true, receipts.Add);
        });
        Assert.Equal(2, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(0, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(95, kit.Health);
        Assert.Equal(1, calls);
        Assert.Equal(new[] { true }, receipts);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void EveryAcceptedPayerReceivesTheOutcomeOnce(bool loseOwner, bool destroy)
    {
        var kit = new HealthKit();
        var results = new List<(string, bool, float)>();
        void Receipt(string name, bool applied) => results.Add((name, applied, kit.Health));
        kit.Intercept(new Source("a", "first"), DamageStage.Final, (_, _) =>
            DamageChange.Paid(6, () => true, applied => Receipt("first", applied)));
        kit.Intercept(new Source("b", "second"), DamageStage.Final, (_, _) =>
            DamageChange.Paid(3, () =>
            {
                kit.Owned = !loseOwner;
                kit.Exists = !destroy;
                return true;
            }, applied => Receipt("second", applied)));
        bool landed = !loseOwner && !destroy;
        float hp = landed ? 97 : 100;
        kit.Hit("Impact", 10);
        Assert.Equal(new[] { ("first", landed, hp), ("second", landed, hp) }, results);
    }

    [Fact]
    public void ShieldThatAbsorbsTheRemainingFallStillSettlesTheAcceptedDebit()
    {
        var kit = new HealthKit();
        var receipts = new List<bool>();
        kit.Intercept(Source, DamageStage.FallBeforeShields, (_, _) => DamageChange.Paid(5, () => true, receipts.Add));
        Assert.Equal(0, kit.Hit("Fall", 10, retained: 0));
        Assert.Equal(new[] { true }, receipts);
    }

    [Fact]
    public void SplitHitPaidInFullReturnsNoPartAndSettlesTrue()
    {
        var kit = new HealthKit();
        var receipts = new List<bool>();
        int debits = 0;
        kit.Intercept(Source, DamageStage.BeforeStatusDamage, (_, _) => DamageChange.Paid(0, () => { debits++; return true; }, receipts.Add));
        Assert.Equal(default, kit.SplitHit("EnemyHit", new DamageSplit(40, 0, 0)));
        Assert.Equal(1, debits);
        Assert.Equal(new[] { true }, receipts);
        Assert.Equal(100, kit.Health);
    }

    [Fact]
    public void SplitHitPaidInPartHalvesEachPart()
    {
        var kit = new HealthKit();
        kit.Intercept(Source, DamageStage.BeforeStatusDamage, (cause, amount) =>
        {
            Assert.Equal(60, amount);
            Assert.Equal(60, cause.Split.Total);
            return DamageChange.Paid(amount / 2, () => true);
        });
        Assert.Equal(new DamageSplit(15, 5, 10), kit.SplitHit("EnemyHit", new DamageSplit(30, 10, 20)));
    }

    [Fact]
    public void ALaterSplitRuleReceivesItsOwnSplitTotal()
    {
        var kit = new HealthKit();
        var seen = new List<(float Amount, float Total)>();
        DamageChange Rule(DamageCause cause, float amount)
        {
            seen.Add((amount, cause.Split.Total));
            return seen.Count == 1 ? DamageChange.Replace(1) : DamageChange.Keep;
        }
        kit.Intercept(new Source("a", "first"), DamageStage.BeforeStatusDamage, Rule);
        kit.Intercept(new Source("b", "second"), DamageStage.BeforeStatusDamage, Rule);
        kit.SplitHit("EnemyHit", new DamageSplit(1, 6, 0));
        Assert.Equal(2, seen.Count);
        Assert.All(seen, s => Assert.Equal(s.Total, s.Amount));
    }

    [Fact]
    public void AnEmptySplitOfferLeavesTheHitsSplitUnspent()
    {
        var kit = new HealthKit();
        var id = new object();
        int calls = 0;
        kit.Intercept(Source, DamageStage.BeforeStatusDamage, (_, amount) => { calls++; return DamageChange.Replace(amount / 2); });
        Assert.Equal(default, kit.SplitHit("EnemyHit", default, identity: id));
        Assert.Equal(new DamageSplit(5, 0, 0), kit.SplitHit("EnemyHit", new DamageSplit(10, 0, 0), identity: id));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void SplitHitOffersPoisonRemainderUnchanged()
    {
        var kit = new HealthKit();
        kit.Intercept(Source, DamageStage.BeforeStatusDamage, (cause, amount) =>
        {
            Assert.Equal(25, cause.Split.PoisonRemaining);
            return DamageChange.Paid(amount / 4, () => true);
        });
        Assert.Equal(new DamageSplit(0, 0, 20, 25), kit.SplitHit("EnemyHit", new DamageSplit(0, 0, 80, 25)));
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.SplitHit("EnemyHit", new DamageSplit(0, 0, 80, float.NaN)));
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.SplitHit("EnemyHit", new DamageSplit(-1, 0, 0)));
    }

    [Fact]
    public void SplitHitOwnerLostDuringDebitSettlesFalse()
    {
        var kit = new HealthKit();
        var receipts = new List<bool>();
        kit.Intercept(Source, DamageStage.BeforeStatusDamage, (_, _) => DamageChange.Paid(10, () =>
        {
            kit.Owned = false;
            return true;
        }, receipts.Add));
        Assert.Equal(default, kit.SplitHit("EnemyHit", new DamageSplit(40, 0, 0)));
        Assert.Equal(new[] { false }, receipts);
        Assert.Equal(default, kit.SplitHit("EnemyHit", new DamageSplit(40, 0, 0)));
    }

    [Fact]
    public void SplitHitAndHitWithOneIdentityDebitIndependently()
    {
        var kit = new HealthKit();
        var id = new object();
        var hitIds = new List<Guid>();
        int debits = 0;
        DamageChange Pay(DamageCause cause, float amount)
        {
            hitIds.Add(cause.HitId);
            return DamageChange.Paid(amount / 2, () => { debits++; return true; });
        }
        kit.Intercept(Source, DamageStage.BeforeStatusDamage, Pay);
        kit.Intercept(new Source("test", "final"), DamageStage.Final, Pay);
        Assert.Equal(new DamageSplit(20, 0, 0), kit.SplitHit("EnemyHit", new DamageSplit(40, 0, 0), identity: id));
        Assert.Equal(5, kit.Hit("EnemyHit", 10, identity: id));
        Assert.Equal(2, debits);
        Assert.Single(hitIds.Distinct());
        Assert.Equal(default, kit.SplitHit("EnemyHit", new DamageSplit(40, 0, 0), identity: id));
        Assert.Equal(2, debits);
    }
}
