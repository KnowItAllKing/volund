using System.Numerics;
using Volund.Testing;

namespace Volund.Tests;

public class RecordPersistenceTests
{
    private static readonly Source Source = new("sample", "rows");
    private static void Grant(RecordScope scope, byte value) =>
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new[] { value }));
    private static byte Read(RecordScope scope)
    {
        Assert.True(scope.TryRead(RecordSubject.World, out var result));
        return Assert.Single(result.Bytes);
    }
    private static KitObject CopyObject(NetKit kit, KitObject template)
    {
        var copy = kit.Spawn(template.Prefab, template.Position, null);
        foreach (var field in template.Data) copy.Data.Add(field.Key, (byte[])field.Value.Clone());
        return copy;
    }

    [Fact]
    public void SweepUsesPrefabAndSavedPositionIndependentlyOfListMembership()
    {
        var kit = new NetKit(0);
        Grant(kit.Server.Records(Source), 7);
        kit.SaveWorld();
        var row = kit.RecordVehicle(0);
        var duplicate = CopyObject(kit, row);
        duplicate.IndexedPosition = Vector3.Zero;
        var wrongPosition = kit.Spawn(row.Prefab, Vector3.Zero, null);
        var wrongPrefab = kit.Spawn("other", row.Position + Vector3.UnitX * 31, null);
        wrongPrefab.IndexedPosition = Vector3.Zero;
        var ordinary = kit.Spawn("ordinary", row.Position + Vector3.UnitX * 32, null);
        ordinary.IndexedPosition = row.Position;
        kit.SaveWorld();
        Assert.Null(kit.Find(duplicate.Key));
        Assert.Null(kit.Find(wrongPosition.Key));
        Assert.Null(kit.Find(wrongPrefab.Key));
        Assert.Same(ordinary, kit.Find(ordinary.Key));
        kit.CrashServer();
        Assert.Equal(7, Read(kit.Server.Records(Source)));
        Assert.Equal(1, kit.RecordVehicleCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AmbiguousOrUndecodableSavedObjectCannotDisableOtherRecords(bool corrupt)
    {
        var kit = new NetKit(0);
        Grant(kit.Server.Records(Source), 6);
        var other = new Source("other", "rows");
        Grant(kit.Server.Records(other), 9);
        kit.SaveWorld();
        kit.RecordProtectionAvailable = false;
        kit.CrashServer();
        var template = kit.RecordVehicle(0);
        var duplicate = CopyObject(kit, template);
        if (corrupt) duplicate.Data["payload"] = new byte[] { 255 };
        kit.SaveWorld();
        kit.RecordProtectionAvailable = true;
        kit.CrashServer();
        var scope = kit.Server.Records(Source);
        Assert.True(scope.Ready);
        Assert.Equal(9, Read(kit.Server.Records(other)));
        Assert.Equal(6, Read(scope));
        Assert.Single(kit.Trace, e => e.Data.Contains("set aside"));
        Assert.Single(kit.Trace, e => e.Data.Contains(corrupt ? "(undecodable)" : "(duplicate)"));
        kit.RestartServer();
        Assert.Equal(2, kit.RecordVehicleCount);
        Assert.Equal(9, Read(kit.Server.Records(other)));
        Assert.Single(kit.Trace, e => e.Data.Contains("set aside"));
    }

    [Fact]
    public void ConflictingSavedLatchHoldersAreQuarantinedTogether()
    {
        var kit = new NetKit(0);
        var scope = kit.Server.Records(Source);
        Assert.Equal(LatchState.Latched, scope.TryLatch("k", 5).State);
        kit.SaveWorld();
        kit.RecordProtectionAvailable = false;
        kit.CrashServer();
        var extra = CopyObject(kit, kit.RecordVehicle(0));
        extra.Data["player"] = BitConverter.GetBytes(11L);
        kit.SaveWorld();
        kit.RecordProtectionAvailable = true;
        kit.CrashServer();
        scope = kit.Server.Records(Source);
        Assert.True(scope.Ready);
        Assert.Equal(LatchState.Latched, scope.TryLatch("k", 99).State);
        kit.RestartServer();
        Assert.Equal(1, kit.RecordVehicleCount);
        var answer = kit.Server.Records(Source).TryLatch("k", 7);
        Assert.Equal(LatchState.AlreadyLatched, answer.State);
        Assert.Equal(99, answer.Holder);
    }

    [Fact]
    public void UnchangedPayloadIsReusedAndExternalArrayEditsAreRepaired()
    {
        var kit = new NetKit(0);
        var scope = kit.Server.Records(Source);
        Grant(scope, 1);
        kit.SaveWorld();
        var v = kit.RecordVehicle(0);
        var bytes = v.Data["payload"];
        kit.SaveWorld();
        Assert.Same(bytes, v.Data["payload"]);
        bytes[^1] = 3;
        Assert.Equal(1, Read(scope));
        kit.SaveWorld();
        Assert.Equal(1, v.Data["payload"][^1]);
        Grant(scope, 2);
        kit.SaveWorld();
        Assert.Equal(2, v.Data["payload"][^1]);
        kit.CrashServer();
        Assert.Equal(2, Read(kit.Server.Records(Source)));
    }

    [Fact]
    public void AClientSpawnIsSavedOnlyAfterTheServerReceivesIt()
    {
        var kit = new NetKit(1);
        var client = kit.Clients[0];
        var item = kit.Spawn("item", Vector3.UnitY, client);
        kit.SetData(item, client, "v", new byte[] { 4 });
        Assert.Null(item.PositionSeenBy(kit.Server));
        int before = kit.SaveWorld();

        Assert.True(kit.RunUntil(() => item.DataSeenBy(kit.Server, "v") != null, 3));
        Assert.Equal(Vector3.UnitY, item.PositionSeenBy(kit.Server));
        kit.SetPosition(item, client, Vector3.UnitX);
        kit.SetData(item, client, "v", new byte[] { 5 });
        kit.SaveWorld();

        kit.CrashServer();
        Assert.Equal(Vector3.UnitY, item.PositionSeenBy(kit.Server));
        Assert.Equal(new byte[] { 4 }, item.DataSeenBy(kit.Server, "v"));
        kit.RestoreBackup(before);
        Assert.Null(item.PositionSeenBy(kit.Server));
        Assert.NotSame(item, kit.Find(item.Key));
    }

    [Fact]
    public void RestartCrashAndRestoreUseOneSnapshotForObjectsAndRecords()
    {
        var kit = new NetKit(0);
        var item = kit.Spawn("item", Vector3.UnitY, null);
        item.Data["v"] = new byte[] { 4 };
        var scope = kit.Server.Records(Source);
        Grant(scope, 1);
        int backup = kit.SaveWorld();
        Grant(scope, 2);
        item.Data["v"][0] = 5;
        kit.RestartServer();
        Assert.Equal(2, Read(kit.Server.Records(Source)));
        Assert.Equal(5, item.Data["v"][0]);
        Grant(kit.Server.Records(new Source("extra", "rows")), 3);
        item.Position = Vector3.UnitX;
        item.Data["v"][0] = 6;
        var transient = kit.Spawn("unsaved", Vector3.Zero, null);
        kit.CrashServer();
        Assert.Null(kit.Find(transient.Key));
        Assert.False(kit.Server.Records(new Source("extra", "rows")).TryRead(RecordSubject.World, out _));
        Assert.Equal(Vector3.UnitY, item.Position);
        Assert.Equal(5, item.Data["v"][0]);
        kit.RestoreBackup(backup);
        Assert.Equal(1, Read(kit.Server.Records(Source)));
        Assert.Equal(4, item.Data["v"][0]);
    }

    [Fact]
    public void ASessionWithoutTheScopeKeepsItsRecordsAndLatches()
    {
        var kit = new NetKit(1);
        Assert.True(kit.RunUntilServerHasCharacters());
        var character = RecordSubject.Character(kit.Clients[0].ReportedPlayerId);
        var grants = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, grants[0], _ => new byte[] { 3 }));
        Assert.Equal(RecordWrite.Applied, scope.TryApply(character, grants[1], _ => new byte[] { 4 }));
        Assert.Equal(LatchState.Latched, scope.TryLatch("gate", 42).State);
        kit.RestartServer();
        string[] Saved() => Enumerable.Range(0, kit.RecordVehicleCount).Select(kit.RecordVehicle).Select(v => v.Key + " " +
            string.Join(" ", v.Data.OrderBy(f => f.Key).Select(f => f.Key + "=" + Convert.ToHexString(f.Value)))).ToArray();
        var before = Saved();
        Assert.Equal(3, before.Length);

        kit.SaveWorld();
        Assert.Equal(before, Saved());
        kit.CrashServer();

        scope = kit.Server.Records(Source);
        Assert.Equal(3, Read(scope));
        Assert.True(scope.TryRead(character, out var row));
        Assert.Equal(new byte[] { 4 }, row.Bytes);
        Assert.Equal(1, row.Revision);
        Assert.Equal(RecordWrite.AlreadyApplied, scope.TryApply(RecordSubject.World, grants[0], _ => new byte[] { 9 }));
        var latch = scope.TryLatch("gate", 43);
        Assert.Equal((LatchState.AlreadyLatched, 42L), (latch.State, latch.Holder));
    }
}
