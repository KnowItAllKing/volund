using System.Numerics;
using Volund.Contracts;
using Volund.Control;

namespace Volund.Testing.Tests;

// A notice whose contributor no single connection reports when the server forwards the kill waits on the server for
// up to 60 s. Once a second the server looks again with the same rule, and sends it to the one connection it finds.
public class KillNoticeHoldTests
{
    private static readonly Source Source = new("fixture", "credit");

    private static NetKit World(int clients)
    {
        var k = new NetKit(clients, seed:71);
        for (int i = 0; i < 12; i++) k.Step();
        Assert.True(k.RunUntilServerHasCharacters());
        return k;
    }

    private static KillReport Kill(NetKit k, KitMachine owner, params long[] players)
    {
        var victim = k.Spawn("victim", Vector3.One, owner);
        Assert.True(k.RunUntilServerHas(victim));
        var hp = victim.Loaded(owner).Health;
        for (int i = 0; i < players.Length; i++)
            hp.RecordContribution(new CreditTag(players[i], Source), new ObjectKey(1, (uint)(i + 1)));
        hp.Hit("Fall", 120);
        return hp.Kill;
    }

    private static void Wait(NetKit k, double seconds)
    {
        double end = k.Elapsed + seconds;
        while (k.Elapsed < end) k.Step(.25f);
    }

