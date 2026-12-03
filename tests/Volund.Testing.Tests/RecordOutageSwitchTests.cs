using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// The kit's records outage switch does what the plugin does when an update runs during a records outage.
public class RecordOutageSwitchTests
{
    private static readonly Source Source = new("example", "progress");
    private static void Steps(NetKit kit, int n = 8) { for (int i = 0; i < n; i++) kit.Step(); }

    [Fact]
    public void ScopesFromBeforeAStopAreDisposedAndStoredRecordsRemain()
    {
        var kit = new NetKit(1);
        Steps(kit);
        var client = kit.Clients[0];
        var server = kit.Server.Records(Source);
        var clientScope = client.Records(Source);
        Assert.True(server.Ready);
        Assert.Equal(RecordWrite.Applied, server.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 1 }));

        Assert.Throws<InvalidOperationException>(() => kit.Server.StartRecords());
        kit.Server.StopRecords();
        client.StopRecords();
        Assert.True(kit.Server.RecordsStopped && client.RecordsStopped);
        Assert.False(server.Ready);
        Assert.False(server.TryRead(RecordSubject.World, out _));
        Assert.NotEqual(RecordWrite.Applied, server.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 2 }));
        Assert.Throws<InvalidOperationException>(() => kit.Server.Records(Source));
        Assert.Throws<InvalidOperationException>(() => client.Records(Source));
        Steps(kit);

        kit.Server.StartRecords();
        client.StartRecords();
        // A scope disposed by the stop stays disposed: it must be registered again.
        Assert.False(server.Ready);
        server.Dispose();
        clientScope.Dispose();
        var again = kit.Server.Records(Source);
        client.Records(Source).Dispose();
        Assert.True(again.Ready);
        Assert.True(again.TryRead(RecordSubject.World, out var world));
        Assert.Equal(new byte[] { 1 }, world.Bytes);
        Assert.Equal(RecordWrite.Applied, again.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 3 }));
    }
}
