using System.Text;
using Volund.Testing;

namespace Volund.Tests;

public class NetKitTests
{
    private static readonly Source Source = new("mod.example", "channel");
    private static readonly byte[] One = { 1 };

    private static NetKit Ready(int clients = 1, int seed = 1)
    {
        var kit = new NetKit(clients, seed);
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Equal(clients, kit.Server.Ready.Count);
        kit.Step(1.01f);
        return kit;
    }

    [Fact]
    public void LocalDeliveryTakesOneUpdatePerSendAndCopiesThePayload()
    {
        var kit = Ready(0);
        var seen = new List<ChannelMessage>();
        Channel channel = null;
        channel = kit.Server.Open(Source, 1, message =>
        {
            seen.Add(message);
            if (seen.Count == 1) channel.ToServer(One);
        });
        var bytes = new byte[] { 42 };
        Assert.Equal(SendResult.Queued, channel.ToServer(bytes));
        bytes[0] = 0;
        Assert.Empty(seen);
        kit.Step();
        Assert.Single(seen);
        Assert.Equal(42, seen[0].Payload[0]);
        Assert.True(seen[0].FromServer);
        Assert.Equal(kit.Server.Peer, seen[0].Sender);
        kit.Step();
        Assert.Equal(2, seen.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void MissingOrMismatchedPeerGetsNoApplicationTraffic(int version)
    {
        var kit = new NetKit(1, options: new NetKitOptions { ClientVersions = new[] { version } });
        var c = kit.Clients[0];
        using var channel = kit.Server.Open(Source, 8, _ => { });
        Assert.Equal(SendResult.NoPeerSupport, channel.ToPeer(c.Peer, One));
        for (int i = 0; i < 5; i++) kit.Step();
        int count = kit.Trace.Count;
        Assert.Equal(SendResult.NoPeerSupport, channel.ToPeer(c.Peer, One));
        Assert.Equal(count, kit.Trace.Count);
        Assert.Empty(kit.Server.Ready);
        Assert.True(c.Connected);
    }

    [Fact]
    public void ServerAndRelayStampTheConnectionIndependentOfApplicationBytes()
    {
        var kit = Ready(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        var direct = new List<ChannelMessage>();
        var relayed = new List<ChannelMessage>();
        using var server = kit.Server.Open(Source, 8, direct.Add);
        using var send = a.Open(Source, 8, _ => { });
        using var receive = b.Open(Source, 8, relayed.Add);
        var bytes = BitConverter.GetBytes(b.Peer);
        Assert.Equal(SendResult.Sent, send.ToServer(bytes));
        Assert.Equal(SendResult.Sent, send.ToPeer(b.Peer, bytes));
        kit.Step();
        kit.Step();
        foreach (var message in new[] { Assert.Single(direct), Assert.Single(relayed) })
        {
            Assert.Equal(a.Peer, message.Sender);
            Assert.False(message.FromServer);
            Assert.Equal(bytes, message.Payload);
        }
        server.ToPeer(b.Peer, One);
        kit.Step();
        Assert.True(relayed.Last().FromServer);
        Assert.Equal(kit.Server.Peer, relayed.Last().Sender);
    }

    [Fact]
    public void ServerDropsClientFramesWithTheServerOnlyDeliveryTag()
    {
        var kit = Ready(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        var messages = new List<ChannelMessage>();
        using var receive = kit.Server.Open(Source, 8, messages.Add);
        using var send = a.Open(Source, 8, _ => { });
        send.ToServer(One);
        var frame = Convert.FromBase64String(kit.Trace.Last().Data);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(1), b.Peer);
        kit.Transmit(a, kit.Server.Peer, frame.ToArray());
        frame[0] = 4; // Only a server can send a stamped delivery.
        kit.Transmit(a, kit.Server.Peer, frame);
        kit.Step();
        Assert.Equal(2, messages.Count);
        Assert.All(messages, m => Assert.Equal(a.Peer, m.Sender));
    }

    [Fact]
    public void GuardMonitorFailsTheStepForAnUnguardedDelivery()
    {
        var kit = Ready();
        kit.CheckGuard(new Control.CallbackGuard(_ => { }));
        Assert.Throws<InvalidOperationException>(() => kit.Step());
    }

    [Fact]
    public void BothEndsEnforceTheirChannelMaximum()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var seen = new List<ChannelMessage>();
        Assert.Throws<ArgumentOutOfRangeException>(() => client.Open(Source, 8193, _ => { }));
        using var a = client.Open(Source, 8192, _ => { });
        using var b = kit.Server.Open(Source, 1, seen.Add);
        Assert.Equal(SendResult.TooLarge, a.ToServer(new byte[8193]));
        Assert.Equal(SendResult.Sent, a.ToServer(new byte[8192]));
        a.ToServer(One);
        kit.Step();
        Assert.Equal(One, Assert.Single(seen).Payload);
    }

    [Theory]
    [InlineData(1, 200)]
    [InlineData(8192, 7)]
    public void RateWindowCountsFramesAndBytesPerConnection(int length, int accepted)
    {
        var kit = Ready(2);
        var seen = new List<ChannelMessage>();
        using var receive = kit.Server.Open(Source, length, seen.Add);
        using var a = kit.Clients[0].Open(Source, length, _ => { });
        using var b = kit.Clients[1].Open(Source, length, _ => { });
        var bytes = new byte[length];
        for (int i = 0; i < accepted + 1; i++) a.ToServer(bytes);
        b.ToServer(bytes);
        kit.Step();
        Assert.Equal(accepted, seen.Count(m => m.Sender == kit.Clients[0].Peer));
        Assert.Single(seen, m => m.Sender == kit.Clients[1].Peer);
        Assert.Equal(1, kit.Server.RateDrops);
        kit.Step(1.01f);
        a.ToServer(bytes);
        kit.Step();
        Assert.Equal(accepted + 2, seen.Count);
    }

    [Theory]
    [InlineData("steam-account", "steam-account", true)]
    [InlineData("", "reported-account", false)]
    public void AdminUsesGameListIdentityAndKeepsSocketProvenance(string socket, string game, bool accepted)
    {
        var kit = Ready();
        var c = kit.Clients[0];
        c.PlatformUser = socket;
        c.ReportedPlatformUser = game;
        c.Backend = accepted ? PeerBackend.Steam : PeerBackend.PlayFab;
        Assert.True(kit.Server.TryIdentify(c.Peer, out var who));
        Assert.Equal(socket, who.PlatformUser);
        Assert.Equal(game, who.ReportedPlatformUser);
        Assert.Equal(c.Backend, who.Backend);
        Assert.Equal(c.ReportedCharacter, who.ReportedCharacter);
        Assert.Equal(c.ReportedPlayerId, who.ReportedPlayerId);
        Assert.False(c.TryIdentify(c.Peer, out _));
        var answers = new List<bool?>();
        c.AskAdmin(answers.Add);
        kit.Step(); kit.Step();
        kit.Server.AdminList.Add(game);
        c.AskAdmin(answers.Add);
        kit.Step(); kit.Step();
        kit.Link(kit.Server, c).Hold();
        c.AskAdmin(answers.Add);
        kit.Step(); kit.Step(5.1f);
        kit.Link(kit.Server, c).Release();
        kit.Step();
        Assert.Equal(new bool?[] { false, true, null }, answers);
    }

    // An unguarded server may hold an admin list a client sent it, so no remote connection is an admin then.
    [Fact]
    public void WithoutTheAdminListGuardNoRemoteConnectionIsAnAdmin()
    {
        var kit = Ready();
        var c = kit.Clients[0];
        kit.Server.AdminList.Add(c.ReportedPlatformUser);
        bool? Ask()
        {
            var answers = new List<bool?>();
            c.AskAdmin(answers.Add);
            Assert.True(kit.RunUntil(() => answers.Count == 1, 1));
            return answers[0];
        }
        bool? AskHost()
        {
            var answers = new List<bool?>();
            kit.Server.AskAdmin(answers.Add);
            Assert.True(kit.RunUntil(() => answers.Count == 1, 1));
            return answers[0];
        }
        Assert.True(kit.Server.IsAdmin(c.Peer));
        Assert.True(Ask());
        kit.Server.AdminListGuarded = false;
        Assert.False(kit.Server.IsAdmin(c.Peer));
        Assert.False(Ask());
        Assert.False(kit.Server.IsAdmin(kit.Server.Peer));
        Assert.True(AskHost());
        kit.Server.AdminListGuarded = true;
        Assert.True(Ask());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheServersOwnPeerIdRequiresALocalPlayer(bool dedicated)
    {
        var kit = new NetKit(1) { DedicatedServer = dedicated };
        Assert.Empty(kit.Server.AdminList);
        Assert.Equal(!dedicated, kit.Server.IsAdmin(kit.Server.Peer));
    }

    [Fact]
    public void RelogLeavesOldAdminQueryToTimeOutAndLoopbackUsesTheRealRelay()
    {
        var kit = Ready();
        var c = kit.Clients[0];
        var answers = new List<bool?>();
        c.AskAdmin(answers.Add);
        kit.Relog(c);
        kit.Step(); kit.Step();
        Assert.Empty(answers);
        kit.Step(5);
        Assert.Null(Assert.Single(answers));
        var received = new List<ChannelMessage>();
        using var relay = kit.Server.Open(Source, 1, _ => { });
        using var channel = c.Open(Source, 1, received.Add);
        Assert.Equal(SendResult.Sent, channel.ToPeer(c.Peer, One));
        kit.Step();
        Assert.Empty(received);
        kit.Step();
        var message = Assert.Single(received);
        Assert.Equal(c.Peer, message.Sender);
        Assert.False(message.FromServer);
    }

    [Fact]
    public void ThrowingHandlerIsLoggedAndLaterMessagesRunInsideTheGuard()
    {
        var kit = Ready();
        int calls = 0;
        using var receiver = kit.Server.Open(Source, 1, m =>
        {
            calls++;
            if (calls == 1) throw new InvalidOperationException("consumer failure");
        });
        using var sender = kit.Clients[0].Open(Source, 1, _ => { });
        sender.ToServer(One); sender.ToServer(One);
        kit.Step();
        Assert.Equal(2, calls);
        Assert.Contains(kit.Trace, line => line.Data.Contains("consumer failure"));
    }

    [Fact]
    public void RelogDropsHeldTrafficAndPreservesPlayerAndAccount()
    {
        var kit = Ready();
        var c = kit.Clients[0];
        var seen = new List<ChannelMessage>();
        using var receive = kit.Server.Open(Source, 1, seen.Add);
        using var send = c.Open(Source, 1, _ => { });
        kit.Link(c, kit.Server).Hold();
        send.ToServer(One);
        Assert.True(kit.Server.TryIdentify(c.Peer, out var before));
        kit.Relog(c);
        kit.Link(c, kit.Server).Release();
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Empty(seen);
        Assert.DoesNotContain(before.Peer, kit.Server.Ready);
        Assert.True(kit.RunUntilServerHasCharacter(c));
        Assert.True(kit.Server.TryIdentify(c.Peer, out var after));
        Assert.NotEqual(before.Peer, after.Peer);
        Assert.NotEqual(before.ReportedCharacter, after.ReportedCharacter);
        Assert.Equal(before.PlatformUser, after.PlatformUser);
        Assert.Equal(before.ReportedPlayerId, after.ReportedPlayerId);
        send.ToServer(One);
        kit.Step();
        Assert.Equal(after.Peer, Assert.Single(seen).Sender);
    }

    [Fact]
    public void DirectionalFaultsAndClockOffsets()
    {
        var kit = Ready();
        var c = kit.Clients[0];
        var onServer = new List<ChannelMessage>();
        var onClient = new List<ChannelMessage>();
        using var a = c.Open(Source, 1, onClient.Add);
        using var s = kit.Server.Open(Source, 1, onServer.Add);
        var link = kit.Link(c, kit.Server);
        link.Duplicate = 1;
        link.Delay = 1;
        link.Hold();
        a.ToServer(One);
        s.ToPeer(c.Peer, One);
        kit.Step(.1f);
        Assert.Single(onClient);
        Assert.Empty(onServer);
        link.Release();
        kit.Step(.2f);
        Assert.Empty(onServer);
        kit.Step(1);
        Assert.Equal(2, onServer.Count);
        link.Loss = 1;
        a.ToServer(One);
        kit.Step(2);
        link.Loss = 0;
        link.Hold();
        a.ToServer(One);
        link.Disconnected = true;
        a.ToServer(One);
        link.Disconnected = false;
        link.Release();
        kit.Step(2);
        Assert.Equal(2, onServer.Count);
        c.ClockOffset = 7;
        kit.JumpWorldTime(-100);
        Assert.Equal(kit.Server.WorldTime + 7, c.WorldTime);
    }

    [Fact]
    public void SameSeedReproducesTheTraceByteForByteAndReorderingCanOvertake()
    {
        static (byte[] Trace, List<byte> Order) Run(int seed, bool reorder)
        {
            var kit = Ready(seed: seed);
            var c = kit.Clients[0];
            var values = new List<byte>();
            using var s = kit.Server.Open(Source, 1, m => values.Add(m.Payload[0]));
            using var a = c.Open(Source, 1, _ => { });
            var link = kit.Link(c, kit.Server);
            link.Jitter = .2;
            link.Reorder = reorder ? .3 : 0;
            for (byte i = 0; i < 25; i++) a.ToServer(new[] { i });
            Assert.True(kit.RunUntil(() => values.Count == 25, 2));
            return (Encoding.UTF8.GetBytes(string.Join("\n", kit.Trace)), values);
        }

        var ordered = Run(17, false).Order;
        Assert.Equal(Enumerable.Range(0, 25).Select(i => (byte)i), ordered);
        var a = Run(17, true);
        Assert.NotEqual(ordered, a.Order);
        Assert.Equal(a.Trace, Run(17, true).Trace);
        Assert.NotEqual(a.Trace, Run(18, true).Trace);
    }
}
