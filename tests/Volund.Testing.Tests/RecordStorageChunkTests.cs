using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// The game saves the world by chunk and skips a chunk left with no objects, so the next load reads that chunk's last
// written file again. Record changes must survive that, including removing the last record.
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
    // The keeper: one object the store keeps in storage so its chunk is never empty.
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

    // A world saved before the keeper existed (as the fourth drop saved it) loads its rows, and gains one keeper.
    [Fact]
    public void RowsSavedWithoutAKeeperStayReadableAndGainOne()
    {
        var kit = new NetKit(0);
        Steps(kit);
        var scope = kit.Server.Records(Source);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 7 }));
        kit.SaveWorld();
        Assert.Equal(1, kit.RecordKeeperCount);
        // Take the keeper out, as a world written by the fourth drop has none, and save that state.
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

    // A second keeper found at load is removed at the next save; one keeper remains, so the chunk is still written.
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

    // Save the world as code without the store would: no keeper made, nothing swept.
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
