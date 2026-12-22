using System.Buffers.Binary;
using System.Numerics;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing.Tests;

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
        k.Link(k.Server, a).QueuedBytes = 8192;
        k.CharacterDelay = .1;
        k.Respawn(a);
        Assert.True(k.RunUntilServerHasCharacter(a));
        Assert.True(k.RunUntil(() => d.PendingNotices == 1 && d.HeldNotices == 0, 3));
        b.ReportedPlayerId = player;
        Assert.True(k.RunUntilServerHasCharacter(b));
        k.Link(k.Server, a).QueuedBytes = 0;
        Wait(k, 3);
        Assert.Equal((0, 0), (NoticeFrames(k, a), NoticeFrames(k, b)));
        Assert.Equal(1, d.HeldNotices);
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
        helper.ReportedPlayerId = later;
        Assert.True(k.RunUntilServerHasCharacter(helper));
        Assert.True(k.RunUntil(() => k.Server.Kills.Delivery.HeldNotices == 0, 3));
        Wait(k, 2);
        Assert.Equal(1, notices);
    }

    private sealed class ClosingServer : IPeerTransport, IKillWorld
    {
        internal const long Player = 77;
        internal readonly PeerProtocol Peers;
        internal readonly KillDelivery Delivery;
        internal readonly Dictionary<long, long> Characters = new();
        internal readonly HashSet<long> Closed = new();
        internal readonly List<long> Notices = new();
        internal int Queue;

        internal ClosingServer()
        {
            var guard = new CallbackGuard(_ => { });
            Peers = new PeerProtocol(this, guard) { Local = 1, Server = 1 };
            Delivery = new KillDelivery(Peers, guard, this);
        }

        public double Now { get; private set; }
        public bool Available => true;
        public bool Transmit(long peer, byte[] frame)
        {
            if (Closed.Contains(peer)) return false;
            if (frame.Length > 17) Notices.Add(peer);
            return true;
        }
        public bool Admin(long peer) => false;
        public bool HostAdmin() => true;
        public int QueuedBytes(long peer) => Queue;
        public void Warn(string error) => throw new InvalidOperationException(error);
        long IKillWorld.Player(PeerConnection connection) => Characters.GetValueOrDefault(connection.Peer);

        internal void Join(long peer, long player)
        {
            Peers.Connect(peer);
            var hello = new byte[9];
            BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(1), PeerProtocol.Version);
            Peers.Receive(peer, hello);
            Characters[peer] = player;
        }

        internal void Kill(params long[] players) => Delivery.Submit(new KillReport(new ObjectKey(1, 2), 0, 0, 0, default,
            new LethalHit(Guid.NewGuid(), "Fall", "", 0, ""),
            players.Select(p => new Contribution(p, default, ContributionKind.Hit, "", "", "", 0, 0, 1, 1)).ToArray()));

        internal void Step(double seconds = .02)
        {
            Now += seconds;
            Peers.Update();
            Delivery.Update();
        }

        internal void Steps(int count, double seconds = .02)
        {
            for (int i = 0; i < count; i++) Step(seconds);
        }
    }

    [Theory]
    [InlineData("first send")]
    [InlineData("retry")]
    [InlineData("redelivery")]
    public void ANoticeForAConnectionThatClosedArrivesOnceAfterTheReturn(string when)
    {
        var server = new ClosingServer();
        server.Join(2, when == "redelivery" ? 0 : ClosingServer.Player);
        if (when == "first send") server.Closed.Add(2);
        if (when == "retry") server.Queue = 8192;
        server.Kill(ClosingServer.Player);
        server.Steps(3);
        if (when == "retry") Assert.Equal((1, 0), (server.Delivery.PendingNotices, server.Delivery.HeldNotices));
        else Assert.Equal((0, 1), (server.Delivery.PendingNotices, server.Delivery.HeldNotices));

        server.Closed.Add(2);
        server.Queue = 0;
        server.Characters[2] = ClosingServer.Player;
        server.Steps(4, 1);
        Assert.Equal((0, 1), (server.Delivery.PendingNotices, server.Delivery.HeldNotices));
        Assert.Empty(server.Notices);

        server.Peers.Disconnect(2);
        server.Characters.Remove(2);
        server.Join(3, ClosingServer.Player);
        server.Steps(4, 1);
        Assert.Equal(new[] { 3L }, server.Notices);
        Assert.Equal((0, 0), (server.Delivery.PendingNotices, server.Delivery.HeldNotices));
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("room")]
    [InlineData("full")]
    public void ARetryIsTriedOnceMoreWhenItsTimeIsUp(string socket)
    {
        var server = new ClosingServer();
        server.Join(2, ClosingServer.Player);
        server.Queue = 8192;
        server.Kill(ClosingServer.Player);
        server.Steps(3);
        server.Steps(4, 1);
        Assert.Equal((1, 0), (server.Delivery.PendingNotices, server.Delivery.HeldNotices));

        if (socket == "closed") server.Closed.Add(2);
        if (socket != "full") server.Queue = 0;
        server.Step(1.5);
        Assert.Equal((0, socket == "closed" ? 1 : 0), (server.Delivery.PendingNotices, server.Delivery.HeldNotices));
        Assert.Equal(socket == "room" ? new[] { 2L } : new long[0], server.Notices);
        if (socket != "closed") return;

        server.Steps(53, 1);
        Assert.Equal(1, server.Delivery.HeldNotices);
        server.Peers.Disconnect(2);
        server.Characters.Remove(2);
        server.Join(3, ClosingServer.Player);
        server.Steps(1, 1);
        Assert.Equal(new[] { 3L }, server.Notices);
        server.Steps(3, 1);
        Assert.Equal((0, 0, 1), (server.Delivery.PendingNotices, server.Delivery.HeldNotices, server.Notices.Count));
    }

    [Fact]
    public void ARetryThatEndsOnAClosedConnectionKeepsItsHoldTime()
    {
        var server = new ClosingServer();
        server.Join(2, ClosingServer.Player);
        server.Queue = 8192;
        server.Kill(ClosingServer.Player);
        server.Steps(3);
        server.Closed.Add(2);
        server.Queue = 0;
        server.Step(5.5);
        server.Steps(54, 1);
        Assert.Equal(1, server.Delivery.HeldNotices);
        server.Steps(1, 1);
        Assert.Equal(0, server.Delivery.HeldNotices);
    }

    [Fact]
    public void AClosedConnectionDoesNotHoldUpOrDuplicateTheOtherHeldNotices()
    {
        var server = new ClosingServer();
        server.Join(2, 0);
        server.Join(3, 0);
        server.Kill(ClosingServer.Player, ClosingServer.Player + 1, ClosingServer.Player + 2);
        server.Kill(ClosingServer.Player, ClosingServer.Player + 1);
        server.Steps(3);
        Assert.Equal(5, server.Delivery.HeldNotices);

        server.Closed.Add(2);
        server.Characters[2] = ClosingServer.Player;
        server.Characters[3] = ClosingServer.Player + 1;
        server.Steps(3, 1);
        Assert.Equal(new[] { 3L, 3L }, server.Notices);
        Assert.Equal(3, server.Delivery.HeldNotices);

        server.Peers.Disconnect(2);
        server.Join(4, ClosingServer.Player);
        server.Steps(3, 1);
        Assert.Equal(new[] { 3L, 3L, 4L, 4L }, server.Notices);
        Assert.Equal(1, server.Delivery.HeldNotices);
    }

    [Fact]
    public void ANoticeForAClosedConnectionKeepsItsHoldTime()
    {
        var server = new ClosingServer();
        server.Join(2, ClosingServer.Player);
        server.Closed.Add(2);
        server.Kill(ClosingServer.Player);
        server.Steps(3);
        server.Steps(59, 1);
        Assert.Equal(1, server.Delivery.HeldNotices);
        server.Steps(2, 1);
        Assert.Equal(0, server.Delivery.HeldNotices);
    }
}
