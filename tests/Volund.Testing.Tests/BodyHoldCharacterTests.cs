using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// A connection with no character on the server (just joined, dead, respawning) pays under its peer ID, and under its
// player ID once its character arrives. Its slots count under both, so the change frees none.
public partial class BodyHoldTests
{
    private static (NetKit Kit, KitMachine Client, BodyHoldScope Scope) OnePayer()
    {
        var kit = new NetKit(1);
        var client = kit.Clients[0];
        kit.Server.Holds.Register(Source, new Rules());
        var scope = client.Holds.Register(Source, new Rules());
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 1 && client.Ready.Count == 1, 2));
        Assert.True(kit.RunUntilServerHasCharacter(client));
        return (kit, client, scope);
    }

    private static void Ask(NetKit kit, KitMachine client, BodyHoldScope scope, Action paid, Action refused)
    {
        var body = kit.Spawn("body", default, client);
        Assert.True(kit.RunUntilServerHas(body));
        scope.Request(body.Key, Array.Empty<byte>(), 20, () => { paid(); return true; }, _ => { },
            h => { if (h.Kind == HoldOutcomeKind.Aborted) refused(); });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SlotsTakenWithoutACharacterStillCountOnceItArrives(bool characterFirst)
    {
        var (kit, client, scope) = OnePayer();
        int paid = 0, refused = 0;
        if (!characterFirst)
        {
            kit.CharacterDelay = double.PositiveInfinity;
            kit.Respawn(client);
        }
        for (int i = 0; i < 2; i++) Ask(kit, client, scope, () => paid++, () => refused++);
        Assert.True(kit.RunUntil(() => paid == 2, 2));
        Assert.True(kit.Server.TryIdentify(client.Peer, out var before));
        Assert.Equal(characterFirst ? client.ReportedPlayerId : 0, before.ReportedPlayerId);

        kit.CharacterDelay = characterFirst ? double.PositiveInfinity : .1;
        kit.Respawn(client);
        if (!characterFirst) Assert.True(kit.RunUntilServerHasCharacter(client));
        Assert.True(kit.Server.TryIdentify(client.Peer, out var after));
        Assert.Equal(characterFirst ? 0 : client.ReportedPlayerId, after.ReportedPlayerId);
        for (int i = 0; i < 3; i++) Ask(kit, client, scope, () => paid++, () => refused++);
        Assert.True(kit.RunUntil(() => paid + refused == 5, 2));
        Assert.Equal((4, 1), (paid, refused));
    }

    // Across a relog the old connection's live holds and unsettled receipts stay keyed by its player ID. Until the new
    // character arrives the new connection pays under its new peer ID, so none of them count against it: the player has
    // eight slots taken for that window. Once the character arrives they count again, with the window's four.
    [Fact]
    public void ARelogWithoutACharacterPaysUnderTheNewConnectionAlone()
    {
        var kit = new NetKit(2);
        var owner = kit.Clients[0];
        var payer = kit.Clients[1];
        var server = kit.Server.Holds.Register(Source, new Rules());
        owner.Holds.Register(Source, new Rules());
        var scope = payer.Holds.Register(Source, new Rules());
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && owner.Ready.Count > 0 && payer.Ready.Count > 0, 2));
        Assert.True(kit.RunUntilServerHasCharacters());
        var bodies = Enumerable.Range(0, 11).Select(i => kit.Spawn("body", default, owner)).ToList();
        foreach (var body in bodies) Assert.True(kit.RunUntilServerHas(body));
        int paid = 0, refused = 0;
        void Ask(int i, double seconds) => scope.Request(bodies[i].Key, Array.Empty<byte>(), seconds, () => { paid++; return true; },
            _ => { }, h => { if (h.Kind == HoldOutcomeKind.Aborted) refused++; });

        // Two live holds, and two short ones whose end the payer never hears: their receipts stay on the server.
        Ask(0, 30); Ask(1, 30); Ask(2, 1); Ask(3, 1);
        Assert.True(kit.RunUntil(() => paid == 4, 3));
        kit.Link(kit.Server, payer).Hold();
        kit.RunUntil(() => false, 2.5f);
        Assert.Equal((2, 2), (CountEntries(server, "operations"), CountEntries(server, "receipts")));

        kit.CharacterDelay = double.PositiveInfinity;
        kit.Disconnect(payer);
        kit.Link(kit.Server, payer).Release();
        kit.Relog(payer);
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Contains(payer.Peer) && payer.Ready.Count > 0, 2));
        Assert.Equal(0, Identified(kit, payer));
        Assert.Equal((2, 2), (CountEntries(server, "operations"), CountEntries(server, "receipts")));
        for (int i = 4; i < 9; i++) Ask(i, 30);
        Assert.True(kit.RunUntil(() => paid + refused == 9, 3));
        Assert.Equal(0, Identified(kit, payer));
        Assert.Equal((8, 1), (paid, refused));
        Assert.Equal((6, 2), (CountEntries(server, "operations"), CountEntries(server, "receipts")));

        kit.CharacterDelay = .1;
        kit.Respawn(payer);
        Assert.True(kit.RunUntilServerHasCharacter(payer));
        Assert.Equal(payer.ReportedPlayerId, Identified(kit, payer));
        Ask(9, 30); Ask(10, 30);
        Assert.True(kit.RunUntil(() => paid + refused == 11, 3));
        Assert.Equal((8, 3), (paid, refused));
    }

    private static long Identified(NetKit kit, KitMachine client)
    {
        Assert.True(kit.Server.TryIdentify(client.Peer, out var who));
        return who.ReportedPlayerId;
    }
}
