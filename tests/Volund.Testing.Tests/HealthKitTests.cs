namespace Volund.Testing.Tests;

public class HealthKitTests
{
    private static readonly Source Source = new("test", "health");

    [Fact]
    public void NestedVanillaHitLandsWithoutReenteringAndTheSameIdentityIsANewHitOnceItEnded()
    {
        var kit = new HealthKit();
        var ids = new List<Guid>();
        var receipts = new List<bool>();
        var id = new object();
        kit.Intercept(Source, DamageStage.Final, (cause, _) =>
        {
            ids.Add(cause.HitId);
            kit.Hit("Impact", 3);
            return DamageChange.Paid(2, () => true, receipts.Add);
        });
        Assert.Equal(2, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(95, kit.Health);
        Assert.Equal(2, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(90, kit.Health);
        Assert.Equal(2, ids.Distinct().Count());
        Assert.Equal(2, ids.Count);
        Assert.Equal(new[] { true, true }, receipts);
    }

    [Theory]
    [InlineData(DamageStage.BeforeResistance, true)]
    [InlineData(DamageStage.BeforeResistance, false)]
    [InlineData(DamageStage.Final, true)]
    [InlineData(DamageStage.Final, false)]
    public void TheSameIdentityFromInsideItsOwnHitIsBlocked(DamageStage stage, bool direct)
    {
        var kit = new HealthKit();
        var id = new object();
        var nested = new List<float>();
        kit.Intercept(Source, stage, (_, _) =>
        {
            nested.Add(kit.Hit("Impact", 3, direct: direct, identity: id));
            return DamageChange.Keep;
        });
        Assert.Equal(8, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(8, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(84, kit.Health);
        Assert.Equal(new[] { 0f, 0f }, nested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheSameIdentityFromInsideItsSplitIsBlocked(bool direct)
    {
        var kit = new HealthKit();
        var id = new object();
        var nested = new List<float>();
        kit.Intercept(Source, DamageStage.BeforeStatusDamage, (_, _) =>
        {
            nested.Add(kit.Hit("Impact", 3, direct: direct, identity: id));
            return DamageChange.Keep;
        });
        Assert.Equal(new DamageSplit(10, 0, 0), kit.SplitHit("Impact", new DamageSplit(10, 0, 0), identity: id));
        Assert.Equal(new[] { 0f }, nested);
        Assert.Equal(8, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(92, kit.Health);
    }

    [Fact]
    public void AHitBlockedInsideItsSplitLeavesEveryStageToTheRealOne()
    {
        var kit = new HealthKit();
        var id = new object();
        var asked = new List<DamageStage>();
        foreach (var stage in new[] { DamageStage.BeforeResistance, DamageStage.Final })
            kit.Intercept(Source, stage, (_, _) => { asked.Add(stage); return DamageChange.Keep; });
        kit.Intercept(Source, DamageStage.BeforeStatusDamage, (_, _) => { kit.Hit("Impact", 3, identity: id); return DamageChange.Keep; });
        kit.SplitHit("Impact", new DamageSplit(10, 0, 0), identity: id);
        Assert.Empty(asked);
        Assert.Equal(8, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(new[] { DamageStage.BeforeResistance, DamageStage.Final }, asked);
    }

    [Fact]
    public void TheSameIdentityFromInsideItsReceiptIsBlocked()
    {
        var kit = new HealthKit();
        var id = new object();
        var nested = new List<float>();
        kit.Intercept(Source, DamageStage.Final, (_, amount) => DamageChange.Paid(amount / 2, () => true,
            _ => nested.Add(kit.Hit("Impact", 30, identity: id))));
        Assert.Equal(4, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(new[] { 0f }, nested);
        Assert.Equal(4, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(92, kit.Health);
    }

    [Fact]
    public void ARuleThatPaysToStopAHitPaysForEachHitOfOneIdentity()
    {
        var kit = new HealthKit();
        var id = new object();
        int paid = 0;
        var receipts = new List<bool>();
        kit.Intercept(Source, DamageStage.Final, (_, _) => DamageChange.Paid(0, () => { paid++; return true; }, receipts.Add));
        Assert.Equal(0, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(0, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(100, kit.Health);
        Assert.Equal(2, paid);
        Assert.Equal(new[] { true, true }, receipts);
    }

    [Fact]
    public void AnIdentityAbsorbedBeforeItLandedIsRuledAgain()
    {
        var kit = new HealthKit();
        var id = new object();
        var ids = new List<Guid>();
        kit.Intercept(Source, DamageStage.BeforeResistance, (cause, _) =>
        {
            ids.Add(cause.HitId);
            return ids.Count == 1 ? DamageChange.Replace(0) : DamageChange.Keep;
        });
        Assert.Equal(0, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(8, kit.Hit("Impact", 8, identity: id));
        Assert.Equal(2, ids.Distinct().Count());
    }

    [Fact]
    public void EachHitOfOneIdentityHasItsOwnCreditAndOneKill()
    {
        var kit = new HealthKit { Victim = new Volund.Contracts.ObjectKey(1, 1) };
        var id = new object();
        CreditTag Tag(long player) => new(player, new Source("test", "credit"), "mark" + player);
        Assert.Equal(60, kit.HitWithCredit("Impact", 60, Tag(1), identity: id));
        Assert.Equal(40, kit.HitWithCredit("Impact", 60, Tag(2), identity: id));
        var kill = kit.Kill;
        Assert.Equal(new[] { (1L, "mark1", 60f), (2L, "mark2", 40f) }, kill.Contributions.Select(c => (c.PlayerId, c.Marker, c.Damage)));
        Assert.Equal(0, kit.HitWithCredit("Impact", 60, Tag(3), identity: id));
        Assert.Equal(kill.KillId, kit.Kill.KillId);
        Assert.Equal(2, kit.Kill.Contributions.Count);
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
        for (int hits = 1; hits <= 2; hits++)
        {
            Assert.Equal(new DamageSplit(20, 0, 0), kit.SplitHit("EnemyHit", new DamageSplit(40, 0, 0), identity: id));
            Assert.Equal(default, kit.SplitHit("EnemyHit", new DamageSplit(40, 0, 0), identity: id));
            Assert.Equal(5, kit.Hit("EnemyHit", 10, identity: id));
            Assert.Equal(2 * hits, debits);
            Assert.Equal(hits, hitIds.Distinct().Count());
        }
    }

    [Fact]
    public void ASplitAfterAnAbsorbedHitBelongsToANewHit()
    {
        var kit = new HealthKit();
        var id = new object();
        var ids = new List<Guid>();
        kit.Intercept(Source, DamageStage.BeforeStatusDamage, (cause, _) =>
        {
            ids.Add(cause.HitId);
            return DamageChange.Keep;
        });
        kit.Intercept(new Source("test", "absorb"), DamageStage.BeforeResistance, (_, _) => DamageChange.Replace(0));
        var offered = new DamageSplit(40, 0, 0);
        Assert.Equal(offered, kit.SplitHit("EnemyHit", offered, identity: id));
        Assert.Equal(0, kit.Hit("EnemyHit", 10, identity: id));
        Assert.Equal(offered, kit.SplitHit("EnemyHit", offered, identity: id));
        Assert.Equal(2, ids.Distinct().Count());
    }
}
