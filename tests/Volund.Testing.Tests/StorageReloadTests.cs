using System.Numerics;
using Volund.Contracts;
using Volund.Testing;

namespace Volund.Tests;

public class StorageReloadTests
{
    [Fact]
    public void EachLoadedObjectKeepsItsOwnIdentityAndPosition()
    {
        var world = new NetKit(0, options: new NetKitOptions { ServerVersion = 0 });
        var storage = new Vector3(16320, 0, 16320);
        var item = world.Spawn("item", storage, world.Server);
        world.SaveWorld();
        world.SetPosition(item, world.Server, Vector3.Zero);
        world.SaveWorld();
        world.CrashServer();

        var moved = world.Find(new ObjectKey(1, 1));
        var retained = world.Find(new ObjectKey(1, 2));
        Assert.NotNull(moved);
        Assert.NotNull(retained);
        Assert.NotSame(moved, retained);
        Assert.Equal(Vector3.Zero, moved.Position);
        Assert.Equal(storage, retained.Position);
    }
}
