using System.Numerics;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class KitFidelityTests
{
    private static readonly Vector3 Storage = new(16320, 0, 16320);
    private static readonly Source Tag = new("example", "motion");

    [Fact]
    public void RestoredBackupSuppliesTheNextEmptyStorageFile()
    {
        var world = new NetKit(0, options: new NetKitOptions { ServerVersion = 0 });
        var first = world.Spawn("first", Storage, null);
        int backup = world.SaveWorld();
        first.Persistent = false;
        world.Spawn("later", Storage, null);
        world.SaveWorld();
        world.RestoreBackup(backup);
        first.Persistent = false;
        world.SaveWorld();
        world.CrashServer();
        Assert.Same(first, world.Find(first.Key));
    }

    [Fact]
    public void LocalClientSendWaitsForServerSupport()
    {
        var world = new NetKit(1, options: new NetKitOptions { ClientRegistersFirst = true });
        var client = world.Clients[0];
        var channel = client.Open(Tag, 16, _ => { });
        Assert.Equal(SendResult.NoPeerSupport, channel.ToPeer(client.Peer, new byte[1]));
        Assert.False(client.Knows(client.Peer));
    }

    [Fact]
    public void ContactsReceivedWhenUnownedStayOutOfTheNextFrame()
    {
        var body = new BodyKit { Owned = false };
        body.AddContact(Vector3.Zero, Vector3.UnitY);
        body.Owned = true;
        int contacts = -1;
        Assert.True(body.Claim(Tag, (frame, _) => { contacts = frame.ContactCount; return Vector3.Zero; }, null).Activate());
        body.Tick(.02f);
        Assert.Equal(0, contacts);
    }

    [Fact]
    public void LooseBodyWithSceneQueriesCannotPauseCreatureLocomotion()
    {
        var body = BodyKit.Loose(new BodyPathKit());
        var lease = body.Claim(Tag, (_, _) => Vector3.Zero, null);
        Assert.False(lease.PauseLocomotion());
    }

    [Fact]
    public void LooseBodyWithoutSceneQueriesHasNoContacts()
    {
        var body = BodyKit.Loose(null);
        body.AddContact(Vector3.Zero, Vector3.UnitY);
        int contacts = -1;
        Assert.True(body.Claim(Tag, (frame, _) => { contacts = frame.ContactCount; return Vector3.Zero; }, null).Activate());
        body.Tick(.02f);
        Assert.Equal(0, contacts);
    }

    [Fact]
    public void MotionCenterMatchesTheOwnerViewWhenAStepReturns()
    {
        var world = new NetKit(0);
        var obj = world.Spawn("body", Vector3.One, world.Server);
        var motion = obj.Loaded(world.Server).Motion;
        Assert.True(motion.Claim(Tag, (_, _) => Vector3.UnitX, null).Activate());
        world.Step();
        Assert.Equal(obj.PositionSeenBy(world.Server), motion.Center);
    }

    [Fact]
    public void UnchangedSaveLeavesTheStorageFileAlone()
    {
        var world = new NetKit(0);
        world.SaveWorld();
        Assert.True(world.StorageChunkWritten);
        world.SaveWorld();
        Assert.False(world.StorageChunkWritten);
    }
}
