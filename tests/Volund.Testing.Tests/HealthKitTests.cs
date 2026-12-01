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
}
