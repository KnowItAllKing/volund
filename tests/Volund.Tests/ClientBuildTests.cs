namespace Volund.Tests;

public class ClientBuildTests
{
    private static readonly Guid Client = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Server = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void OnlyTheRecordedServerBuildSkips()
    {
        Assert.NotNull(ClientBuild.Decide("game", Server, Server, Client));
        Assert.Null(ClientBuild.Decide("game", Client, Server, Client));
        Assert.Null(ClientBuild.Decide("game", Guid.Parse("33333333-3333-3333-3333-333333333333"), Server, Client));
        Assert.Null(ClientBuild.Decide("game", null, Server, Client));
    }

    // With the genuine client build in VolundRefs/game (the MVID baseline.json records), no client-build test may skip.
    // In CI's layout game/ holds the server build and this holds trivially; the decision above is checked everywhere.
    [Fact]
    public void NothingSkipsWithTheGenuineClientBuild()
    {
        Guid? game = ClientBuild.ModuleId(ClientBuild.GameModule);
        Guid? client = ClientBuild.RecordedId(Path.Combine(ClientBuild.Registry, "baseline.json"));
        Assert.NotNull(client);
        Assert.NotEqual(client, ClientBuild.RecordedId(Path.Combine(ClientBuild.Registry, "baseline.server.json")));
        if (game == client) Assert.Null(ClientBuild.SkipReason);
    }
}
