using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class KeptSendTests
{
    private static readonly Source Source = new("mod.example", "kept");
    private static readonly Source Other = new("mod.example", "other");
    private static readonly Source Third = new("mod.example", "third");
    private static readonly byte[] One = { 1 };
    private const int SourceFrameOverhead = 11 + 18;

    private static NetKit Ready(int clients = 1, int seed = 1, NetKitOptions options = null, int? expectedReady = null)
    {
        var kit = new NetKit(clients, seed, options);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        Assert.Equal(expectedReady ?? clients, kit.Server.Ready.Count);
        return kit;
    }

    [Fact]
    public void KeepSecondsValidationRejectsInvalidValues()
    {
        var kit = Ready();
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = -0.1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = double.PositiveInfinity }));
        Assert.Throws<ArgumentOutOfRangeException>(() => kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = ChannelOptions.MaxKeepSeconds + 0.01 }));
        using var zero = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 0 });
        using var max = kit.Server.Open(Other, 64, _ => { }, new ChannelOptions { KeepSeconds = ChannelOptions.MaxKeepSeconds });
    }

    [Fact]
    public void UnkeptChannelRefusesAndCountsWithoutKeeping()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var seen = new List<ChannelMessage>();
        using var server = kit.Server.Open(Source, 64, _ => { });
        using var recv = client.Open(Source, 64, seen.Add);
        var link = kit.Link(kit.Server, client);
        link.QueuedBytes = 10240;

        Assert.Equal(SendResult.RateLimited, server.ToPeer(client.Peer, One));
        Assert.Equal(1, kit.Server.QueueRefusals);
        Assert.Equal(0, kit.Server.KeptDrops);

        link.QueuedBytes = 0;
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Empty(seen);
    }

    [Fact]
    public void KeptChannelHoldsQueueRefusedFramesCopiesPayloadAndDeliversWhenRoomReturns()
    {
        var kit = Ready(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        var seenA = new List<byte[]>();
        var seenB = new List<byte[]>();
        using var server = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var recvA = a.Open(Source, 64, m => seenA.Add(m.Payload));
        using var recvB = b.Open(Source, 64, m => seenB.Add(m.Payload));

        var linkA = kit.Link(kit.Server, a);
        linkA.QueuedBytes = 10240;

        var payload = new byte[] { 42, 7 };
        Assert.Equal(SendResult.Queued, server.ToPeer(a.Peer, payload));
        payload[0] = 99;
        Assert.Equal(0, kit.Server.QueueRefusals);

        Assert.Equal(SendResult.Queued, server.ToAll(new byte[] { 5 }, out var each));
        Assert.Equal(SendResult.Queued, each[a.Peer]);
        Assert.Equal(SendResult.Sent, each[b.Peer]);

        kit.Step();
        Assert.Empty(seenA);
        Assert.Equal(new byte[] { 5 }, Assert.Single(seenB));

        linkA.QueuedBytes = 0;
        kit.Step();
        kit.Step();
        Assert.Equal(2, seenA.Count);
        Assert.Equal(new byte[] { 42, 7 }, seenA[0]);
        Assert.Equal(new byte[] { 5 }, seenA[1]);
        Assert.Equal(0, kit.Server.QueueRefusals);
        Assert.Equal(0, kit.Server.KeptDrops);
    }

    [Fact]
    public void NonQueueRefusalsAndRelayBudgetsAreUnchangedOnAKeptChannel()
    {
        var kit = Ready(2, options: new NetKitOptions { ClientVersions = new[] { Volund.Net.PeerProtocol.Version, 99 } }, expectedReady: 1);
        var good = kit.Clients[0];
        var mismatch = kit.Clients[1];
        var seen = new List<ChannelMessage>();
        var opts = new ChannelOptions { KeepSeconds = 5 };
        using var server = kit.Server.Open(Source, 8192, _ => { }, opts);
        using var client = good.Open(Source, 8192, seen.Add, opts);

        Assert.Equal(SendResult.TooLarge, server.ToPeer(good.Peer, null));
        Assert.Equal(SendResult.NotConnected, server.ToPeer(99999, One));
        Assert.Equal(SendResult.NoPeerSupport, server.ToPeer(mismatch.Peer, One));

        Assert.Equal(SendResult.TooLarge, server.ToPeer(good.Peer, new byte[8192]));
        Assert.Equal(0, kit.Server.QueueRefusals);

        for (int i = 0; i < 200; i++) Assert.Equal(SendResult.Queued, server.ToServer(One));
        Assert.Equal(SendResult.RateLimited, server.ToServer(One));
        Assert.Equal(1, kit.Server.RateDrops);
        Assert.Equal(0, kit.Server.QueueRefusals);

        kit.Link(kit.Server, good).QueuedBytes = 10240;
        Assert.Equal(SendResult.Sent, client.ToPeer(good.Peer, One));
        kit.Step();
        kit.Step();
        Assert.Equal(1, kit.Server.RelayDrops);
        Assert.Empty(seen);
        kit.Link(kit.Server, good).QueuedBytes = 0;
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Empty(seen);
        Assert.Equal(0, kit.Server.KeptDrops);
    }

    private const int LargestPayload = Volund.Net.PeerProtocol.QueueLimit - SourceFrameOverhead;

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void AServerFrameThatCanNeverPassIsTooLargeAndTheLargestOneThatCanPasses(double keepSeconds)
    {
        var kit = Ready(2, options: new NetKitOptions { ClientVersions = new[] { Volund.Net.PeerProtocol.Version, 99 } }, expectedReady: 1);
        var client = kit.Clients[0];
        var seen = new List<ChannelMessage>();
        var drops = new List<KeptSendDrop>();
        using var server = kit.Server.Open(Source, 8192, _ => { }, new ChannelOptions { KeepSeconds = keepSeconds, OnDropped = drops.Add });
        using var recv = client.Open(Source, 8192, seen.Add);
        Assert.Equal(8128, kit.Server.Protocol.FrameSize(server, LargestPayload));
        var link = kit.Link(kit.Server, client);

        foreach (int queued in new[] { 0, 10240 })
        {
            link.QueuedBytes = queued;
            Assert.Equal(SendResult.TooLarge, server.ToPeer(client.Peer, new byte[LargestPayload + 1]));
        }
        Assert.Equal(SendResult.NotConnected, server.ToPeer(99999, new byte[LargestPayload + 1]));
        Assert.Equal(SendResult.NoPeerSupport, server.ToPeer(kit.Clients[1].Peer, new byte[LargestPayload + 1]));
        Assert.Equal(0, server.Kept);
        Assert.Equal(0, kit.Server.QueueRefusals);

        link.QueuedBytes = 0;
        Assert.Equal(SendResult.Sent, server.ToPeer(client.Peer, new byte[LargestPayload]));
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Equal(LargestPayload, Assert.Single(seen).Payload.Length);
        Assert.Empty(drops);
        Assert.Equal(0, kit.Server.QueueRefusals);
    }

    [Fact]
    public void APerSendKeptFrameThatCanNeverPassIsTooLargeAndReplacesNothing()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var drops = new List<KeptSendDrop>();
        using var server = kit.Server.Open(Source, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        var connection = kit.Server.Protocol.Connection(client.Peer);
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, server.ToPeer(connection, One, 5, "state"));
        Assert.Equal(SendResult.TooLarge, server.ToPeer(connection, new byte[LargestPayload + 1], 2, "state"));
        Assert.Equal(1, server.Kept);
        Assert.Equal(SendResult.Queued, server.ToPeer(connection, new byte[LargestPayload], 2, "state"));
        Assert.Equal(1, server.Kept);
        Assert.Equal(SendResult.NotConnected, server.ToPeer(default(PeerConnection), new byte[LargestPayload + 1], 2));
        kit.Step();
        Assert.Equal(KeptDropReason.Replaced, Assert.Single(drops).Reason);
        Assert.Equal(0, kit.Server.QueueRefusals);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ABroadcastThatCanNeverPassIsTooLargeWithNoDestinations(int clients)
    {
        var kit = Ready(clients);
        using var server = kit.Server.Open(Source, 8192, _ => { });
        Assert.Equal(SendResult.TooLarge, server.ToAll(new byte[LargestPayload + 1], out var destinations));
        Assert.Empty(destinations);
        Assert.Equal(SendResult.TooLarge, server.ToAll(new byte[LargestPayload + 1]));
        Assert.Equal(0, kit.Server.QueueRefusals);
        Assert.Equal(SendResult.Sent, server.ToAll(new byte[LargestPayload], out destinations));
        Assert.Equal(clients, destinations.Count);
    }

    [Fact]
    public void TheServersOwnLoopbackAndAClientsSendToTheServerTakeAFullPayload()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var atServer = new List<ChannelMessage>();
        using var server = kit.Server.Open(Source, 8192, atServer.Add);
        using var sender = client.Open(Source, 8192, _ => { });
        Assert.Equal(SendResult.Queued, server.ToServer(new byte[8192]));
        Assert.Equal(SendResult.Queued, server.ToPeer(kit.Server.Peer, new byte[8192]));
        Assert.Equal(SendResult.Sent, sender.ToServer(new byte[8192]));
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Equal(new[] { 8192, 8192, 8192 }, atServer.Select(m => m.Payload.Length));
    }

    [Fact]
    public void KeptFramesPreservePerChannelOrderWithoutBlockingOtherChannels()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var orderA = new List<int>();
        var orderB = new List<int>();
        var opts = new ChannelOptions { KeepSeconds = 5 };
        using var serverA = kit.Server.Open(Source, 8192, _ => { }, opts);
        using var serverB = kit.Server.Open(Other, 8192, _ => { }, opts);
        using var clientA = client.Open(Source, 8192, m => orderA.Add(m.Payload[0]));
        using var clientB = client.Open(Other, 8192, m => orderB.Add(m.Payload[0]));

        var link = kit.Link(kit.Server, client);
        link.QueuedBytes = 7128;

        var big = new byte[2000]; big[0] = 1;
        var small = new byte[10]; small[0] = 2;
        var otherSmall = new byte[10]; otherSmall[0] = 9;

        Assert.Equal(SendResult.Queued, serverA.ToPeer(client.Peer, big));
        Assert.Equal(SendResult.Queued, serverA.ToPeer(client.Peer, small));
        Assert.Equal(SendResult.Sent, serverB.ToPeer(client.Peer, otherSmall));

        kit.Step();
        Assert.Empty(orderA);
        Assert.Equal(new[] { 9 }, orderB);

        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, serverB.ToPeer(client.Peer, new byte[] { 10 }));
        link.QueuedBytes = 7128;
        kit.Step();
        kit.Step();
        Assert.Empty(orderA);
        Assert.Equal(new[] { 9, 10 }, orderB);

        link.QueuedBytes = 0;
        kit.Step();
        kit.Step();
        Assert.Equal(new[] { 1, 2 }, orderA);
    }

    [Fact]
    public void FlushingMultipleKeptFramesRespectsTheQueueCapPerUpdate()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var received = new List<byte>();
        using var server = kit.Server.Open(Source, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var recv = client.Open(Source, 8192, m => received.Add(m.Payload[0]));

        var link = kit.Link(kit.Server, client);
        link.QueuedBytes = 10240;
        for (byte i = 0; i < 6; i++)
        {
            var data = new byte[3000];
            data[0] = i;
            Assert.Equal(SendResult.Queued, server.ToPeer(client.Peer, data));
        }

        link.QueuedBytes = 0;
        int sendsBefore = kit.Trace.Count(e => e.Kind == "send" && e.From == kit.Server.Peer && e.To == client.Peer);
        kit.Step();
        int sendsAfterOne = kit.Trace.Count(e => e.Kind == "send" && e.From == kit.Server.Peer && e.To == client.Peer);
        Assert.Equal(2, sendsAfterOne - sendsBefore);

        Assert.True(kit.RunUntil(() => received.Count == 6, 1));
        Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5 }, received);
    }

    [Fact]
    public void PerConnectionBoundsEnforceFramesAndBytesIndependentlyPerClient()
    {
        var kit = Ready(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        var opts = new ChannelOptions { KeepSeconds = 5 };
        using var serverA = kit.Server.Open(Source, 8192, _ => { }, opts);
        using var serverB = kit.Server.Open(Other, 8192, _ => { }, opts);
        var seenA = new List<byte>();
        var seenB = new List<byte>();
        using var recvA1 = a.Open(Source, 8192, m => seenA.Add(m.Payload[0]));
        using var recvA2 = a.Open(Other, 8192, m => seenA.Add(m.Payload[0]));
        using var recvB = b.Open(Source, 8192, m => seenB.Add(m.Payload[0]));
        using var serverC = kit.Server.Open(Third, 8192, _ => { }, opts);
        using var recvB2 = b.Open(Other, 8192, m => seenB.Add(m.Payload[0]));
        using var recvB3 = b.Open(Third, 8192, m => seenB.Add(m.Payload[0]));

        kit.Link(kit.Server, a).QueuedBytes = 10240;
        kit.Link(kit.Server, b).QueuedBytes = 10240;

        for (int i = 0; i < ChannelOptions.MaxKeptFramesPerConnection; i++)
            Assert.Equal(SendResult.Queued, (i % 2 == 0 ? serverA : serverB).ToPeer(a.Peer, new[] { (byte)i }));
        Assert.Equal(SendResult.RateLimited, serverA.ToPeer(a.Peer, One));
        Assert.Equal(1, kit.Server.QueueRefusals);

        Assert.Equal(SendResult.Partial, serverA.ToAll(new byte[] { 77 }, out var results));
        Assert.Equal(SendResult.RateLimited, results[a.Peer]);
        Assert.Equal(SendResult.Queued, results[b.Peer]);
        Assert.Equal(2, kit.Server.QueueRefusals);

        var rotation = new[] { serverA, serverB, serverC };
        int queuedBig = 0;
        while (rotation[queuedBig % 3].ToPeer(b.Peer, new byte[7000]) == SendResult.Queued) queuedBig++;
        Assert.Equal(9, queuedBig);
        Assert.Equal(3, kit.Server.QueueRefusals);

        kit.Link(kit.Server, a).QueuedBytes = 0;
        kit.Link(kit.Server, b).QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => seenA.Count == ChannelOptions.MaxKeptFramesPerConnection && seenB.Count == 1 + queuedBig, 2));
        Assert.Equal(0, kit.Server.KeptDrops);
    }

    [Fact]
    public void KeptFramesDropAtDeadlineAndNotifyCallerInsideGuard()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var drops = new List<KeptSendDrop>();
        var seen = new List<ChannelMessage>();
        var handle = kit.Server.Protocol.Connection(client.Peer);
        using var server = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions
        {
            KeepSeconds = 1.5,
            OnDropped = d =>
            {
                drops.Add(d);
                if (drops.Count == 1) throw new InvalidOperationException("drop callback fault");
            }
        });
        using var recv = client.Open(Source, 64, seen.Add);

        var link = kit.Link(kit.Server, client);
        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, server.ToPeer(handle, new byte[] { 11 }));
        Assert.Equal(SendResult.Queued, server.ToPeer(handle, new byte[] { 22 }));

        kit.Step(1.4f);
        Assert.Empty(drops);
        Assert.Equal(0, kit.Server.KeptDrops);

        kit.Step(0.15f);
        Assert.Equal(2, kit.Server.KeptDrops);
        Assert.Equal(2, drops.Count);
        Assert.Equal((handle, KeptDropReason.Expired, (byte)11), (drops[0].Connection, drops[0].Reason, drops[0].Payload[0]));
        Assert.Equal((handle, KeptDropReason.Expired, (byte)22), (drops[1].Connection, drops[1].Reason, drops[1].Payload[0]));
        Assert.Contains(kit.Trace, t => t.Kind == "warning" && t.Data.Contains("drop callback fault"));

        link.QueuedBytes = 0;
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Empty(seen);
    }

    [Fact]
    public void DisconnectReusedPeerIdChannelCloseAndServerRestartDropKeptFrames()
    {
        var kit = Ready(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        var drops = new List<KeptSendDrop>();
        var seenA = new List<ChannelMessage>();
        var seenB = new List<ChannelMessage>();
        var opts = new ChannelOptions { KeepSeconds = 10, OnDropped = drops.Add };

        var server = kit.Server.Open(Source, 64, _ => { }, opts);
        using var clientA = a.Open(Source, 64, seenA.Add);
        using var clientB = b.Open(Source, 64, seenB.Add);

        var handleA = kit.Server.Protocol.Connection(a.Peer);
        long oldPeerA = a.Peer;
        kit.Link(kit.Server, a).QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, server.ToPeer(handleA, new byte[] { 1 }));

        kit.Relog(a, oldPeerA);
        kit.Link(kit.Server, a).QueuedBytes = 0;
        for (int i = 0; i < 6; i++) kit.Step();
        Assert.Empty(seenA);
        var drop1 = Assert.Single(drops);
        Assert.Equal(handleA, drop1.Connection);
        Assert.Equal(KeptDropReason.Disconnected, drop1.Reason);
        Assert.Equal(new byte[] { 1 }, drop1.Payload);
        Assert.Equal(1, kit.Server.KeptDrops);

        kit.Link(kit.Server, a).QueuedBytes = 10240;
        Assert.Equal(SendResult.NotConnected, server.ToPeer(handleA, new byte[] { 2 }));
        Assert.Equal(0, kit.Server.QueueRefusals);

        var handleB = kit.Server.Protocol.Connection(b.Peer);
        kit.Link(kit.Server, b).QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, server.ToPeer(handleB, new byte[] { 3 }));
        server.Dispose();
        kit.Link(kit.Server, b).QueuedBytes = 0;
        kit.Step();
        kit.Step();
        Assert.Empty(seenB);
        Assert.Equal(2, drops.Count);
        Assert.Equal(KeptDropReason.ChannelClosed, drops[1].Reason);
        Assert.Equal(2, kit.Server.KeptDrops);

        var restartDrops = new List<KeptSendDrop>();
        using var server2 = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 10, OnDropped = restartDrops.Add });
        kit.Link(kit.Server, b).QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, server2.ToPeer(b.Peer, new byte[] { 4 }));
        var oldProtocol = kit.Server.Protocol;
        kit.RestartServer();
        kit.Link(kit.Server, b).QueuedBytes = 0;
        for (int i = 0; i < 6; i++) kit.Step();
        Assert.Empty(seenB);
        Assert.Equal(3, oldProtocol.KeptDrops);
        var restartDrop = Assert.Single(restartDrops);
        Assert.Equal(KeptDropReason.SessionEnded, restartDrop.Reason);
        Assert.Equal(new byte[] { 4 }, restartDrop.Payload);

        var sessionDrops = new List<KeptSendDrop>();
        using var server3 = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 10, OnDropped = sessionDrops.Add });
        kit.Link(kit.Server, b).QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, server3.ToPeer(b.Peer, new byte[] { 5 }));
        kit.Server.Protocol.Reset();
        kit.Server.Protocol.Update();
        var sessionDrop = Assert.Single(sessionDrops);
        Assert.Equal(KeptDropReason.SessionEnded, sessionDrop.Reason);
        Assert.Equal(new byte[] { 5 }, sessionDrop.Payload);
        Assert.Equal(1, kit.Server.KeptDrops);
    }

    [Fact]
    public void InstantRefillsTo10240AtOrBelow8192AndDrainsAtStatedRate()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetKit(1, options: new NetKitOptions { JoinSyncBytes = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 10240, QueueDrainBytesPerSecond = 0 }));

        var kit = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 30720, QueueDrainBytesPerSecond = 20480,
            SyncRefill = SyncRefillMode.Instant });
        var client = kit.Clients[0];
        var link = kit.Link(kit.Server, client);
        Assert.Equal(10240 + 9 + Volund.Net.PeerProtocol.SocketOverhead, link.QueuedBytes);
        Assert.Equal(20480, link.SyncBacklogBytes);

        for (int i = 0; i < 40; i++)
        {
            kit.Step(0.02f);
            Assert.InRange(link.QueuedBytes, 8192 + 1, 10240 + 256);
        }

        Assert.True(kit.RunUntil(() => link.SyncBacklogBytes == 0 && link.QueuedBytes == 0, 3));
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void RefillModeRefusesUnkeptSendsAndDeliversKeptSendsAfterSyncDrains(SyncRefillMode mode)
    {
        var kit = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 30720, QueueDrainBytesPerSecond = 20480, SyncRefill = mode });
        var client = kit.Clients[0];
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Single(kit.Server.Ready);
        Busy(kit, kit.Link(kit.Server, client));

        var unkeptSeen = new List<ChannelMessage>();
        var keptSeen = new List<ChannelMessage>();
        SendResult unkeptReply = default, keptReply = default;
        Channel serverUnkept = null, serverKept = null;
        serverUnkept = kit.Server.Open(Other, 64, m => unkeptReply = serverUnkept.ToPeer(m.Connection, new byte[] { 1 }));
        serverKept = kit.Server.Open(Source, 64, m => keptReply = serverKept.ToPeer(m.Connection, new byte[] { 2 }),
            new ChannelOptions { KeepSeconds = 5 });
        using var clientUnkept = client.Open(Other, 64, unkeptSeen.Add);
        using var clientKept = client.Open(Source, 64, keptSeen.Add);

        long refusalsBefore = kit.Server.QueueRefusals;
        Assert.Equal(SendResult.Sent, clientUnkept.ToServer(One));
        Assert.Equal(SendResult.Sent, clientKept.ToServer(One));
        kit.Step();

        Assert.Equal(SendResult.RateLimited, unkeptReply);
        Assert.Equal(SendResult.Queued, keptReply);
        Assert.Equal(1, kit.Server.QueueRefusals - refusalsBefore);
        Assert.Empty(unkeptSeen);
        Assert.Empty(keptSeen);

        Assert.True(kit.RunUntil(() => keptSeen.Count == 1, 3));
        Assert.Equal(new byte[] { 2 }, Assert.Single(keptSeen).Payload);
        Assert.Empty(unkeptSeen);
        Assert.Equal(0, kit.Server.KeptDrops);

        serverUnkept.Dispose();
        serverKept.Dispose();
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void RefillModeEnforcesOrderBoundsDeadlineLeaveAndRestart(SyncRefillMode mode)
    {
        var kit = new NetKit(2, options: new NetKitOptions { JoinSyncBytes = 200000, QueueDrainBytesPerSecond = 20000, SyncRefill = mode });
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Equal(2, kit.Server.Ready.Count);

        var dropsA = new List<KeptSendDrop>();
        var dropsShort = new List<KeptSendDrop>();
        var seenA = new List<byte>();
        var seenB = new List<byte>();
        using var chLong = kit.Server.Open(Source, 4096, _ => { }, new ChannelOptions { KeepSeconds = 20, OnDropped = dropsA.Add });
        using var chShort = kit.Server.Open(Other, 4096, _ => { }, new ChannelOptions { KeepSeconds = 0.5, OnDropped = dropsShort.Add });
        using var chLong2 = kit.Server.Open(Third, 4096, _ => { }, new ChannelOptions { KeepSeconds = 20, OnDropped = dropsA.Add });
        using var cA1 = a.Open(Source, 4096, m => seenA.Add(m.Payload[0]));
        using var cA2 = a.Open(Other, 4096, m => seenA.Add(m.Payload[0]));
        using var cB = b.Open(Source, 4096, m => seenB.Add(m.Payload[0]));

        Assert.Equal(SendResult.Queued, chShort.ToPeer(a.Peer, new byte[] { 99 }));
        kit.Step(0.6f);
        Assert.Single(dropsShort);
        Assert.Equal(KeptDropReason.Expired, dropsShort[0].Reason);
        Assert.Equal(1, kit.Server.KeptDrops);

        var big = new byte[3000]; big[0] = 10;
        Assert.Equal(SendResult.Queued, chLong.ToPeer(a.Peer, big));
        Assert.Equal(SendResult.Queued, chLong.ToPeer(a.Peer, new byte[] { 11 }));
        Assert.Equal(SendResult.Queued, chLong.ToPeer(a.Peer, new byte[] { 12 }));
        kit.Link(kit.Server, a).SyncBacklogBytes = 0;
        Assert.True(kit.RunUntil(() => seenA.Count == 3, 2));
        Assert.Equal(new byte[] { 10, 11, 12 }, seenA);

        long refusalsBefore = kit.Server.QueueRefusals;
        for (int i = 0; i < ChannelOptions.MaxKeptFramesPerConnection; i++)
            Assert.Equal(SendResult.Queued, (i % 2 == 0 ? chLong : chLong2).ToPeer(b.Peer, new[] { (byte)i }));
        Assert.Equal(SendResult.RateLimited, chLong.ToPeer(b.Peer, One));
        Assert.Equal(1, kit.Server.QueueRefusals - refusalsBefore);

        long peerB = b.Peer;
        kit.Relog(b, peerB);
        kit.Link(kit.Server, b).SyncBacklogBytes = 0;
        Assert.True(kit.RunUntil(() => kit.Link(kit.Server, b).QueuedBytes == 0 && kit.Server.Ready.Contains(peerB), 2));
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Empty(seenB);
        Assert.Equal(ChannelOptions.MaxKeptFramesPerConnection, dropsA.Count);
        Assert.All(dropsA, d => Assert.Equal(KeptDropReason.Disconnected, d.Reason));
        Assert.Equal(1 + ChannelOptions.MaxKeptFramesPerConnection, kit.Server.KeptDrops);

        var restartDrops = new List<KeptSendDrop>();
        using var chRestart = kit.Server.Open(new Source("mod.example", "restart"), 64, _ => { },
            new ChannelOptions { KeepSeconds = 20, OnDropped = restartDrops.Add });
        kit.Link(kit.Server, a).StartSyncRefill(100000, 20000);
        Busy(kit, kit.Link(kit.Server, a));
        Assert.Equal(SendResult.Queued, chRestart.ToPeer(a.Peer, new byte[] { 55 }));
        kit.RestartServer();
        if (mode == SyncRefillMode.Game) Assert.True(kit.RunUntil(() => kit.Link(kit.Server, a).SyncPackages > 0, 1));
        else Assert.True(kit.Link(kit.Server, a).QueuedBytes >= KitLink.SyncRefillTarget);
        kit.Link(kit.Server, a).SyncBacklogBytes = 0;
        Assert.True(kit.RunUntil(() => kit.Link(kit.Server, a).QueuedBytes == 0, 2));
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Single(restartDrops);
        Assert.Equal(new byte[] { 55 }, restartDrops[0].Payload);
        Assert.Equal(3, seenA.Count);
    }

    internal static void Busy(NetKit kit, KitLink link) =>
        Assert.True(kit.RunUntil(() => link.QueuedBytes > KitLink.SyncRefillThreshold, 1));

    private static int ServerSends(NetKit kit, KitMachine client) =>
        kit.Trace.Count(e => e.Kind == "send" && e.From == kit.Server.Peer && e.To == client.Peer);

    private static int FillBytes(Channel[] channels, long peer)
    {
        int count = 0;
        while (channels[count % channels.Length].ToPeer(peer, new byte[7000]) == SendResult.Queued) count++;
        return count;
    }

    private static Channel[] OpenThree(KitMachine machine, string name, double keepSeconds, Action<ChannelMessage> received = null) =>
        Enumerable.Range(0, 3).Select(i => machine.Open(new Source("mod.example", name + i), 8192, received ?? (_ => { }),
            new ChannelOptions { KeepSeconds = keepSeconds })).ToArray();

    [Fact]
    public void ByteBoundKeepsExactly65536FrameBytes()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        using var channel = kit.Server.Open(Source, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var other = kit.Server.Open(Other, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var third = kit.Server.Open(Third, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(SendResult.Queued, channel.ToPeer(client.Peer, new byte[8000 - SourceFrameOverhead]));
            Assert.Equal(SendResult.Queued, other.ToPeer(client.Peer, new byte[8000 - SourceFrameOverhead - 1]));
        }
        Assert.Equal(SendResult.Queued, channel.ToPeer(client.Peer, new byte[768 - SourceFrameOverhead]));
        Assert.Equal(SendResult.Queued, other.ToPeer(client.Peer, new byte[768 - SourceFrameOverhead - 1]));
        Assert.Equal(0, kit.Server.QueueRefusals);
        Assert.Equal(SendResult.RateLimited, third.ToPeer(client.Peer, One));
        Assert.Equal(1, kit.Server.QueueRefusals);
    }

    [Fact]
    public void FlushChargesTheEnvelopeOfEachFrame()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var got = new List<byte>();
        using var channel = kit.Server.Open(Source, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var rx = client.Open(Source, 8192, m => got.Add(m.Payload[0]));
        var link = kit.Link(kit.Server, client);
        link.QueuedBytes = 10240;
        var first = new byte[4050 - SourceFrameOverhead];
        var second = new byte[4050 - SourceFrameOverhead];
        first[0] = 1;
        second[0] = 2;
        Assert.Equal(SendResult.Queued, channel.ToPeer(client.Peer, first));
        Assert.Equal(SendResult.Queued, channel.ToPeer(client.Peer, second));
        link.QueuedBytes = 0;
        int before = ServerSends(kit, client);
        kit.Step();
        Assert.Equal(1, ServerSends(kit, client) - before);
        Assert.True(kit.RunUntil(() => got.Count == 2, 1));
        Assert.Equal(new byte[] { 1, 2 }, got);
    }

    [Fact]
    public void ByteBoundIsReleasedAfterFlush()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        int got = 0;
        var channels = OpenThree(kit.Server, "bytes", 5);
        var receivers = OpenThree(client, "bytes", 0, _ => got++);
        var link = kit.Link(kit.Server, client);
        link.QueuedBytes = 10240;
        Assert.Equal(9, FillBytes(channels, client.Peer));
        link.QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => got == 9, 2));
        link.QueuedBytes = 10240;
        Assert.Equal(9, FillBytes(channels, client.Peer));
    }

    [Fact]
    public void ByteBoundIsReleasedAfterExpiry()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var channels = OpenThree(kit.Server, "bytes", 1);
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        Assert.Equal(9, FillBytes(channels, client.Peer));
        kit.Step(1.1f);
        kit.Step();
        Assert.Equal(9, kit.Server.KeptDrops);
        Assert.Equal(9, FillBytes(channels, client.Peer));
    }

    [Fact]
    public void ByteBoundIsReleasedAfterChannelClose()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var first = OpenThree(kit.Server, "first", 5);
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        Assert.Equal(9, FillBytes(first, client.Peer));
        foreach (var channel in first) channel.Dispose();
        kit.Step();
        Assert.Equal(9, kit.Server.KeptDrops);
        var second = OpenThree(kit.Server, "second", 5);
        Assert.Equal(9, FillBytes(second, client.Peer));
    }

    [Fact]
    public void ClosingOneChannelLeavesOtherChannelsKeptFrames()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        var drops = new List<KeptSendDrop>();
        var got = new List<byte>();
        var a = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        using var b = kit.Server.Open(Other, 64, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        using var rxB = client.Open(Other, 64, m => got.Add(m.Payload[0]));
        var link = kit.Link(kit.Server, client);
        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, a.ToPeer(client.Peer, new byte[] { 1 }));
        Assert.Equal(SendResult.Queued, b.ToPeer(client.Peer, new byte[] { 2 }));
        a.Dispose();
        link.QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => got.Count == 1, 1));
        Assert.Equal(new byte[] { 2 }, got);
        Assert.Equal(KeptDropReason.ChannelClosed, Assert.Single(drops).Reason);
        Assert.Equal(1, kit.Server.KeptDrops);
    }

    [Fact]
    public void InstantRefillsAtExactly8192To10240()
    {
        var kit = Ready(options: new NetKitOptions { SyncRefill = SyncRefillMode.Instant });
        var link = kit.Link(kit.Server, kit.Clients[0]);
        link.QueuedBytes = 8192;
        link.StartSyncRefill(5000, 1000);
        Assert.Equal(10240, link.QueuedBytes);
        Assert.Equal(5000 - 2048, link.SyncBacklogBytes);
        link.QueuedBytes = 8193;
        link.StartSyncRefill(5000, 1000);
        Assert.Equal(8193, link.QueuedBytes);
        Assert.Equal(5000, link.SyncBacklogBytes);
    }

    [Fact]
    public void OneUpdateFlushesEveryConnection()
    {
        var kit = Ready(2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        using var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        kit.Link(kit.Server, a).QueuedBytes = 10240;
        kit.Link(kit.Server, b).QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(a.Peer, One));
        Assert.Equal(SendResult.Queued, channel.ToPeer(b.Peer, One));
        kit.Link(kit.Server, a).QueuedBytes = 0;
        kit.Link(kit.Server, b).QueuedBytes = 0;
        int beforeA = ServerSends(kit, a);
        int beforeB = ServerSends(kit, b);
        kit.Step();
        Assert.Equal((1, 1), (ServerSends(kit, a) - beforeA, ServerSends(kit, b) - beforeB));
    }

    [Fact]
    public void DropCallbackIsCapturedWhenTheChannelOpens()
    {
        var kit = Ready();
        var client = kit.Clients[0];
        int original = 0;
        int replacement = 0;
        var options = new ChannelOptions { KeepSeconds = 1, OnDropped = _ => original++ };
        using var channel = kit.Server.Open(Source, 64, _ => { }, options);
        options.OnDropped = _ => replacement++;
        kit.Link(kit.Server, client).QueuedBytes = 10240;

        Assert.Equal(SendResult.Queued, channel.ToPeer(client.Peer, One));
        kit.Step(1.1f);
        kit.Step();
        Assert.Equal((1, 0), (original, replacement));
    }
}
