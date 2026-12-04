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
}
