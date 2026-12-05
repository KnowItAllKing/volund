using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class RecordStorageChunkTests
{
    private static readonly Source Source = new("example", "camps");
    private static void Steps(NetKit kit, int n = 8) { for (int i = 0; i < n; i++) kit.Step(); }

    [Fact]
    public void RemovingTheLastRecordStaysRemovedAcrossARestart()
    {
        var kit = new NetKit(0);
        Steps(kit);
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 1 }));
        kit.RestartServer();
        Assert.True(kit.StorageChunkWritten);
        scope = kit.Server.Records(Source);
        Assert.True(scope.Ready);
        Assert.True(scope.TryRead(RecordSubject.World, out _));
        Assert.True(scope.Remove(RecordSubject.World));
        Assert.False(scope.TryRead(RecordSubject.World, out _));
        kit.RestartServer();
        scope = kit.Server.Records(Source);
        Assert.True(scope.Ready);
        Assert.False(scope.TryRead(RecordSubject.World, out _), "the removed record came back from the old storage chunk");
        kit.RestartServer();
        scope = kit.Server.Records(Source);
        Assert.False(scope.TryRead(RecordSubject.World, out _));
    }

    [Fact]
    public void AnUpdateToALoadedRecordSurvivesARestart()
    {
        var kit = new NetKit(0);
        Steps(kit);
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 1 }));
        kit.RestartServer();
        scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 2 }));
        kit.RestartServer();
        scope = kit.Server.Records(Source);
        Assert.True(scope.TryRead(RecordSubject.World, out var view));
        Assert.Equal(new byte[] { 2 }, view.Bytes);
        Assert.Equal(2, view.Revision);
    }
    [Fact]
    public void TheFirstSaveCreatesExactlyOneKeeperThatIsNeverARowOrSwept()
    {
        var kit = new NetKit(0);
        Steps(kit);
        var scope = kit.Server.Records(Source);
        Assert.Equal(0, kit.RecordKeeperCount);
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.Empty(scope.Subjects);
        Assert.Equal(0, kit.RecordVehicleCount);
        kit.RestartServer();
        kit.RestartServer();
        Assert.Equal(1, kit.RecordKeeperCount);
        scope = kit.Server.Records(Source);
        Assert.True(scope.Ready);
        Assert.Empty(scope.Subjects);
        Assert.False(scope.TryRead(RecordSubject.World, out _));
    }

    [Fact]
    public void RowsSavedWithoutAKeeperStayReadableAndGainOne()
    {
        var kit = new NetKit(0);
        Steps(kit);
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 7 }));
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.NotNull(kit.Book.Keeper);
        RemoveKeeper(kit);
        Assert.Equal(0, kit.RecordKeeperCount);
        kit.CrashServer();
        scope = kit.Server.Records(Source);
        Assert.True(scope.TryRead(RecordSubject.World, out var view));
        Assert.Equal(new byte[] { 7 }, view.Bytes);
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordKeeperCount);
    }

    [Fact]
    public void ASecondKeeperIsRemovedAndOneRemains()
    {
        var kit = new NetKit(0);
        Steps(kit);
        kit.Server.Records(Source);
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordKeeperCount);
        AddKeeper(kit);
        SaveWithoutStore(kit);
        kit.CrashServer();
        Assert.Equal(2, kit.RecordKeeperCount);
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordKeeperCount);
        Assert.True(kit.StorageChunkWritten);
        kit.RestartServer();
        Assert.Equal(1, kit.RecordKeeperCount);
    }

    private const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;

    private static void RemoveKeeper(NetKit kit)
    {
        var keeper = (KitObject)kit.Book.Keeper;
        typeof(NetKit).GetMethod("RemoveObject", Private)!.Invoke(kit, new object[] { keeper });
        SaveWithoutStore(kit);
    }

    private static void SaveWithoutStore(NetKit kit)
    {
        kit.Book.Dispose();
        kit.Book = null;
        kit.SaveWorld();
    }

    private static void AddKeeper(NetKit kit)
    {
        var obj = kit.Spawn("volund_record_vehicle", new System.Numerics.Vector3(16320, 0, 16320), null);
        obj.Data["scope"] = System.Text.Encoding.UTF8.GetBytes(RecordBook.KeeperScope);
        obj.Data["player"] = BitConverter.GetBytes(0L);
        obj.Data["latch"] = Array.Empty<byte>();
        obj.Data["payload"] = Array.Empty<byte>();
    }
}
