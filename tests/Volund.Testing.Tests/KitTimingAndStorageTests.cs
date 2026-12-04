using System.Numerics;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// When the kit answers a request made during an outage, what its storage model compares, and where a body's centre is.
public class KitTimingAndStorageTests
{
    private static readonly Source Tag = new("example", "timing");
    private static readonly Vector3 Storage = new(16320, 0, 16320);

    // A request made during a step, from a channel callback, is answered in the next step, not in the one that ran it.
    [Fact]
    public void AnOutageRequestFromACallbackIsAnsweredInTheNextStep()
    {
        var kit = new NetKit(0);
        var server = kit.Server;
        Assert.True(kit.RunUntil(() => server.Knows(server.Peer), 2));
        var answers = new List<OwnerAnswer>();
        server.StopRequests();
        var channel = server.Open(Tag, 16, _ => server.Requests.Send(Tag, new ObjectKey(1, 1), new byte[1], 2, answers.Add));
        Assert.Equal(SendResult.Queued, channel.ToPeer(server.Peer, new byte[1]));
        kit.Step();
        Assert.Empty(answers);
        kit.Step();
        Assert.Equal(OwnerAnswerKind.Unavailable, Assert.Single(answers).Kind);
    }

    // A loaded copy of a retained storage file holds the same contents, so an unchanged save after the load writes nothing.
    [Fact]
    public void AnUnchangedSaveAfterLoadingARetainedCopyWritesNothing()
    {
        var kit = new NetKit(0, options: new NetKitOptions { ServerVersion = 0 });
        var item = kit.Spawn("item", Storage, kit.Server);
        kit.SaveWorld();
        kit.SetPosition(item, kit.Server, Vector3.Zero);
        kit.SaveWorld();
        kit.CrashServer();
        kit.SaveWorld();
        Assert.False(kit.StorageChunkWritten);
    }

    // A field changed from null to empty is a change: the save writes it, and a later reload of that file keeps it empty.
    [Fact]
    public void ANullFieldMadeEmptyIsSavedAsEmpty()
    {
        var kit = new NetKit(0, options: new NetKitOptions { ServerVersion = 0 });
        var item = kit.Spawn("item", Storage, kit.Server);
        item.Data["f"] = null;
        kit.SaveWorld();
        item.Data["f"] = Array.Empty<byte>();
        kit.SaveWorld();
        Assert.True(kit.StorageChunkWritten);
        item.Persistent = false;
        kit.SaveWorld();
        kit.CrashServer();
        var loaded = kit.Find(new ObjectKey(1, 1));
        Assert.NotNull(loaded);
        Assert.True(loaded.Data.TryGetValue("f", out var value));
        Assert.NotNull(value);
        Assert.Empty(value);
    }

    // A body's centre is where its machine sees it, from creation and after every change of that view.
    [Fact]
    public void ABodyCentreFollowsItsMachinesViewFromCreation()
    {
        var kit = new NetKit(0);
        var obj = kit.Spawn("body", Vector3.One, kit.Server);
        var motion = obj.Loaded(kit.Server).Motion;
        Assert.Equal(Vector3.One, motion.Center);
        kit.Step();
        kit.SetPosition(obj, kit.Server, new Vector3(0, 0, 1));
        Assert.Equal(new Vector3(0, 0, 1), motion.Center);
    }
}
