using System.Numerics;
using Volund.Testing;

namespace Volund.Tests;

public class StorageFileTests
{
    private static readonly Vector3 Storage = new(16320, 0, 16320);

    // With the record service absent, nothing recreates the keeper during a save.
    private static NetKit WithoutStore() => new(0, options: new NetKitOptions { ServerVersion = 0 });

    [Fact]
    public void EmptySavesKeepTheLastWrittenStorageFile()
    {
        var world = WithoutStore();
        var first = world.Spawn("first", Storage, null);
        world.SaveWorld();
        first.Persistent = false;
        var second = world.Spawn("second", Storage, null);
        world.SaveWorld();
        second.Persistent = false;
        world.SaveWorld();
        Assert.False(world.StorageChunkWritten);
        world.SaveWorld();
        world.CrashServer();
        Assert.Same(second, world.Find(second.Key));
        Assert.NotSame(first, world.Find(first.Key));
    }

    [Fact]
    public void FreshWorldHasNoMappedStorageFile()
    {
        var world = WithoutStore();
        var old = world.Spawn("old", Storage, null);
        world.SaveWorld();
        world.SwitchWorld(73);
        world.SaveWorld();
        world.CrashServer();
        Assert.Null(world.Find(old.Key));
    }
}
