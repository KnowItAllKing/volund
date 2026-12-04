using System.Numerics;
using Volund.Contracts;
using Volund.Testing;

namespace Volund.Tests;

// The kit's storage model must never take a changed object for an unchanged one, whatever its field names and bytes.
public class KitStorageKeyTests
{
    private static readonly Vector3 Storage = new(16320, 0, 16320);

    private static KitObject ReloadAfterEmptying(NetKit kit, KitObject item)
    {
        kit.SaveWorld();
        Assert.True(kit.StorageChunkWritten);
        item.Persistent = false;
        kit.SaveWorld();
        kit.CrashServer();
        var loaded = kit.Find(new ObjectKey(1, 1));
        Assert.NotNull(loaded);
        return loaded;
    }

    [Fact]
    public void BytesThatReadLikeTheNullMarkerAreSavedAsBytes()
    {
        var kit = new NetKit(0, options: new NetKitOptions { ServerVersion = 0 });
        var item = kit.Spawn("item", Storage, kit.Server);
        item.Data["f"] = null;
        kit.SaveWorld();
        item.Data["f"] = new byte[] { 0x9e, 0xe9, 0x65 };
        var loaded = ReloadAfterEmptying(kit, item);
        Assert.Equal(new byte[] { 0x9e, 0xe9, 0x65 }, loaded.Data["f"]);
    }

    [Fact]
    public void AFieldNameCannotStandForTwoFields()
    {
        var kit = new NetKit(0, options: new NetKitOptions { ServerVersion = 0 });
        var item = kit.Spawn("item", Storage, kit.Server);
        item.Data["a=null|b"] = System.Array.Empty<byte>();
        kit.SaveWorld();
        item.Data.Remove("a=null|b");
        item.Data["a"] = null;
        item.Data["b"] = System.Array.Empty<byte>();
        var loaded = ReloadAfterEmptying(kit, item);
        Assert.True(loaded.Data.ContainsKey("a"));
        Assert.True(loaded.Data.ContainsKey("b"));
        Assert.False(loaded.Data.ContainsKey("a=null|b"));
    }

    [Fact]
    public void ANestedStepInsideAnAnswerDoesNotEmptyTheQueueUnderTheOuterStep()
    {
        var kit = new NetKit(0);
        var server = kit.Server;
        server.StopRequests();
        int answers = 0;
        server.Requests.Send(new Source("example", "nested"), new ObjectKey(1, 1), new byte[1], 2, _ => { answers++; kit.Step(); });
        server.Requests.Send(new Source("example", "nested"), new ObjectKey(1, 1), new byte[1], 2, _ => answers++);
        kit.Step();
        kit.Step();
        Assert.Equal(2, answers);
    }
}
