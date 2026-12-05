using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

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

    [Fact]
    public void ARelogWithoutACharacterPaysUnderTheNewConnectionAlone()
    {
        var kit = new NetKit(3);
        var owner = kit.Clients[0];
        var before = kit.Clients[1];
        var after = kit.Clients[2];
        var server = kit.Server.Holds.Register(Source, new Rules());
        owner.Holds.Register(Source, new Rules());
        var old = before.Holds.Register(Source, new Rules());
        var scope = after.Holds.Register(Source, new Rules());
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 3 && owner.Ready.Count > 0 && before.Ready.Count > 0, 2));
        kit.Disconnect(after);
        Assert.True(kit.RunUntilServerHasCharacters());
        var bodies = Enumerable.Range(0, 11).Select(i => kit.Spawn("body", default, owner)).ToList();
        foreach (var body in bodies) Assert.True(kit.RunUntilServerHas(body));
        int paid = 0;
        var decided = new Dictionary<Guid, HoldOutcomeKind>();
        HoldTicket Ask(BodyHoldScope from, int i, double seconds) => from.Request(bodies[i].Key, Array.Empty<byte>(), seconds,
            () => { paid++; return true; }, _ => { }, h => decided.TryAdd(h.HoldId, h.Kind));
        HoldOutcomeKind Decision(HoldTicket t)
        {
            Assert.True(kit.RunUntil(() => decided.ContainsKey(t.Id), 3));
            return decided[t.Id];
        }
        (int, int) Server() => (CountEntries(server, "operations"), CountEntries(server, "receipts"));

        Ask(old, 0, 30); Ask(old, 1, 30); Ask(old, 2, 1); Ask(old, 3, 1);
        Assert.True(kit.RunUntil(() => paid == 4, 3));
        kit.Link(kit.Server, before).Hold();
        kit.RunUntil(() => false, 2.5f);
        Assert.Equal((2, 2), Server());
        kit.Disconnect(before);

        kit.CharacterDelay = double.PositiveInfinity;
        after.ReportedPlayerId = before.ReportedPlayerId;
        kit.Connect(after);
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Contains(after.Peer) && after.Ready.Count > 0, 2));
        Assert.Equal(0, Identified(kit, after));
        var window = Enumerable.Range(4, 5).Select(i => Ask(scope, i, 30)).ToList();
        int Decided(HoldOutcomeKind kind) => window.Count(t => decided.TryGetValue(t.Id, out var k) && k == kind);
        Assert.True(kit.RunUntil(() => Decided(HoldOutcomeKind.Committed) == 4 && Decided(HoldOutcomeKind.Aborted) == 1, 3));
        Assert.Equal(0, Identified(kit, after));
        Assert.Equal(8, paid);
        Assert.Equal((6, 2), Server());

        foreach (var t in window.Where(t => decided[t.Id] == HoldOutcomeKind.Committed)) Assert.True(scope.Release(t.Id));
        Assert.True(kit.RunUntil(() => Server() == (2, 2), 3));
        kit.CharacterDelay = .1;
        kit.Respawn(after);
        Assert.True(kit.RunUntilServerHasCharacter(after));
        Assert.Equal(before.ReportedPlayerId, Identified(kit, after));
        Assert.Equal(HoldOutcomeKind.Aborted, Decision(Ask(scope, 9, 20)));
        Assert.Equal(8, paid);

        Assert.True(kit.RunUntil(() => Server() == (0, 0), 95));
        Assert.Equal(HoldOutcomeKind.Committed, Decision(Ask(scope, 9, 20)));
        Assert.Equal(9, paid);
    }

    private static long Identified(NetKit kit, KitMachine client)
    {
        Assert.True(kit.Server.TryIdentify(client.Peer, out var who));
        return who.ReportedPlayerId;
    }
}
