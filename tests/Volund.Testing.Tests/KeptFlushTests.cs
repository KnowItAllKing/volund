using System.Buffers.Binary;
using Volund.Control;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class KeptFlushTests
{
    private static readonly Source Source = new("test.kept", "main");
    private static readonly Source Other = new("test.kept", "other");
    private static readonly Source Lib = new("test.kept", "lib");
    private static readonly byte[] One = { 1 };

    private sealed class ScriptedTransport : IPeerTransport
    {
        public double Now { get; set; }
        public bool Available { get; set; } = true;
        public int Queue { get; set; }
        public Func<long, byte[], bool> OnTransmit;
        public int QueueReads;
        public readonly List<(long Peer, byte[] Frame)> Sent = new();
        public bool Transmit(long peer, byte[] frame)
        {
            if (OnTransmit != null) return OnTransmit(peer, frame);
            Sent.Add((peer, frame));
            Queue += frame.Length + PeerProtocol.SocketOverhead;
            return Available;
        }
        public bool Admin(long peer) => false;
        public bool HostAdmin() => true;
        public int QueuedBytes(long peer) { QueueReads++; return Available ? Queue : int.MaxValue; }
        public void Warn(string error) { }
    }

    private static PeerProtocol ServerWithPeers(ScriptedTransport t, CallbackGuard guard, params long[] peers)
    {
        var p = new PeerProtocol(t, guard) { Local = 1, Server = 1 };
        foreach (long peer in peers)
        {
            p.Connect(peer);
            var hello = new byte[9];
            BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(1), PeerProtocol.Version);
            p.Receive(peer, hello);
        }
        t.Sent.Clear();
        return p;
    }

    [Fact]
    public void TransmitFaultDuringFlushDropsKeptFramesWithUnavailableNotSessionEnded()
    {
        var t = new ScriptedTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = ServerWithPeers(t, guard, 2, 3);
        var drops = new List<KeptSendDrop>();
        using var ch = p.Open(Source, 128, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        var c2 = p.Connection(2);
        var c3 = p.Connection(3);
        Assert.Equal(SendResult.Queued, ch.ToPeer(c2, new byte[] { 1 }, 5, tag: "p2-a"));
        Assert.Equal(SendResult.Queued, ch.ToPeer(c2, new byte[] { 2 }, 5, tag: "p2-b"));
        Assert.Equal(SendResult.Queued, ch.ToPeer(c3, new byte[] { 3 }, 5, tag: "p3-a"));

        t.Queue = 0;
        t.OnTransmit = (_, _) => { t.Available = false; return false; };
        p.Update();
        p.DropKeptWhileUnavailable();

        Assert.Equal(3, drops.Count);
        Assert.All(drops, d => Assert.Equal(KeptDropReason.Unavailable, d.Reason));
        Assert.Equal(0, p.KeptCount);
        Assert.Equal(0, ch.Kept);
    }

    [Fact]
    public void FlushKeptWhileUnavailableDropsWithUnavailableNotSessionEnded()
    {
        var t = new ScriptedTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = ServerWithPeers(t, guard, 2);
        var drops = new List<KeptSendDrop>();
        using var ch = p.Open(Source, 128, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        Assert.Equal(SendResult.Queued, ch.ToPeer(p.Connection(2), new byte[] { 1 }, 5, tag: "a"));

        t.Available = false;
        p.Update();

        var drop = Assert.Single(drops);
        Assert.Equal(KeptDropReason.Unavailable, drop.Reason);
    }

    [Fact]
    public void FlushBeforeSyncDoesNothingWhenUnavailable()
    {
        var t = new ScriptedTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = ServerWithPeers(t, guard, 2);
        using var ch = p.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        Assert.Equal(SendResult.Queued, ch.ToPeer(p.Connection(2), One, 5));

        int calls = 0;
        t.Queue = 0;
        t.QueueReads = 0;
        t.Available = false;
        t.OnTransmit = (_, _) => { calls++; return true; };
        p.FlushBeforeSync(2);

        Assert.Equal(0, t.QueueReads);
        Assert.Equal(0, calls);
        Assert.Equal(1, p.KeptCount);
    }

    [Fact]
    public void FlushBeforeSyncSkipsWhileInsideCallback()
    {
        var t = new ScriptedTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = ServerWithPeers(t, guard, 2);
        bool checkedInCallback = false;
        int sentInside = -1;
        using var ch = p.Open(Source, 64, _ => { }, new ChannelOptions
        {
            KeepSeconds = 5,
            OnDropped = _ =>
            {
                t.Queue = 0;
                int before = t.Sent.Count;
                p.FlushBeforeSync(2);
                sentInside = t.Sent.Count - before;
                checkedInCallback = true;
            }
        });
        var c = p.Connection(2);
        Assert.Equal(SendResult.Queued, ch.ToPeer(c, new byte[] { 1 }, 0.5));
        Assert.Equal(SendResult.Queued, ch.ToPeer(c, new byte[] { 2 }, 5));
        t.Now = 0.6;
        p.Update();
        Assert.True(checkedInCallback);
        Assert.Equal(0, sentInside);
        Assert.Equal(1, p.KeptCount);
    }

    [Fact]
    public void LibraryRepliesFlushBeforeSyncEvenWhenConsumerAllowanceExhausted()
    {
        var t = new ScriptedTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = ServerWithPeers(t, guard, 2);
        using var consumer = p.Open(Source, 1000, _ => { }, new ChannelOptions { KeepSeconds = 30 });
        using var lib = p.Open(Lib, 128, _ => { });
        var c = p.Connection(2);

        for (int i = 0; i < 10; i++)
            Assert.Equal(SendResult.Queued, consumer.ToPeer(c, new byte[600], 30));
        t.Queue = 0;
        p.FlushBeforeSync(2);
        t.Queue = 0;
        int before = t.Sent.Count;
        p.FlushBeforeSync(2);
        Assert.Equal(before, t.Sent.Count);

        t.Queue = 10240;
        Assert.Equal(SendResult.Queued, lib.ToPeerKept(c, new byte[] { 77 }, 5));
        t.Queue = 0;
        p.FlushBeforeSync(2);

        Assert.Equal(before + 1, t.Sent.Count);
        Assert.Equal(1, p.LibraryKeptSent);
    }

    [Fact]
    public void SyncAllowanceIsCappedAtBurstAfterLongIdle()
    {
        var t = new ScriptedTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = ServerWithPeers(t, guard, 2);
        using var consumer = p.Open(Source, 1000, _ => { }, new ChannelOptions { KeepSeconds = 30 });
        var c = p.Connection(2);

        Assert.Equal(SendResult.Queued, consumer.ToPeer(c, new byte[600], 30));
        t.Queue = 0;
        p.FlushBeforeSync(2);
        t.Now = 60.0;
        t.Queue = 10240;
        for (int i = 0; i < 12; i++)
            Assert.Equal(SendResult.Queued, consumer.ToPeer(c, new byte[600], 30));
        t.Queue = 0;
        int before = t.Sent.Count;
        p.FlushBeforeSync(2);
        Assert.Equal(6, t.Sent.Count - before);
    }

    [Fact]
    public void PerSendRejectsStaleConnectionHandleAfterPeerIdReuse()
    {
        var kit = new NetKit(1);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        var client = kit.Clients[0];
        var seen = new List<byte>();
        using var server = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var rx = client.Open(Source, 64, m => seen.Add(m.Payload[0]));
        var oldHandle = kit.Server.Protocol.Connection(client.Peer);
        long sameId = client.Peer;

        kit.Relog(client, sameId);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);

        Assert.Equal(SendResult.NotConnected, server.ToPeer(oldHandle, new byte[] { 9 }, 5, "k", "tag"));
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Empty(seen);
    }

    [Fact]
    public void ReplacingWorksAtFullPerConnectionFrameAndByteBudget()
    {
        var kit = new NetKit(1);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        var client = kit.Clients[0];
        var drops = new List<KeptSendDrop>();
        using var a = kit.Server.Open(Source, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        using var b = kit.Server.Open(Other, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        var c = kit.Server.Protocol.Connection(client.Peer);
        kit.Link(kit.Server, client).QueuedBytes = 10240;

        for (int i = 0; i < 32; i++)
        {
            Assert.Equal(SendResult.Queued, a.ToPeer(c, One, 5, "a" + i, i));
            Assert.Equal(SendResult.Queued, b.ToPeer(c, One, 5, "b" + i));
        }
        Assert.Equal(SendResult.KeptFull, a.ToPeer(c, One, 5, "new-key"));
        Assert.Equal(SendResult.Queued, a.ToPeer(c, One, 5, "a0", "replaced"));
        kit.Step();
        Assert.Equal((KeptDropReason.Replaced, 0), (Assert.Single(drops).Reason, (int)drops[0].Tag));

        kit.Link(kit.Server, client).QueuedBytes = 0;
        for (int i = 0; i < 10; i++) kit.Step();
        drops.Clear();
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        int overA = kit.Server.Protocol.FrameSize(a, 0);
        int overB = kit.Server.Protocol.FrameSize(b, 0);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(SendResult.Queued, a.ToPeer(c, new byte[8000 - overA], 5, "ka" + i, i));
            Assert.Equal(SendResult.Queued, b.ToPeer(c, new byte[8000 - overB], 5, "kb" + i));
        }
        Assert.Equal(SendResult.Queued, a.ToPeer(c, new byte[768 - overA], 5, "ka4", 4));
        Assert.Equal(SendResult.Queued, b.ToPeer(c, new byte[768 - overB], 5, "kb4"));
        Assert.Equal(SendResult.KeptFull, a.ToPeer(c, One, 5));
        Assert.Equal(SendResult.Queued, a.ToPeer(c, new byte[8000 - overA], 5, "ka0", "byte-replaced"));
        kit.Step();
        Assert.Equal((KeptDropReason.Replaced, 0), (Assert.Single(drops).Reason, (int)drops[0].Tag));
    }

    [Fact]
    public void DropKeptWhileUnavailableSkipsInsideCallback()
    {
        var t = new ScriptedTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = ServerWithPeers(t, guard, 2);
        bool ran = false;
        int keptAfterInsideCall = -1;
        using var ch = p.Open(Source, 64, _ => { }, new ChannelOptions
        {
            KeepSeconds = 5,
            OnDropped = _ =>
            {
                if (ran) return;
                ran = true;
                t.Available = false;
                p.DropKeptWhileUnavailable();
                keptAfterInsideCall = p.KeptCount;
            }
        });
        var c = p.Connection(2);
        Assert.Equal(SendResult.Queued, ch.ToPeer(c, new byte[] { 1 }, 0.5));
        Assert.Equal(SendResult.Queued, ch.ToPeer(c, new byte[] { 2 }, 5));
        t.Now = 0.6;
        p.Update();
        Assert.True(ran);
        Assert.Equal(1, keptAfterInsideCall);
    }

    [Fact]
    public void OnSentCallbackIsCapturedWhenTheChannelOpens()
    {
        var kit = new NetKit(1);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        var client = kit.Clients[0];
        int original = 0, replacement = 0;
        var opts = new ChannelOptions { KeepSeconds = 5, OnSent = _ => original++ };
        using var ch = kit.Server.Open(Source, 64, _ => { }, opts);
        opts.OnSent = _ => replacement++;
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, ch.ToPeer(client.Peer, One));
        kit.Link(kit.Server, client).QueuedBytes = 0;
        kit.Step();
        Assert.Equal((1, 0), (original, replacement));
    }

    [Fact]
    public void ChannelKeptReturnsToZeroAfterLinkDropResetAndUnavailable()
    {
        var t = new ScriptedTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = ServerWithPeers(t, guard, 2, 3);
        using var ch = p.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        Assert.Equal(SendResult.Queued, ch.ToPeer(p.Connection(2), One, 5));
        Assert.Equal(SendResult.Queued, ch.ToPeer(p.Connection(3), One, 5));
        Assert.Equal(2, ch.Kept);

        p.Disconnect(2);
        Assert.Equal(1, ch.Kept);

        t.Available = false;
        p.DropKeptWhileUnavailable();
        Assert.Equal(0, ch.Kept);
    }

    [Fact]
    public void RoundTripJitterVariesAckTiming()
    {
        int[] TraceQueue(double jitter)
        {
            var kit = new NetKit(1, seed: 7, options: new NetKitOptions { RoundTripSeconds = 0.1, RoundTripJitterSeconds = jitter });
            for (int i = 0; i < 4; i++) kit.Step();
            var link = kit.Link(kit.Server, kit.Clients[0]);
            link.DrainBytesPerSecond = 153600;
            link.QueuedBytes = 6000;
            var samples = new int[15];
            for (int i = 0; i < samples.Length; i++) { kit.Step(0.02f); samples[i] = link.QueuedBytes; }
            return samples;
        }
        Assert.NotEqual(TraceQueue(0), TraceQueue(0.08));
    }

    [Fact]
    public void SyncTimerRequiresStrictlyGreaterThanPoint05Seconds()
    {
        var kit = new NetKit(1, options: new NetKitOptions { SyncFrameSeconds = 0.025, RoundTripSeconds = 10 });
        for (int i = 0; i < 10; i++) kit.Step(0.025f);
        var link = kit.Link(kit.Server, kit.Clients[0]);
        link.QueuedBytes = 9000;
        link.StartSyncRefill(100000);
        long start = link.SyncChecks;
        for (int i = 0; i < 160; i++) kit.Step(0.025f);
        Assert.InRange(link.SyncChecks - start, 51, 55);
    }

    [Fact]
    public void GameModeServerToClientFramesWaitAtLeastHalfRoundTrip()
    {
        var kit = new NetKit(1, options: new NetKitOptions { RoundTripSeconds = 0.4, RoundTripJitterSeconds = 0 });
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        var client = kit.Clients[0];
        var link = kit.Link(kit.Server, client);
        link.DrainBytesPerSecond = 153600;
        double arrivedAt = -1;
        using var server = kit.Server.Open(Source, 64, _ => { });
        using var rx = client.Open(Source, 64, _ => arrivedAt = kit.Elapsed);
        double sentAt = kit.Elapsed;
        Assert.Equal(SendResult.Sent, server.ToPeer(client.Peer, One));
        Assert.True(kit.RunUntil(() => arrivedAt >= 0, 1.0f));
        Assert.True(arrivedAt - sentAt >= 0.2 - 1e-6, $"arrived in {arrivedAt - sentAt:F3} s, expected >= 0.2 s");
    }

    [Fact]
    public void JoinRoutedBytesQueuesAtJoinAndDelaysSync()
    {
        var without = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 100_000, JoinRoutedBytes = 0 });
        var with = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 100_000, JoinRoutedBytes = 500_000 });
        Assert.True(with.Link(with.Server, with.Clients[0]).QueuedBytes >= 500_000);
        double TimeSync(NetKit k)
        {
            var down = k.Link(k.Server, k.Clients[0]);
            double t = 0;
            while (down.SyncBacklogBytes > 0 && t < 30) { k.Step(0.02f); t += 0.02; }
            return t;
        }
        double t0 = TimeSync(without);
        double t1 = TimeSync(with);
        Assert.True(t1 - t0 >= 2.5, $"with={t1:F2}s vs without={t0:F2}s");
    }

    private static (NetKit Kit, KitMachine Closed, KitMachine Open) WithAClosedSocket()
    {
        var kit = new NetKit(2);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        kit.Clients[0].SocketClosed = true;
        return (kit, kit.Clients[0], kit.Clients[1]);
    }

    [Fact]
    public void SendsToAClosedConnectionStillListedAnswerNotConnected()
    {
        var (kit, closed, open) = WithAClosedSocket();
        int sent = 0, dropped = 0;
        var seen = new List<byte>();
        using var server = kit.Server.Open(Source, 64, _ => { },
            new ChannelOptions { KeepSeconds = 5, OnSent = _ => sent++, OnDropped = _ => dropped++ });
        using var rx = closed.Open(Source, 64, m => seen.Add(m.Payload[0]));
        var connection = kit.Server.Protocol.Connection(closed.Peer);
        Assert.True(kit.Server.Protocol.IsCurrent(connection));
        Assert.Contains(closed.Peer, kit.Server.Ready);

        Assert.Equal(SendResult.NotConnected, server.ToPeer(closed.Peer, One));
        Assert.Equal(SendResult.NotConnected, server.ToPeer(connection, One));
        Assert.Equal(SendResult.NotConnected, server.ToPeer(connection, One, 5, "key", "tag"));
        Assert.Equal(SendResult.Partial, server.ToAll(One, out var results));
        Assert.Equal(new Dictionary<long, SendResult> { [closed.Peer] = SendResult.NotConnected, [open.Peer] = SendResult.Sent }, results);
        Assert.Equal(SendResult.NotConnected, rx.ToServer(One));
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Equal((0, 0, 0), (sent, dropped, server.Kept));

        kit.Relog(closed);
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Equal(SendResult.NotConnected, server.ToPeer(connection, One));
        Assert.Equal(SendResult.Sent, server.ToPeer(kit.Server.Protocol.Connection(closed.Peer), new byte[] { 7 }));
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Equal(new byte[] { 7 }, seen);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void AFullQueueDoesNotHideThatTheSocketIsClosed(double keep)
    {
        var (kit, closed, _) = WithAClosedSocket();
        using var server = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        kit.Link(kit.Server, closed).QueuedBytes = 10240;
        var connection = kit.Server.Protocol.Connection(closed.Peer);
        Assert.Equal(SendResult.NotConnected, keep == 0 ? server.ToPeer(connection, One) : server.ToPeer(connection, One, keep));
        Assert.Equal((0, 0L), (server.Kept, kit.Server.QueueRefusals));
    }

    [Fact]
    public void WhatIsUnderWayWhenTheSocketClosesNeverArrives()
    {
        var kit = new NetKit(1);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        var client = kit.Clients[0];
        int atServer = 0, atClient = 0;
        using var server = kit.Server.Open(Source, 64, _ => atServer++);
        using var channel = client.Open(Source, 64, _ => atClient++);
        void Both()
        {
            Assert.Equal(SendResult.Sent, server.ToPeer(client.Peer, One));
            Assert.Equal(SendResult.Sent, channel.ToServer(One));
        }
        Both();
        kit.RunUntil(() => false, 1);
        Assert.Equal((1, 1), (atServer, atClient));

        kit.Link(kit.Server, client).Delay = kit.Link(client, kit.Server).Delay = .5;
        Both();
        client.SocketClosed = true;
        kit.JumpWorldTime(1000);
        kit.RunUntil(() => false, 5);
        Assert.Equal((1, 1), (atServer, atClient));
        Assert.InRange(client.ClientSeconds, 0, kit.WorldTime - 900);

        kit.Relog(client);
        kit.RunUntil(() => false, 2);
        Both();
        kit.RunUntil(() => false, 1);
        Assert.Equal((2, 2), (atServer, atClient));
    }

    [Fact]
    public void AFrameKeptBeforeTheSocketClosedDropsOnceAsDisconnected()
    {
        var kit = new NetKit(1);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        var client = kit.Clients[0];
        int sent = 0;
        var drops = new List<KeptSendDrop>();
        using var server = kit.Server.Open(Source, 64, _ => { },
            new ChannelOptions { KeepSeconds = 5, OnSent = _ => sent++, OnDropped = drops.Add });
        var connection = kit.Server.Protocol.Connection(client.Peer);
        var link = kit.Link(kit.Server, client);
        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, server.ToPeer(connection, One, 5, tag: "kept"));

        client.SocketClosed = true;
        kit.Step();
        Assert.True(kit.Server.Protocol.IsCurrent(connection));
        var drop = Assert.Single(drops);
        link.QueuedBytes = 0;
        kit.Relog(client);
        for (int i = 0; i < 4; i++) kit.Step();

        Assert.Single(drops);
        Assert.Equal((KeptDropReason.Disconnected, "kept", connection), (drop.Reason, (string)drop.Tag, drop.Connection));
        Assert.Equal((0, 0L, 1L), (sent, server.KeptSent, server.KeptDrops));
        Assert.Equal(SendResult.Sent, server.ToPeer(kit.Server.Protocol.Connection(client.Peer), One, 5));
    }
}
