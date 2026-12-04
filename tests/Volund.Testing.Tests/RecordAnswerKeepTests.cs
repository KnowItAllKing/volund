using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// How long the server keeps a record answer that found no queue room.
public class RecordAnswerKeepTests
{
    private static readonly Source RecordSource = new("example.answers", "records");

    // The asker gives up after five seconds, and the server keeps the answer no longer than that: a latch answer and
    // the answer to a read of a missing record are each dropped five seconds after they were kept.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AKeptAnswerIsDroppedWhenItsAskerStopsWaiting(bool latch)
    {
        var kit = new NetKit(1);
        var client = kit.Clients[0];
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 1 && client.Ready.Count > 0, 2));
        var options = new RecordOptions { ClientLatchKeys = new[] { "gate" } };
        using var server = kit.Server.Records(RecordSource, options);
        using var scope = client.Records(RecordSource, options);

        kit.Link(kit.Server, client).QueuedBytes = 10240;
        LatchAnswer? answer = null;
        bool read = false;
        RecordView? view = new RecordView();
        if (latch) scope.RequestLatch("gate", 30, a => answer = a);
        else scope.RequestOwn(v => { read = true; view = v; });
        Assert.True(kit.RunUntil(() => kit.Server.Protocol.KeptCount == 1, 1));
        double kept = kit.Elapsed;
        Assert.Equal(0, kit.Server.LibraryKeptDrops);
        Assert.True(kit.RunUntil(() => kit.Server.LibraryKeptDrops == 1, 6));
        Assert.InRange(kit.Elapsed - kept, 4.95, 5.05);
        Assert.Equal(0, kit.Server.Protocol.KeptCount);

        Assert.True(kit.RunUntil(() => latch ? answer.HasValue : read, 1));
        if (latch) Assert.Equal(LatchState.NoAnswer, answer!.Value.State);
        else Assert.Null(view);
    }
    // A claim answer is kept no longer than its claim has left: one that found no room is dropped, not delivered,
    // once another client may hold the key, and the asker hears NoAnswer at its own deadline.
    [Fact]
    public void AClaimAnswerIsNotDeliveredAfterItsClaimEnds()
    {
        var kit = new NetKit(2);
        var options = new RecordOptions { ClientLatchKeys = new[] { "gate" } };
        using var server = kit.Server.Records(RecordSource, options);
        using var first = kit.Clients[0].Records(RecordSource, options);
        using var second = kit.Clients[1].Records(RecordSource, options);
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && kit.Clients.All(c => c.Ready.Count > 0), 4));
        Assert.True(kit.RunUntilServerHasCharacters());
        var toFirst = kit.Link(kit.Server, kit.Clients[0]);
        toFirst.QueuedBytes = 10240;
        LatchAnswer? a = null, b = null;
        first.RequestLatch("gate", 1, x => a = x);
        kit.RunUntil(() => false, 1.5f);
        second.RequestLatch("gate", 30, x => b = x);
        Assert.True(kit.RunUntil(() => b.HasValue, 2));
        Assert.Equal(LatchState.Claimed, b!.Value.State);
        kit.RunUntil(() => false, 1.5f);
        toFirst.QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => a.HasValue, 4));
        Assert.Equal(LatchState.NoAnswer, a!.Value.State);
    }
}
