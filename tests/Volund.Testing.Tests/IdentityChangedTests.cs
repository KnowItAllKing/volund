using System.Collections.Generic;
using System.Linq;
using Volund.Contracts;
using Volund.Testing;

namespace Volund.Tests;

// Peers.IdentityChanged as the kit raises it: on the server, each ready connection read once a second, raised when the
// identity differs from the last one raised for that connection.
public class IdentityChangedTests
{
    private static (NetKit Kit, List<(PeerConnection Connection, PeerIdentity Who, double At)> Seen) Joined(double characterDelay)
    {
        var kit = new NetKit(1);
        kit.CharacterDelay = characterDelay;
        var seen = new List<(PeerConnection, PeerIdentity, double)>();
        kit.Server.IdentityChanged += (c, who) => seen.Add((c, who, kit.Elapsed));
        kit.Respawn(kit.Clients[0]);
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 1 && kit.Clients[0].Ready.Count == 1, 2));
        return (kit, seen);
    }

    [Fact]
    public void AJoinRaisesOnceWhenTheCharacterArrives()
    {
        var (kit, seen) = Joined(1.5);
        var client = kit.Clients[0];
        kit.RunUntil(() => false, 4);
        var only = Assert.Single(seen);
        Assert.Equal(client.ReportedPlayerId, only.Who.ReportedPlayerId);
        Assert.Equal(kit.Server.Protocol.Connection(client.Peer), only.Connection);
        Assert.True(kit.Server.TryIdentify(only.Connection, out var now));
        Assert.Equal(now, only.Who);
    }

    [Fact]
    public void AChangeBeforeTheFirstIdRaisesNothingUntilTheId()
    {
        // In a game the character key (ZNetPeer.m_characterID) can reach the server before the character's player ID.
        // The kit fixes ReportedCharacter per login, so another identity field changing while the ID is still 0 stands
        // in for the key arriving first.
        var (kit, seen) = Joined(6);
        var client = kit.Clients[0];
        kit.RunUntil(() => false, 1.5f);
        Assert.True(kit.Server.TryIdentify(kit.Server.Protocol.Connection(client.Peer), out var before));
        Assert.Equal(0, before.ReportedPlayerId);
        client.ReportedPlatformUser = "key-first";
        kit.RunUntil(() => false, 2);
        Assert.True(kit.Server.TryIdentify(kit.Server.Protocol.Connection(client.Peer), out var changed));
        Assert.Equal("key-first", changed.ReportedPlatformUser);
        Assert.Equal(0, changed.ReportedPlayerId);
        Assert.Empty(seen);
        Assert.True(kit.RunUntilServerHasCharacter(client, 4));
        kit.RunUntil(() => false, 2);
        var only = Assert.Single(seen);
        Assert.Equal(client.ReportedPlayerId, only.Who.ReportedPlayerId);
        Assert.Equal("key-first", only.Who.ReportedPlatformUser);
    }

    [Fact]
    public void AZeroAfterARealIdIsRaised()
    {
        var (kit, seen) = Joined(.1);
        var client = kit.Clients[0];
        Assert.True(kit.RunUntil(() => seen.Count == 1, 3));
        Assert.NotEqual(0, seen[0].Who.ReportedPlayerId);
        kit.CharacterDelay = 5;
        kit.Respawn(client);
        Assert.True(kit.RunUntil(() => seen.Count == 2, 2));
        Assert.Equal(0, seen[1].Who.ReportedPlayerId);
        Assert.Equal(seen[0].Connection, seen[1].Connection);
        Assert.True(kit.Server.TryIdentify(seen[1].Connection, out var now));
        Assert.Equal(now, seen[1].Who);
    }

    [Fact]
    public void ADeathRaisesTheZeroAndTheReturn()
    {
        var (kit, seen) = Joined(.1);
        var client = kit.Clients[0];
        kit.RunUntil(() => seen.Count == 1, 3);
        kit.CharacterDelay = 3;
        kit.Respawn(client);
        kit.RunUntil(() => false, 6);
        Assert.Equal(new[] { client.ReportedPlayerId, 0, client.ReportedPlayerId }, seen.Select(s => s.Who.ReportedPlayerId));
        Assert.All(seen, s => Assert.Equal(seen[0].Connection, s.Connection));
    }

    [Fact]
    public void AChangeShorterThanASecondBetweenReadingsIsCoalesced()
    {
        var (kit, seen) = Joined(.1);
        var client = kit.Clients[0];
        Assert.True(kit.RunUntil(() => seen.Count == 1, 3));
        // Readings fall a second apart from the one that raised; the gap opens and closes between two of them.
        double read = seen[0].At;
        Assert.True(kit.RunUntil(() => kit.Elapsed >= read + 2.2, 3));
        kit.CharacterDelay = .4;
        kit.Respawn(client);
        Assert.True(kit.RunUntilServerHasCharacter(client, 1));
        Assert.True(kit.Elapsed < read + 3);
        kit.RunUntil(() => false, 3);
        Assert.Single(seen);
    }

    [Fact]
    public void AClientNeverRaises()
    {
        var kit = new NetKit(2);
        kit.CharacterDelay = .1;
        int raised = 0;
        foreach (var client in kit.Clients) client.IdentityChanged += (_, _) => raised++;
        int onServer = 0;
        kit.Server.IdentityChanged += (_, _) => onServer++;
        Assert.True(kit.RunUntilServerHasCharacters());
        kit.Respawn(kit.Clients[0]);
        kit.RunUntil(() => false, 4);
        Assert.True(onServer >= 2);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void DepartureClearsTheConnectionAndRaisesNothing()
    {
        var (kit, seen) = Joined(.1);
        var client = kit.Clients[0];
        Assert.True(kit.RunUntil(() => seen.Count == 1, 3));
        var first = seen[0].Connection;
        Assert.Equal(1, kit.Server.Protocol.IdentityEntries);
        kit.Disconnect(client);
        kit.RunUntil(() => false, 3);
        Assert.Single(seen);
        Assert.Equal(0, kit.Server.Protocol.IdentityEntries);
        // The same peer ID returns as a new connection: its own first reading, then its own change.
        kit.CharacterDelay = 1.5;
        kit.Connect(client);
        kit.RunUntil(() => false, 4);
        Assert.Equal(2, seen.Count);
        Assert.NotEqual(first, seen[1].Connection);
        Assert.Equal(kit.Server.Protocol.Connection(client.Peer), seen[1].Connection);
        Assert.Equal(client.ReportedPlayerId, seen[1].Who.ReportedPlayerId);
    }

    [Fact]
    public void ALateSubscriberSeesNothingUntilTheNextChange()
    {
        var kit = new NetKit(1);
        kit.CharacterDelay = .1;
        var client = kit.Clients[0];
        Assert.True(kit.RunUntilServerHasCharacter(client));
        kit.RunUntil(() => false, 2);
        var seen = new List<PeerIdentity>();
        kit.Server.IdentityChanged += (_, who) => seen.Add(who);
        // What the guide says to do at subscription: read each ready connection once.
        Assert.True(kit.Server.TryIdentify(kit.Server.Protocol.Connection(client.Peer), out var now));
        Assert.Equal(client.ReportedPlayerId, now.ReportedPlayerId);
        kit.RunUntil(() => false, 3);
        Assert.Empty(seen);
        kit.CharacterDelay = 3;
        kit.Respawn(client);
        kit.RunUntil(() => false, 2);
        Assert.Equal(0, Assert.Single(seen).ReportedPlayerId);
    }

    [Fact]
    public void AThrowingListenerDoesNotStopTheNext()
    {
        var kit = new NetKit(1);
        kit.CharacterDelay = .1;
        kit.Server.IdentityChanged += (_, _) => throw new System.InvalidOperationException("listener fault");
        int raised = 0;
        kit.Server.IdentityChanged += (_, _) => raised++;
        Assert.True(kit.RunUntil(() => raised == 1, 3));
        Assert.Contains(kit.Trace, t => t.Kind == "warning" && t.Data.Contains("listener fault"));
    }
}