    // Kill notice frames the server handed to the transport for this client.
    private static int NoticeFrames(NetKit k, KitMachine to) => k.Trace.Count(t =>
    {
        if (t.Kind != "send" || t.From != k.Server.Peer || t.To != to.Peer) return false;
        var frame = System.Convert.FromBase64String(t.Data);
        if (frame.Length < 11) return false;
        int name = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(9));
        return frame.Length >= 11 + name && System.Text.Encoding.UTF8.GetString(frame, 11, name).Contains("kill-credit");
    });

    [Fact]
    public void ARetryIsNotSentWhileASecondConnectionReportsTheId()
    {
        var k = World(3); var owner = k.Clients[0]; var a = k.Clients[1]; var b = k.Clients[2];
        var d = k.Server.Kills.Delivery;
        long player = a.ReportedPlayerId;
        int reports = 0;
        k.Server.Kills.Reported += _ => reports++;
        k.CharacterDelay = double.PositiveInfinity;
        k.Respawn(a);
        Kill(k, owner, player);
        Assert.True(k.RunUntil(() => reports == 1, 2));
        Assert.Equal(1, d.HeldNotices);
        // A's socket is full when the held notice resolves to A alone.
        k.Link(k.Server, a).QueuedBytes = 8192;
        k.CharacterDelay = .1;
        k.Respawn(a);
        Assert.True(k.RunUntilServerHasCharacter(a));
        Assert.True(k.RunUntil(() => d.PendingNotices == 1 && d.HeldNotices == 0, 3));
        // Before the retry goes, B reports the same ID; then A's socket drains.
        b.ReportedPlayerId = player;
        Assert.True(k.RunUntilServerHasCharacter(b));
        k.Link(k.Server, a).QueuedBytes = 0;
        Wait(k, 3);
        Assert.Equal((0, 0), (NoticeFrames(k, a), NoticeFrames(k, b)));
        Assert.Equal(1, d.HeldNotices);
        // Once A alone reports it again, inside the 60 s, A gets one frame.
        b.ReportedPlayerId = player + 1;
        Assert.True(k.RunUntilServerHasCharacter(b));
        Assert.True(k.RunUntil(() => NoticeFrames(k, a) == 1, 3));
        Wait(k, 2);
        Assert.Equal((1, 0), (NoticeFrames(k, a), NoticeFrames(k, b)));
    }

    [Fact]
    public void OneConnectionGetsOneFramePerKillUnderTwoContributorIds()
    {
        var k = World(2); var owner = k.Clients[0]; var helper = k.Clients[1];
        long first = helper.ReportedPlayerId, second = first + 50;
        int notices = 0;
        helper.Kills.Credited += _ => notices++;
        Kill(k, owner, first, second);
        Assert.True(k.RunUntil(() => notices == 1, 2));
        Assert.Equal(1, NoticeFrames(k, helper));
        Assert.Equal(1, k.Server.Kills.Delivery.HeldNotices);
        // The same connection now reports the held contributor ID of the same kill.
        helper.ReportedPlayerId = second;
        Assert.True(k.RunUntilServerHasCharacter(helper));
        Assert.True(k.RunUntil(() => k.Server.Kills.Delivery.HeldNotices == 0, 3));
        Wait(k, 2);
        Assert.Equal(1, NoticeFrames(k, helper));
        Assert.Equal(1, notices);
    }

    [Fact]
    public void AContributorWhoJoinsAfterTheKillGetsIt()
    {
        var k = World(2); var owner = k.Clients[0]; var helper = k.Clients[1];
        var credited = new List<System.Guid>();
        int reports = 0;
        k.Server.Kills.Reported += _ => reports++;
        k.Disconnect(helper);
        var kill = Kill(k, owner, helper.ReportedPlayerId);
        Assert.True(k.RunUntil(() => reports == 1, 2));
        Assert.Equal(1, k.Server.Kills.Delivery.HeldNotices);
        Wait(k, 10);
        k.Connect(helper);
        helper.Kills.Credited += r => credited.Add(r.KillId);
        Assert.True(k.RunUntil(() => credited.Count == 1, 3));
        Assert.Equal(kill.KillId, credited[0]);
        Assert.Equal(0, k.Server.Kills.Delivery.HeldNotices);
    }

    [Fact]
    public void ARespawnAfterTheDeathWindowGetsIt()
    {
        var k = World(2); var owner = k.Clients[0]; var helper = k.Clients[1];
        int notices = 0, reports = 0;
        helper.Kills.Credited += _ => notices++;
        k.Server.Kills.Reported += _ => reports++;
        k.CharacterDelay = double.PositiveInfinity;
        k.Respawn(helper);
        Kill(k, owner, helper.ReportedPlayerId);
        Assert.True(k.RunUntil(() => reports == 1, 2));
        Wait(k, 20);
        Assert.Equal(0, notices);
        k.CharacterDelay = .1;
        k.Respawn(helper);
        Assert.True(k.RunUntilServerHasCharacter(helper));
        Assert.True(k.RunUntil(() => notices == 1, 2));
        Wait(k, 3);
        Assert.Equal(1, notices);
    }

    [Fact]
    public void TwoReportersGetNeitherUntilOnlyOneRemains()
    {
        var k = World(3); var owner = k.Clients[0]; var genuine = k.Clients[1]; var copy = k.Clients[2];
        long player = genuine.ReportedPlayerId;
        copy.ReportedPlayerId = player;
        Assert.True(k.RunUntilServerHasCharacter(copy));
        int fromGenuine = 0, fromCopy = 0, reports = 0;
        genuine.Kills.Credited += _ => fromGenuine++;
        copy.Kills.Credited += _ => fromCopy++;
        k.Server.Kills.Reported += _ => reports++;
        Kill(k, owner, player);
        Assert.True(k.RunUntil(() => reports == 1, 2));
        Wait(k, 10);
        Assert.Equal((0, 0), (fromGenuine, fromCopy));
        Assert.Equal(1, k.Server.Kills.Delivery.HeldNotices);
        copy.ReportedPlayerId = player + 1;
        Assert.True(k.RunUntil(() => fromGenuine == 1, 3));
        Assert.Equal(0, fromCopy);
    }

    [Fact]
    public void AContributorWhoNeverReturnsIsDroppedAtTheDeadline()
    {
        var k = World(2); var owner = k.Clients[0]; var helper = k.Clients[1];
        int notices = 0, reports = 0;
        helper.Kills.Credited += _ => notices++;
        k.Server.Kills.Reported += _ => reports++;
        k.CharacterDelay = double.PositiveInfinity;
        k.Respawn(helper);
        Kill(k, owner, helper.ReportedPlayerId);
        Assert.True(k.RunUntil(() => reports == 1, 2));
        double forwarded = k.Elapsed;
        Wait(k, 59 - (k.Elapsed - forwarded));
        Assert.Equal(1, k.Server.Kills.Delivery.HeldNotices);
        Wait(k, 1.5);
        Assert.Equal(0, k.Server.Kills.Delivery.HeldNotices);
        k.CharacterDelay = .1;
        k.Respawn(helper);
        Assert.True(k.RunUntilServerHasCharacter(helper));
        Wait(k, 3);
        Assert.Equal(0, notices);
    }

    [Fact]
    public void AtCapacityTheOldestGoesWhileANewerOneStillArrives()
    {
        var k = World(3); var owner = k.Clients[0]; var first = k.Clients[1]; var last = k.Clients[2];
        int fromFirst = 0, reports = 0;
        var fromLast = new List<System.Guid>();
        first.Kills.Credited += _ => fromFirst++;
        last.Kills.Credited += r => fromLast.Add(r.KillId);
        k.Server.Kills.Reported += _ => reports++;
        k.CharacterDelay = double.PositiveInfinity;
        k.Respawn(first);
        k.Respawn(last);
        Kill(k, owner, first.ReportedPlayerId);
        Assert.True(k.RunUntil(() => reports == 1, 2));
        // Seventeen kills of fifteen contributors each fill 255 more places; a last kill naming the newer client is the 257th.
        for (int kill = 0; kill < 17; kill++)
        {
            var players = Enumerable.Range(0, 15).Select(i => 900000L + kill * 15 + i).ToArray();
            Assert.Equal(15, Kill(k, owner, players).Contributions.Where(c => c.PlayerId != 0).Select(c => c.PlayerId).Distinct().Count());
            Assert.True(k.RunUntil(() => reports == kill + 2, 2));
        }
        Assert.Equal(256, k.Server.Kills.Delivery.HeldNotices);
        var newest = Kill(k, owner, last.ReportedPlayerId);
        Assert.True(k.RunUntil(() => reports == 19, 2));
        Assert.Equal(256, k.Server.Kills.Delivery.HeldNotices);
        k.CharacterDelay = .1;
        k.Respawn(first);
        k.Respawn(last);
        Assert.True(k.RunUntilServerHasCharacters());
        Assert.True(k.RunUntil(() => fromLast.Count == 1, 3));
        Wait(k, 3);
        Assert.Equal(newest.KillId, Assert.Single(fromLast));
        Assert.Equal(0, fromFirst);
    }

    [Fact]
    public void AClientGetsOneNoticePerKillWhenAHeldOneFindsItAgain()
    {
        var k = World(2); var owner = k.Clients[0]; var helper = k.Clients[1];
        long now = helper.ReportedPlayerId, later = now + 50;
        int notices = 0;
        helper.Kills.Credited += _ => notices++;
        Kill(k, owner, now, later);
        Assert.True(k.RunUntil(() => notices == 1, 2));
        Assert.Equal(1, k.Server.Kills.Delivery.HeldNotices);
        // The same client's next character carries the other contributor's ID: the held entry resolves to it, but the server
        // sends no second notice of the kill to a connection that already received one.
        helper.ReportedPlayerId = later;
        Assert.True(k.RunUntilServerHasCharacter(helper));
        Assert.True(k.RunUntil(() => k.Server.Kills.Delivery.HeldNotices == 0, 3));
        Wait(k, 2);
        Assert.Equal(1, notices);
    }
}
