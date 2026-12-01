using Volund.Testing;

namespace Volund.Tests;

public class EquipmentPaymentTests
{
    [Theory]
    [InlineData(DamageStage.Final, false, 4)]
    [InlineData(DamageStage.Final, true, 10)]
    [InlineData(DamageStage.BeforeResistance, false, 10)]
    public void EquipmentDebitAndSecondRecordPublishTogetherBeforeResidual(DamageStage stage, bool stale, float damage)
    {
        var kit = new ItemsKit();
        var health = new HealthKit(kit);
        kit.Session.Register(new Source("test", "ward"), 1, out var schema);
        var bag = kit.Bag(2);
        var chest = bag.Add(1);
        var helm = bag.Add(1);
        bag.Capture(schema, chest, out var a);
        bag.Capture(schema, helm, out var b);
        kit.Session.Commit(Guid.NewGuid(), a, "10", b, "intact");
        bag.TryEquip(chest, "chest");
        bag.TryEquip(helm, "helmet");
        bag.Capture(schema, chest, out a);
        bag.Capture(schema, helm, out b);
        var edit = new EquipmentEdit(new[] { a, b }, new[] { "4", "cracked" });
        if (stale) helm.Equipped = false;
        int notifications = bag.Notifications;
        string Read(ItemsKit.Stack item)
        {
            bag.Capture(schema, item, out var captured);
            return captured.Value;
        }
        bool paid = damage == 4;
        health.Intercept(new Source("test", "pay", 1), stage, (_, _) => {
            Assert.Equal(ItemResult.Busy, edit.Commit());
            return DamageChange.PaidByEquipment(4, edit);
        });
        health.Intercept(new Source("test", "observe"), DamageStage.Final, (_, amount) => {
            Assert.Equal(damage, amount);
            Assert.Equal(paid ? "4" : "10", Read(chest));
            Assert.Equal(paid ? "cracked" : "intact", Read(helm));
            Assert.Equal(100, health.Health);
            return DamageChange.Keep;
        });
        Assert.Equal(damage, health.Hit("EnemyHit", 10));
        Assert.Empty(health.Warnings);
        Assert.Equal(notifications + (paid ? 1 : 0), bag.Notifications);
        if (paid) Assert.Equal(ItemResult.AlreadyCommitted, edit.Commit());
    }

    [Fact]
    public void FixedStatsFollowSchemaLifetimeAndOptionalFailureLeavesRecordEditsUsable()
    {
        var kit = new ItemsKit();
        kit.Session.Register(new Source("test", "gear"), 1, out var schema);
        Assert.Equal(ItemResult.Ok, kit.Session.SetFixedStats(schema, "gear", 25, 7));
        Assert.True(kit.FixedStats("gear", out var weight, out var armour));
        Assert.Equal(25, weight);
        Assert.Equal(7, armour);
        kit.SetFixedStatsAvailable(false);
        Assert.False(kit.FixedStats("gear", out _, out _));
        Assert.Equal(ItemResult.Unusable, kit.Session.SetFixedStats(schema, "gear", 1, 1));
        var bag = kit.Bag(1);
        var piece = bag.Add(1);
        bag.Capture(schema, piece, out var snapshot);
        Assert.Equal(ItemResult.Ok, kit.Session.Commit(Guid.NewGuid(), snapshot, "saved"));
        kit.SetFixedStatsAvailable(true);
        schema.Dispose();
        Assert.False(kit.FixedStats("gear", out _, out _));
    }
}
