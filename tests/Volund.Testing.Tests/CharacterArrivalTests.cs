using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// The server reads a client's player ID from that client's character, which reaches it in world sync some time after
// the client joins or respawns. Until then the connection is identified with player ID 0.
public class CharacterArrivalTests
{
    private static readonly Source Source = new("example.arrival", "records");

    private static NetKit Joined(double characterDelay = double.PositiveInfinity)
    {
        var kit = new NetKit(1);
        kit.CharacterDelay = characterDelay;
        kit.Respawn(kit.Clients[0]);
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 1 && kit.Clients[0].Ready.Count == 1, 2));
        return kit;
    }

    private static long Reported(NetKit kit, KitMachine client)
    {
        Assert.True(kit.Server.TryIdentify(client.Peer, out var who));
        Assert.True(kit.Server.TryIdentify(kit.Server.Protocol.Connection(client.Peer), out var current));
        Assert.Equal(who, current);
        return who.ReportedPlayerId;
    }

    [Fact]
    public void AReadyClientIsIdentifiedBeforeItsCharacterArrives()
    {
        var kit = Joined(.5);
        var client = kit.Clients[0];
        Assert.Equal(0, Reported(kit, client));
        Assert.Equal(0, client.ServerCharacterPlayerId);
        Assert.True(kit.RunUntilServerHasCharacter(client));
        Assert.Equal(client.ReportedPlayerId, Reported(kit, client));
    }

    [Fact]
    public void TheCharacterTravelsOnTheClientsLink()
    {
        var kit = Joined(0);
        var client = kit.Clients[0];
        kit.Respawn(client);
        kit.Link(client, kit.Server).Hold();
        kit.RunUntil(() => false, 1);
        Assert.Equal(0, Reported(kit, client));
        kit.Link(client, kit.Server).Release();
        kit.Step();
        Assert.Equal(client.ReportedPlayerId, Reported(kit, client));
    }

    // The old character's removal travels on the same link: while it is held, the server still reads the old ID.
    [Fact]
    public void ARespawnBehindAHeldLinkKeepsTheOldCharacter()
    {
        var kit = Joined(.1);
        var client = kit.Clients[0];
        Assert.True(kit.RunUntilServerHasCharacter(client));
        long first = client.ReportedPlayerId;
        kit.Link(client, kit.Server).Hold();
        kit.CharacterDelay = double.PositiveInfinity;
        client.ReportedPlayerId = first + 7;
        kit.RunUntil(() => false, 1);
        Assert.Equal(first, Reported(kit, client));
        kit.Link(client, kit.Server).Release();
        kit.Step();
        Assert.Equal(0, Reported(kit, client));
        kit.CharacterDelay = .1;
        kit.Respawn(client);
        Assert.True(kit.RunUntilServerHasCharacter(client));
        Assert.Equal(first + 7, Reported(kit, client));
    }

    // Death, the respawn screen and a respawn: the connection stays identified; only its player ID reads 0.
    [Fact]
    public void ADeadClientIsStillIdentifiedUntilItsNewCharacterArrives()
    {
        var kit = Joined(.1);
        var client = kit.Clients[0];
        Assert.True(kit.RunUntilServerHasCharacter(client));
        kit.CharacterDelay = double.PositiveInfinity;
        kit.Respawn(client);
        for (int i = 0; i < 50; i++)
        {
            kit.Step();
            Assert.Equal(0, Reported(kit, client));
            Assert.Contains(client.Peer, kit.Server.Ready);
        }
        kit.CharacterDelay = .1;
        kit.Respawn(client);
        Assert.True(kit.RunUntilServerHasCharacter(client));
        Assert.Equal(client.ReportedPlayerId, Reported(kit, client));
    }

    [Fact]
    public void ANewCharacterBringsItsOwnId()
    {
        var kit = Joined(.1);
        var client = kit.Clients[0];
        Assert.True(kit.RunUntilServerHasCharacter(client));
        long first = client.ReportedPlayerId;
        client.ReportedPlayerId = first + 7;
        Assert.Equal(0, Reported(kit, client));
        Assert.True(kit.RunUntilServerHasCharacter(client));
        Assert.Equal(first + 7, Reported(kit, client));
    }

    // No 1.0.32 client sends "PlayerID", and the server never reads its field: without an owned character the ID is 0.
    [Fact]
    public void ThePlayerIdCallChangesNothing()
    {
        var kit = Joined();
        var client = kit.Clients[0];
        Assert.Throws<InvalidOperationException>(() => kit.Server.SendPlayerIdCall(5));
        Assert.True(kit.Server.TryIdentify(client.Peer, out var before));
        client.SendPlayerIdCall(55);
        kit.RunUntil(() => false, .5f);
        Assert.True(kit.Server.TryIdentify(client.Peer, out var after));
        Assert.Equal(before, after);
        Assert.Equal(0, Reported(kit, client));
        kit.CharacterDelay = .1;
        kit.Respawn(client);
        Assert.True(kit.RunUntilServerHasCharacter(client));
        Assert.Equal(client.ReportedPlayerId, Reported(kit, client));
        kit.CharacterDelay = double.PositiveInfinity;
        kit.Respawn(client);
        Assert.Equal(0, Reported(kit, client));
    }

    [Fact]
    public void ARelogStartsWithoutACharacterAndKeepsThePlayer()
    {
        var kit = Joined(.1);
        var client = kit.Clients[0];
        Assert.True(kit.RunUntilServerHasCharacter(client));
        long player = client.ReportedPlayerId;
        long before = client.Peer;
        kit.CharacterDelay = 1;
        kit.Relog(client);
        Assert.NotEqual(before, client.Peer);
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Contains(client.Peer), .5f));
        Assert.Equal(0, client.ServerCharacterPlayerId);
        Assert.Equal(0, Reported(kit, client));
        Assert.True(kit.RunUntilServerHasCharacter(client));
        Assert.Equal(player, Reported(kit, client));
    }

    // Every record path refuses or answers "missing" for player 0, and answers for the player once the character is in.
    [Fact]
    public void RecordPathsWaitForTheCharacter()
    {
        var kit = Joined();
        var client = kit.Clients[0];
        var options = new RecordOptions { ClientLatchKeys = new[] { "gate" } };
        using var server = kit.Server.Records(Source, options);
        using var scope = client.Records(Source, options);
        var connection = kit.Server.Protocol.Connection(client.Peer);
        Assert.Equal(RecordWrite.Refused, server.TryApply(connection, Guid.NewGuid(), _ => new byte[] { 1 }));
        Assert.Equal(RecordWrite.Refused, server.TryApply(RecordSubject.Character(client.ReportedPlayerId), Guid.NewGuid(), _ => new byte[] { 1 }));
        Assert.Null(Own(kit, scope));
        Assert.Equal(LatchState.Refused, Latch(kit, scope));

        kit.CharacterDelay = .1;
        kit.Respawn(client);
        Assert.True(kit.RunUntilServerHasCharacter(client));
        Assert.Equal(RecordWrite.Applied, server.TryApply(connection, Guid.NewGuid(), _ => new byte[] { 2 }));
        Assert.Equal(new byte[] { 2 }, Own(kit, scope)!.Value.Bytes);
        Assert.Equal(LatchState.Claimed, Latch(kit, scope));
    }

    // The server pushes a record when it changes, not when its player's character arrives. A client told "missing"
    // during the window is not told otherwise: it asks again.
    [Fact]
    public void AMissingAnswerFromTheWindowIsNotCorrectedByAPush()
    {
        var kit = new NetKit(1);
        var client = kit.Clients[0];
        using var server = kit.Server.Records(Source);
        using var scope = client.Records(Source);
        var pushed = new List<RecordView>();
        scope.OwnChanged += pushed.Add;
        Assert.True(kit.RunUntilServerHasCharacter(client));
        Assert.Equal(RecordWrite.Applied, server.TryApply(RecordSubject.Character(client.ReportedPlayerId), Guid.NewGuid(), _ => new byte[] { 3 }));
        kit.RunUntil(() => false, 1);
        pushed.Clear();
        kit.CharacterDelay = double.PositiveInfinity;
        kit.Respawn(client);
        Assert.Null(Own(kit, scope));
        kit.CharacterDelay = .1;
        kit.Respawn(client);
        Assert.True(kit.RunUntilServerHasCharacter(client));
        kit.RunUntil(() => false, 2);
        Assert.Empty(pushed);
        Assert.Equal(new byte[] { 3 }, Own(kit, scope)!.Value.Bytes);
    }

    private static RecordView? Own(NetKit kit, RecordScope scope)
    {
        bool answered = false;
        RecordView? view = null;
        scope.RequestOwn(v => { answered = true; view = v; });
        Assert.True(kit.RunUntil(() => answered, 6));
        return view;
    }

    private static LatchState Latch(NetKit kit, RecordScope scope)
    {
        LatchAnswer? answer = null;
        scope.RequestLatch("gate", 10, a => answer = a);
        Assert.True(kit.RunUntil(() => answer.HasValue, 6));
        return answer!.Value.State;
    }
}
