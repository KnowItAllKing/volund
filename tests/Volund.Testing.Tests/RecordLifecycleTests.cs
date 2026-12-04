using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class RecordLifecycleTests
{
    private static readonly Source Tag = new("example", "progress");

    [Fact]
    public void ClientRecordOutageKeepsTheServerScopeUsable()
    {
        var world = new NetKit(1);
        var client = world.Clients[0];
        var server = world.Server.Records(Tag);
        var clientScope = client.Records(Tag);
        client.StopRecords();
        Assert.False(world.Server.RecordsStopped);
        Assert.Equal(RecordWrite.Applied, server.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 7 }));
        client.StartRecords();
        using var replacement = client.Records(Tag);
        Assert.True(server.TryRead(RecordSubject.World, out var stored));
        Assert.Equal(new byte[] { 7 }, stored.Bytes);
        clientScope.Dispose();
    }

    [Fact]
    public void ReplacementBeforeSaveSupersedesTheRemovedWorldRow()
    {
        var world = new NetKit(0);
        var scope = world.Server.Records(Tag);
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 1 }));
        world.RestartServer();
        scope = world.Server.Records(Tag);
        Assert.True(scope.Remove(RecordSubject.World));
        Assert.Equal(RecordWrite.Applied, scope.TryApply(RecordSubject.World, Guid.NewGuid(), _ => new byte[] { 2 }));
        world.SaveWorld();
        world.CrashServer();
        scope = world.Server.Records(Tag);
        Assert.True(scope.TryRead(RecordSubject.World, out var stored));
        Assert.Equal(new byte[] { 2 }, stored.Bytes);
        Assert.Single(scope.Subjects);
    }
}
