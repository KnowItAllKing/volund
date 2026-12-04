using System.Buffers.Binary;
using System.Text;
using Volund.Control;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class PeerProtocolTests
{
    private static readonly Source Source = new("mod.example", "channel");
    private static readonly byte[] One = { 1 };

    private static NetKit Ready(int clients = 1, int seed = 1, NetKitOptions options = null)
    {
        var kit = new NetKit(clients, seed, options);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        return kit;
    }

    private sealed class FakeTransport : IPeerTransport
    {
        public double Now { get; set; }
        public bool Available { get; set; } = true;
        public int QueueBytes { get; set; }
        public readonly HashSet<long> Fail = new();
        public readonly List<(long Peer, byte[] Frame)> Sent = new();
        public readonly List<string> Warnings = new();
        public bool Transmit(long peer, byte[] frame) { Sent.Add((peer, frame)); return !Fail.Contains(peer); }
        public readonly List<string> AdminChecks = new();
        public bool Admin(long peer) { AdminChecks.Add("remote " + peer); return false; }
        public bool HostAdmin() { AdminChecks.Add("host"); return true; }
        public int QueuedBytes(long peer) => QueueBytes;
        public void Warn(string error) => Warnings.Add(error);
    }

    // A local handle belongs to one session: a reconnect or world switch ends it, and it is never current without a server.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALocalHandleIsCurrentOnlyInItsOwnSessionAndWithAServer(bool host)
    {
        var t = new FakeTransport();
        long local = host ? 1 : 2;
        var p = new PeerProtocol(t, new CallbackGuard(_ => { })) { Local = local, Server = 1 };
        var first = p.Connection(local);
        Assert.Equal(local, first.Peer);
        Assert.True(p.IsCurrent(first));
        if (host) p.Reset();
        else
        {
            p.Connect(1);
            p.Disconnect(1);
        }
        p.Local = local; p.Server = 1;
        var second = p.Connection(local);
        Assert.False(p.IsCurrent(first));
        Assert.True(p.IsCurrent(second));
        Assert.NotEqual(first, second);
        Assert.Equal(first.Peer, second.Peer);
        p.Server = 0;
        Assert.False(p.IsCurrent(second));
        p.Server = 1;
        Assert.True(p.IsCurrent(second));
    }

    private static byte[] Hello()
    {
        var f = new byte[9];
        BinaryPrimitives.WriteInt64LittleEndian(f.AsSpan(1), PeerProtocol.Version);
        return f;
    }

    private static byte[] DataFrame(byte kind, long value, string key, byte[] payload)
    {
        var name = Encoding.UTF8.GetBytes(key);
        var f = new byte[11 + name.Length + payload.Length];
        f[0] = kind;
        BinaryPrimitives.WriteInt64LittleEndian(f.AsSpan(1), value);
        BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(9), (ushort)name.Length);
        name.CopyTo(f, 11);
        payload.CopyTo(f, 11 + name.Length);
        return f;
    }

    private const string Key = "11/mod.examplechannel";

    [Fact]
    public void LocalAdminAnswersRunOnTheNextUpdate()
    {
        var kit = Ready();
        var log = new List<string>();
        using var server = kit.Server.Open(Source, 1, _ =>
        {
            log.Add("handler-start");
            kit.Server.AskAdmin(a => log.Add("answer " + a));
            log.Add("handler-end");
        });
        using var client = kit.Clients[0].Open(Source, 1, _ => { });
        client.ToServer(One);
        kit.Step();
        Assert.Equal(new[] { "handler-start", "handler-end" }, log);
        kit.Step();
        Assert.Equal("answer True", log.Last());
        var outside = new List<bool?>();
        kit.Server.AskAdmin(outside.Add);
        Assert.Empty(outside);
        kit.Step();
        Assert.True(Assert.Single(outside));
    }

    [Fact]
    public void BroadcastAttemptsEveryPeerAndReportsPartialDelivery()
    {
        var t = new FakeTransport();
        var p = new PeerProtocol(t, new CallbackGuard(_ => { })) { Local = 1, Server = 1 };
        foreach (long peer in new long[] { 2, 3, 4 }) { p.Connect(peer); p.Receive(peer, Hello()); }
        Assert.Equal(new long[] { 2, 3, 4 }, p.Ready);
        var ch = p.Open(Source, 8, _ => { });
        t.Sent.Clear();
        t.Fail.Add(3);
        Assert.Equal(SendResult.Partial, ch.ToAll(One, out var outcomes));
        Assert.Equal(SendResult.Sent, outcomes[2]);
        Assert.Equal(SendResult.NotConnected, outcomes[3]);
        Assert.Equal(SendResult.Sent, outcomes[4]);
        Assert.Contains(t.Sent, s => s.Peer == 2);
        Assert.Contains(t.Sent, s => s.Peer == 4);
    }

    [Fact]
    public void HandshakeCompletesWhenTheServersFirstHelloIsLost()
    {
        var kit = new NetKit(1);
        var down = kit.Link(kit.Server, kit.Clients[0]);
        down.Disconnected = true; // discards the in-flight server Hello
        down.Disconnected = false;
        for (int i = 0; i < 6; i++) kit.Step();
        Assert.Single(kit.Server.Ready);
        Assert.Single(kit.Clients[0].Ready);
    }

    [Fact]
    public void HandshakeCompletesWhenTheClientsFirstHelloIsLost()
    {
        var kit = new NetKit(1, options: new NetKitOptions { ClientRegistersFirst = true });
        var up = kit.Link(kit.Clients[0], kit.Server);
        up.Disconnected = true;
        up.Disconnected = false;
        for (int i = 0; i < 6; i++) kit.Step();
        Assert.Single(kit.Server.Ready);
        Assert.Single(kit.Clients[0].Ready);
    }

    [Fact]
    public void MismatchedPeerDataIsDroppedOnReceipt()
    {
        var kit = new NetKit(1, options: new NetKitOptions { ClientVersions = new[] { 99 } });
        for (int i = 0; i < 4; i++) kit.Step();
        var seen = new List<ChannelMessage>();
        using var server = kit.Server.Open(Source, 8, seen.Add);
        kit.Transmit(kit.Clients[0], kit.Server.Peer, DataFrame(2, kit.Server.Peer, Key, One));
        kit.Step();
        Assert.Empty(seen);
    }

    [Fact]
    public void DataBeforeAnnouncementIsDropped()
    {
        var t = new FakeTransport();
        var p = new PeerProtocol(t, new CallbackGuard(_ => { })) { Local = 1, Server = 1 };
        var seen = new List<ChannelMessage>();
        p.Open(Source, 8, seen.Add);
        p.Connect(2);
        Assert.True(p.Admit(2, 40));
        p.Receive(2, DataFrame(2, 1, Key, One));
        p.Update();
        Assert.Empty(seen);
    }

    [Fact]
    public void HandlerWarningsAreLimitedAndCounted()
    {
        var kit = Ready();
        using var server = kit.Server.Open(Source, 1, _ => throw new InvalidOperationException("bad input"));
        using var client = kit.Clients[0].Open(Source, 1, _ => { });
        for (int i = 0; i < 250; i++) client.ToServer(One);
        kit.Step();
        Assert.Single(kit.Trace, l => l.Data.Contains("bad input"));
        Assert.Equal(199, kit.Server.SuppressedWarnings);
    }

    [Fact]
    public void AskAdminBeforeReadyYieldsNullForAnAdmin()
    {
        var kit = new NetKit(1);
        var c = kit.Clients[0];
        kit.Server.AdminList.Add(c.ReportedPlatformUser);
        var answers = new List<bool?>();
        c.AskAdmin(answers.Add);
        Assert.True(kit.RunUntil(() => answers.Count > 0, 10));
        Assert.Null(answers[0]);
        c.AskAdmin(answers.Add);
        Assert.True(kit.RunUntil(() => answers.Count > 1, 10));
        Assert.True(answers[1]);
    }

    [Fact]
    public void RelayNeedsTheServerRegistration()
    {
        var kit = Ready(2);
        var seen = new List<ChannelMessage>();
        using var a = kit.Clients[0].Open(Source, 1, _ => { });
        using var b = kit.Clients[1].Open(Source, 1, seen.Add);
        Assert.Equal(SendResult.Sent, a.ToPeer(kit.Clients[1].Peer, One));
        kit.Step(); kit.Step();
        Assert.Empty(seen);
    }

    [Fact]
    public void SendToDepartedPeerReportsNoPeerSupport()
    {
        var kit = Ready(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        using var ca = a.Open(Source, 1, _ => { });
        long gone = b.Peer;
        kit.Disconnect(b);
        kit.Step(); kit.Step();
        Assert.Equal(SendResult.NoPeerSupport, ca.ToPeer(gone, One));
    }

    [Fact]
    public void PendingFrameIsDiscardedWhenItsConnectionCloses()
    {
        var t = new FakeTransport();
        var p = new PeerProtocol(t, new CallbackGuard(_ => { })) { Local = 1, Server = 1 };
        var seen = new List<ChannelMessage>();
        p.Open(Source, 8, seen.Add);
        p.Connect(2);
        p.Receive(2, Hello());
        p.Receive(2, DataFrame(2, 1, Key, One));
        p.Disconnect(2);
        p.Update();
        Assert.Empty(seen);
    }

    [Fact]
    public void DisposeThenReopenOutsideACallback()
    {
        var kit = Ready();
        var first = kit.Server.Open(Source, 1, _ => { });
        first.Dispose();
        using var second = kit.Server.Open(Source, 1, _ => { });
        Assert.Equal(SendResult.Unavailable, first.ToPeer(kit.Clients[0].Peer, One));
        Assert.Equal(SendResult.Sent, second.ToPeer(kit.Clients[0].Peer, One));
    }

    [Fact]
    public void DeterminismUnderHeavyFaults()
    {
        static string Run(int seed)
        {
            var kit = new NetKit(3, seed);
            var channels = new List<Channel>();
            channels.Add(kit.Server.Open(Source, 16, _ => { }));
            foreach (var c in kit.Clients) channels.Add(c.Open(Source, 16, _ => { }));
            foreach (var c in kit.Clients)
                foreach (var l in new[] { kit.Link(kit.Server, c), kit.Link(c, kit.Server) })
                { l.Loss = .1; l.Duplicate = .2; l.Jitter = .05; l.Reorder = .1; l.Delay = .01; }
            for (int step = 0; step < 300; step++)
            {
                var from = kit.Clients[step % 3];
                channels[1 + step % 3].ToServer(new[] { (byte)step });
                channels[1 + step % 3].ToPeer(kit.Clients[(step + 1) % 3].Peer, new[] { (byte)step });
                if (step % 7 == 0) channels[0].ToAll(new[] { (byte)step });
                if (step == 150) kit.Relog(kit.Clients[1]);
                kit.Step();
            }
            return string.Join("\n", kit.Trace);
        }
        var a = Run(5);
        Assert.Equal(a, Run(5));
        Assert.NotEqual(a, Run(6));
    }
    [Fact]
    public void ClientRejectsNonServerLinkAndServerRejectsUnsupportedRelayDestination()
    {
        var t = new FakeTransport();
        var p = new PeerProtocol(t, new CallbackGuard(_ => { })) { Local = 1, Server = 2 };
        var seen = new List<ChannelMessage>();
        p.Open(Source, 1, seen.Add);
        p.Connect(3);
        p.Receive(3, Hello());
        p.Receive(3, DataFrame(2, 1, Key, One));
        p.Update();
        Assert.Empty(seen);
        p.Server = 1;
        p.Connect(4);
        var mismatch = Hello(); mismatch[1] = 99;
        p.Receive(4, mismatch);
        var relay = DataFrame(3, 4, Key, One.Concat(BitConverter.GetBytes(2L)).ToArray());
        t.Sent.Clear();
        p.Receive(3, relay);
        Assert.Empty(t.Sent);
        p.Receive(3, DataFrame(4, p.Local, Key, One.Concat(BitConverter.GetBytes(1L)).ToArray()));
        p.Update();
        Assert.Empty(seen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheLateHelloArrivesAndBothConnectionsJoinExactlyOnce(bool clientFirst)
    {
        var kit = new NetKit(1, options: new NetKitOptions { ClientRegistersFirst = clientFirst });
        var client = kit.Clients[0];
        int serverJoins = 0, clientJoins = 0;
        kit.Server.Joined += _ => serverJoins++;
        client.Joined += _ => clientJoins++;
        var early = clientFirst ? client : kit.Server;
        var late = clientFirst ? kit.Server : client;
        for (int i = 0; i < 5; i++) kit.Step();
        var hellos = kit.Trace.Where(e => e.Kind == "receive" && Convert.FromBase64String(e.Data)[0] == 0);
        Assert.Equal(late.Peer, Assert.Single(hellos).From);
        Assert.Contains(kit.Trace, e => e.Kind == "receive" && e.From == early.Peer && Convert.FromBase64String(e.Data)[0] == 1);
        Assert.Equal(1, clientJoins);
        Assert.Equal(1, serverJoins);
    }

    [Fact]
    public void BroadcastWithoutRecipientsEnforcesItsSizeAndLoopbackHasABudget()
    {
        var kit = Ready(0);
        var c = kit.Server.Open(Source, 1, _ => { });
        Assert.Equal(SendResult.Sent, c.ToAll(One, out var results));
        Assert.Empty(results);
        Assert.Equal(SendResult.TooLarge, c.ToAll(new byte[2]));
        for (int i = 0; i < 200; i++) Assert.Equal(SendResult.Queued, c.ToServer(One));
        Assert.Equal(SendResult.RateLimited, c.ToServer(One));
    }

    [Fact]
    public void RelaysRespectTheServerMaximumAndEachSendersByteShare()
    {
        var kit = Ready(3);
        var a = kit.Clients[0]; var b = kit.Clients[1]; var target = kit.Clients[2];
        var seen = new List<ChannelMessage>();
        var server = kit.Server.Open(Source, 1, _ => { });
        a.Open(Source, 8192, _ => { }).ToPeer(target.Peer, new byte[2]);
        target.Open(Source, 8192, seen.Add);
        kit.Step(); kit.Step();
        Assert.Empty(seen);
        server.Dispose();
        kit.Server.Open(Source, 8192, _ => { });
        var sourceB = b.Open(Source, 8192, _ => { });
        using var first = a.Open(new Source("mod.example", "bulk"), 8192, _ => { });
        kit.Server.Open(new Source("mod.example", "bulk"), 8192, _ => { });
        target.Open(new Source("mod.example", "bulk"), 8192, seen.Add);
        first.ToPeer(target.Peer, new byte[4000]);
        first.ToPeer(target.Peer, new byte[4000]);
        sourceB.ToPeer(target.Peer, new byte[4000]);
        kit.Step(); kit.Step();
        Assert.Equal(new[] { a.Peer, b.Peer }, seen.Select(m => m.Sender));
        Assert.Equal(1, kit.Server.RelayDrops);
    }

    [Fact]
    public void TimelyClientAnswerWaitsForUpdateAndUnsentQueriesCannotAcceptAnswers()
    {
        var t = new FakeTransport();
        var p = new PeerProtocol(t, new CallbackGuard(_ => { })) { Local = 2, Server = 1 };
        var answers = new List<bool?>();
        p.Connect(1);
        p.AskAdmin(answers.Add);
        p.Receive(1, Hello());
        var response = new byte[9];
        response[0] = 6;
        BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(1), 1);
        p.Receive(1, response);
        p.Update();
        Assert.Empty(answers);
        p.AskAdmin(answers.Add);
        response = t.Sent.Last().Frame.ToArray();
        response[0] = 6;
        p.Receive(1, response);
        Assert.Empty(answers);
        p.Update();
        Assert.True(Assert.Single(answers));
        t.Now = 6; p.Update();
        Assert.Equal(new bool?[] { true, null }, answers);
    }

    [Fact]
    public void LateOrPreviousConnectionAdminAnswersDoNotCompleteTheRequest()
    {
        var t = new FakeTransport();
        var p = new PeerProtocol(t, new CallbackGuard(_ => { })) { Local = 2, Server = 1 };
        var answers = new List<bool?>();
        p.Connect(1); p.Receive(1, Hello());
        p.AskAdmin(answers.Add);
        var reply = t.Sent.Last().Frame.ToArray(); reply[0] = 6;
        t.Now = 5;
        p.Receive(1, reply);
        Assert.Empty(answers);
        p.Update();
        Assert.Null(Assert.Single(answers));
        p.AskAdmin(answers.Add);
        reply = t.Sent.Last().Frame.ToArray(); reply[0] = 6;
        p.Disconnect(1); p.Connect(1); p.Receive(1, Hello());
        p.Receive(1, reply);
        p.Update();
        Assert.Single(answers);
        t.Now = 11; p.Update();
        Assert.Equal(new bool?[] { null, null }, answers);
    }

    [Fact]
    public void ClosedRegistrationLosesItsQueuedDeliveriesAndDistinctSourceKeysCanCoexist()
    {
        var kit = Ready(0);
        int calls = 0;
        var a = kit.Server.Open(new Source("ab", "c"), 1, _ => calls++);
        var b = kit.Server.Open(new Source("a", "bc"), 1, _ => calls++);
        a.ToServer(One); b.ToServer(One);
        a.Dispose();
        kit.Step();
        Assert.Equal(1, calls);
    }

    [Fact]
    public void HeldTrafficStaysHeldPastItsDueTime()
    {
        var kit = Ready();
        int calls = 0;
        var c = kit.Clients[0];
        kit.Server.Open(Source, 1, _ => calls++);
        kit.Link(c, kit.Server).Hold();
        c.Open(Source, 1, _ => { }).ToServer(One);
        kit.Step(1);
        Assert.Equal(0, calls);
        kit.Link(c, kit.Server).Release();
        kit.Step();
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ShutdownCompletesPendingQueriesAtTheNextLibraryUpdate()
    {
        var p = new PeerProtocol(new FakeTransport(), new CallbackGuard(_ => { })) { Local = 2, Server = 1 };
        var answers = new List<bool?>();
        p.AskAdmin(answers.Add);
        p.Shutdown();
        Assert.Empty(answers);
        p.Update();
        Assert.Null(Assert.Single(answers));
    }

    [Fact]
    public void ReusedIdGetsFreshIdentityBudgetAndGeneration()
    {
        var kit = new NetKit(2);
        var joined = new List<PeerConnection>(); var left = new List<PeerConnection>();
        kit.Server.Joined += joined.Add; kit.Server.Left += left.Add;
        for (int i = 0; i < 5; i++) kit.Step();
        var a = kit.Clients[0]; var b = kit.Clients[1];
        long old = a.Peer;
        kit.Server.Open(Source, 1, _ => { });
        var flood = a.Open(Source, 1, _ => { });
        for (int i = 0; i < 201; i++) flood.ToServer(One);
        kit.Step();
        long drops = kit.Server.RateDrops;
        Assert.True(drops > 0);
        kit.Disconnect(a);
        kit.Relog(b, old);
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.True(kit.RunUntilServerHasCharacter(b));
        Assert.True(kit.Server.TryIdentify(old, out var identity));
        Assert.Equal(b.PlatformUser, identity.PlatformUser);
        Assert.Equal(b.ReportedPlayerId, identity.ReportedPlayerId);
        var generations = joined.Where(c => c.Peer == old).Select(c => c.Generation).ToArray();
        Assert.Equal(2, generations.Length);
        Assert.NotEqual(generations[0], generations[1]);
        Assert.Equal(generations[0], Assert.Single(left, c => c.Peer == old).Generation);
        b.Open(Source, 1, _ => { }).ToServer(One);
        kit.Step();
        Assert.Equal(drops, kit.Server.RateDrops);
    }

    [Fact]
    public void HeldRelayCannotReachANewConnectionWithTheSamePeerId()
    {
        var kit = Ready(2);
        var a = kit.Clients[0]; var b = kit.Clients[1];
        var seen = new List<ChannelMessage>();
        var joined = new List<PeerConnection>();
        kit.Server.Joined += joined.Add;
        kit.Relog(b, b.Peer);
        for (int i = 0; i < 5; i++) kit.Step();
        var original = Assert.Single(joined);
        var server = kit.Server.Open(Source, 1, _ => { });
        var send = a.Open(Source, 1, _ => { });
        b.Open(Source, 1, seen.Add);
        kit.Link(a, kit.Server).Hold();
        Assert.Equal(SendResult.Sent, send.ToPeer(b.Peer, One));
        kit.Relog(b, b.Peer);
        for (int i = 0; i < 5; i++) kit.Step();
        kit.Link(a, kit.Server).Release();
        kit.Step(); kit.Step();
        Assert.Empty(seen);
        Assert.Equal(SendResult.NotConnected, server.ToPeer(original, One));
        kit.Link(kit.Server, b).QueuedBytes = 10240;
        Assert.Equal(SendResult.RateLimited, server.ToPeer(joined.Last(), One));
        Assert.Equal(SendResult.Sent, send.ToPeer(b.Peer, One));
        kit.Step(); kit.Step();
        Assert.Equal(1, kit.Server.RelayDrops);
        Assert.Empty(seen);
    }

    [Fact]
    public void ServerRestartInvalidatesHandlesAndAllowsFreshRegistrations()
    {
        var kit = Ready();
        var old = kit.Server.Open(Source, 1, _ => { });
        int calls = 0;
        kit.ServerStarted += server => server.Open(Source, 1, _ => calls++);
        kit.RestartServer();
        Assert.Equal(SendResult.Unavailable, old.ToServer(One));
        for (int i = 0; i < 5; i++) kit.Step();
        kit.Clients[0].Open(Source, 1, _ => { }).ToServer(One);
        kit.Step();
        Assert.Equal(1, calls);
    }

    private static PeerProtocol ConnectedServer(FakeTransport transport, CallbackGuard guard)
    {
        var protocol = new PeerProtocol(transport, guard) { Local = 1, Server = 1 };
        protocol.Connect(2);
        protocol.Receive(2, Hello());
        Assert.Equal(new long[] { 2 }, protocol.Ready);
        return protocol;
    }

    [Fact]
    public void TransmitFailureAtFlushDropsOnceAsDisconnected()
    {
        var transport = new FakeTransport { QueueBytes = 10240 };
        var guard = new CallbackGuard(_ => { });
        var protocol = ConnectedServer(transport, guard);
        var drops = new List<(KeptSendDrop Drop, bool Guarded)>();
        using var channel = protocol.Open(Source, 64, _ => { },
            new ChannelOptions { KeepSeconds = 5, OnDropped = d => drops.Add((d, guard.InCallback)) });
        Assert.Equal(SendResult.Queued, channel.ToPeer(2, new byte[] { 7 }));
        transport.Fail.Add(2);
        transport.QueueBytes = 0;
        protocol.Update();
        protocol.Update();
        var (drop, guarded) = Assert.Single(drops);
        Assert.True(guarded);
        Assert.Equal(KeptDropReason.Disconnected, drop.Reason);
        Assert.Equal(new byte[] { 7 }, drop.Payload);
        Assert.Equal(1, protocol.KeptDrops);
        Assert.Equal(0, protocol.KeptCount);
    }

    [Fact]
    public void TransportLossDropsKeptFramesAsUnavailable()
    {
        var transport = new FakeTransport { QueueBytes = 10240 };
        var protocol = ConnectedServer(transport, new CallbackGuard(_ => { }));
        var drops = new List<KeptSendDrop>();
        using var channel = protocol.Open(Source, 64, _ => { },
            new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        Assert.Equal(SendResult.Queued, channel.ToPeer(2, new byte[] { 7 }));
        transport.Available = false;
        protocol.Update();
        transport.Available = true;
        transport.QueueBytes = 0;
        int sent = transport.Sent.Count;
        protocol.Update();
        protocol.Update();
        Assert.Equal(sent, transport.Sent.Count);
        Assert.Equal(KeptDropReason.Unavailable, Assert.Single(drops).Reason);
        Assert.Equal(1, protocol.KeptDrops);
    }

    [Fact]
    public void LibraryRepliesHaveASeparateFrameLimit()
    {
        var transport = new FakeTransport { QueueBytes = 10240 };
        var protocol = ConnectedServer(transport, new CallbackGuard(_ => { }));
        using var channel = protocol.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        var connection = protocol.Connection(2);

        for (int i = 0; i < 16; i++)
            Assert.Equal(SendResult.Queued, channel.ToPeerKept(connection, One, 5));
        Assert.Equal(SendResult.RateLimited, channel.ToPeerKept(connection, One, 5));

        // The connection's 64 frames, across two channels: one channel may hold half.
        using var second = protocol.Open(new Source("mod.example", "second"), 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        for (int i = 0; i < 64; i++)
            Assert.Equal(SendResult.Queued, (i % 2 == 0 ? channel : second).ToPeer(connection, One));
        Assert.Equal(SendResult.RateLimited, channel.ToPeer(connection, One));
        Assert.Equal(80, protocol.KeptCount);
        Assert.Equal(2, protocol.QueueRefusals);
    }

    [Fact]
    public void LibraryReplyByteLimitIsReleasedAfterFlush()
    {
        var transport = new FakeTransport { QueueBytes = 10240 };
        var protocol = ConnectedServer(transport, new CallbackGuard(_ => { }));
        using var channel = protocol.Open(Source, 8192, _ => { });
        var connection = protocol.Connection(2);
        int overhead = protocol.FrameSize(channel, 0);
        var first = new byte[4000 - overhead];
        var second = new byte[4192 - overhead];

        Assert.Equal(SendResult.Queued, channel.ToPeerKept(connection, first, 5));
        Assert.Equal(SendResult.Queued, channel.ToPeerKept(connection, second, 5));
        Assert.Equal(SendResult.RateLimited, channel.ToPeerKept(connection, One, 5));

        transport.QueueBytes = 0;
        transport.Sent.Clear();
        protocol.Update();
        Assert.Equal(4000, Assert.Single(transport.Sent).Frame.Length);
        transport.QueueBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeerKept(connection, first, 5));
        Assert.Equal(SendResult.RateLimited, channel.ToPeerKept(connection, One, 5));
    }

    [Fact]
    public void ShutdownCompletesGuardedDropNotificationsBeforeReturning()
    {
        var transport = new FakeTransport { QueueBytes = 10240 };
        var guard = new CallbackGuard(_ => { });
        var protocol = ConnectedServer(transport, guard);
        var drops = new List<(KeptSendDrop Drop, bool Guarded)>();
        var reported = (Count: 0L, Notifications: 0);
        using var channel = protocol.Open(Source, 64, _ =>
        {
            guard.RequestShutdown(() =>
            {
                protocol.Shutdown(notifyDrops: true);
                reported = (protocol.KeptDrops, drops.Count);
            });
        }, new ChannelOptions { KeepSeconds = 5, OnDropped = drop => drops.Add((drop, guard.InCallback)) });

        Assert.Equal(SendResult.Queued, channel.ToPeer(2, new byte[] { 1 }));
        Assert.Equal(SendResult.Queued, channel.ToPeer(2, new byte[] { 2 }));
        Assert.Equal(SendResult.Queued, channel.ToServer(One));
        protocol.Update();
        protocol.Update();

        Assert.True(guard.ShutdownPending);
        Assert.Equal((2L, 2), reported);
        Assert.Equal(0, protocol.KeptCount);
        Assert.Equal(new byte[] { 1, 2 }, drops.Select(item => Assert.Single(item.Drop.Payload)));
        Assert.All(drops, item =>
        {
            Assert.True(item.Guarded);
            Assert.Equal(KeptDropReason.SessionEnded, item.Drop.Reason);
        });
    }
}

// The library decides "this machine" by its own handles: a remote connection's ask is answered for that connection.
public class PeerIdClaimTests
{
    private sealed class Transport : IPeerTransport
    {
        public readonly List<string> Warnings = new(), AdminChecks = new();
        public readonly List<(long Peer, byte[] Frame)> Sent = new();
        public double Now => 0;
        public bool Available { get; set; } = true;
        public int QueueBytes { get; set; }
        public bool Transmit(long peer, byte[] frame) { Sent.Add((peer, frame)); return true; }
        public bool Admin(long peer) { AdminChecks.Add("remote " + peer); return false; }
        public bool HostAdmin() { AdminChecks.Add("host"); return true; }
        public int QueuedBytes(long peer) => QueueBytes;
        public void Warn(string error) => Warnings.Add(error);
    }

    // The reply to a remote AskAdmin is that remote connection's answer; only the server's own ask is the host's.
    [Fact]
    public void ARemoteAskIsAnsweredForThatConnectionAndOnlyTheHostsOwnAskForTheHost()
    {
        var t = new Transport();
        var server = new PeerProtocol(t, new CallbackGuard(_ => { })) { Local = 1, Server = 1 };
        server.Connect(5);
        var ask = new byte[9]; ask[0] = 5; // Kind.Ask
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(ask.AsSpan(1), 3);
        var hello = new byte[9];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(1), PeerProtocol.Version);
        server.Receive(5, hello);
        server.Receive(5, ask);
        Assert.Equal(new[] { "remote 5" }, t.AdminChecks);
        var answers = new List<bool?>();
        server.AskAdmin(answers.Add);
        server.ExpireQueries();
        Assert.Equal(new[] { "remote 5", "host" }, t.AdminChecks);
        Assert.Equal(new bool?[] { true }, answers);
    }

    // An admin answer by handle is that connection's, and the server's own handle is the host's.
    [Fact]
    public void AnAdminAnswerByHandleIsForThatConnectionOnly()
    {
        var kit = new NetKit(2);
        for (int i = 0; i < 6; i++) kit.Step();
        var c = kit.Clients[1];
        kit.Server.AdminList.Add(c.ReportedPlatformUser);
        var handle = kit.Server.Protocol.Connection(c.Peer);
        Assert.True(kit.Server.IsAdmin(handle));
        Assert.True(kit.Server.IsAdmin(kit.Server.Protocol.Connection(kit.Server.Peer)));
        Assert.False(kit.Server.IsAdmin(kit.Server.Protocol.Connection(kit.Clients[0].Peer)));
        kit.Relog(c);
        Assert.False(kit.Server.IsAdmin(handle));
    }
}
