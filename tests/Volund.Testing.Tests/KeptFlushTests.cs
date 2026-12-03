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

    // When a transmit faults the peer channel (Available becomes false and returns false) during FlushKept
    // or FlushBeforeSync, or when Update runs after !Available, kept frames must drop with Unavailable, not SessionEnded.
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

        // Model PeerNetwork.Transmit catching an exception via ServiceGate.Run: PeerChannel faults -> Available=false, returns false.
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

    // FlushBeforeSync must do nothing when !transport.Available (no queue read, no transmit, no expiry drop).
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

    // FlushBeforeSync must not flush re-entrantly while inside a callback.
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
        // First frame expires and triggers OnDropped inside callback; second frame must not flush from FlushBeforeSync inside that callback.
        p.Update();
        Assert.True(checkedInCallback);
        Assert.Equal(0, sentInside);
        Assert.Equal(1, p.KeptCount);
    }

    // Library replies are exempt from consumer SyncAllowance in FlushBeforeSync.
    [Fact]
    public void LibraryRepliesFlushBeforeSyncEvenWhenConsumerAllowanceExhausted()
    {
        var t = new ScriptedTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = ServerWithPeers(t, guard, 2);
        using var consumer = p.Open(Source, 1000, _ => { }, new ChannelOptions { KeepSeconds = 30 });
        using var lib = p.Open(Lib, 128, _ => { });
        var c = p.Connection(2);

        // Exhaust the 4,096 B consumer burst (and into debt).
        for (int i = 0; i < 10; i++)
            Assert.Equal(SendResult.Queued, consumer.ToPeer(c, new byte[600], 30));
        t.Queue = 0;
        p.FlushBeforeSync(2);
        t.Queue = 0;
        int before = t.Sent.Count;
        p.FlushBeforeSync(2);
        Assert.Equal(before, t.Sent.Count); // consumer allowance <= 0

        // Queue a library reply while queue is full, then open room: FlushBeforeSync must send the library reply immediately.
        t.Queue = 10240;
        Assert.Equal(SendResult.Queued, lib.ToPeerKept(c, new byte[] { 77 }, 5));
        t.Queue = 0;
        p.FlushBeforeSync(2);

        Assert.Equal(before + 1, t.Sent.Count);
        Assert.Equal(1, p.LibraryKeptSent);
    }

    // SyncAllowance is capped at SyncFlushBurst (4,096 B) even after a long idle period.
    [Fact]
    public void SyncAllowanceIsCappedAtBurstAfterLongIdle()
    {
        var t = new ScriptedTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = ServerWithPeers(t, guard, 2);
        using var consumer = p.Open(Source, 1000, _ => { }, new ChannelOptions { KeepSeconds = 30 });
        var c = p.Connection(2);

        // Prime SyncAllowanceAt at t=0, then sit idle for 60 seconds (would accumulate 122,880 B if uncapped).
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
        // 693 B each on wire: burst 4,096 allows 6 frames (6 * 693 = 4,158, into debt), never all 12.
        Assert.Equal(6, t.Sent.Count - before);
    }

    // Per-send ToPeer rejects a stale PeerConnection after Relog with the same peer ID.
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

    // Replacing a key works when the per-connection frame/byte budget is full across two channels.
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

        // Fill connection frame budget (32 + 32 = 64 frames).
        for (int i = 0; i < 32; i++)
        {
            Assert.Equal(SendResult.Queued, a.ToPeer(c, One, 5, "a" + i, i));
            Assert.Equal(SendResult.Queued, b.ToPeer(c, One, 5, "b" + i));
        }
        Assert.Equal(SendResult.KeptFull, a.ToPeer(c, One, 5, "new-key"));
        Assert.Equal(SendResult.Queued, a.ToPeer(c, One, 5, "a0", "replaced"));
        kit.Step();
        Assert.Equal((KeptDropReason.Replaced, 0), (Assert.Single(drops).Reason, (int)drops[0].Tag));

        // Drain and repeat for the 65,536-byte connection budget (32,768 + 32,768).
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

    // DropKeptWhileUnavailable does nothing while inside a callback.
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

    // NetKit captures ChannelOptions.OnSent when opening the channel.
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

    // Channel.Kept drops to 0 when kept frames are cleared by Disconnect, Reset, or DropKeptWhileUnavailable.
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

    // RoundTripJitterSeconds > 0 changes ack drain timing relative to zero jitter.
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

    // SyncFrame uses strict > 0.05f (at 40 fps / 0.025 s frame, 2 frames = 0.05f does NOT trigger; 3rd frame does).
    [Fact]
    public void SyncTimerRequiresStrictlyGreaterThanPoint05Seconds()
    {
        var kit = new NetKit(1, options: new NetKitOptions { SyncFrameSeconds = 0.025, RoundTripSeconds = 10 });
        for (int i = 0; i < 10; i++) kit.Step(0.025f);
        var link = kit.Link(kit.Server, kit.Clients[0]);
        link.QueuedBytes = 9000;
        link.StartSyncRefill(100000);
        long start = link.SyncChecks;
        // At 0.025 s/frame: Frame 1 checks peer (syncTimer=0.025), Frame 2 reaches 0.050 (strict > 0.05f is false),
        // Frame 3 reaches 0.075 (> 0.05f arms nextSyncPeer=0), Frame 4 checks peer -> 3 frames/cycle (~53 checks in 160).
        // With >= 0.05f, Frame 2 arms immediately -> 2 frames/cycle (~80 checks in 160).
        for (int i = 0; i < 160; i++) kit.Step(0.025f);
        Assert.InRange(link.SyncChecks - start, 51, 55);
    }

    // Server-to-client frames in Game mode arrive no earlier than RoundTripSeconds / 2 after leaving the socket.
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

    // JoinRoutedBytes queues routed bytes immediately on join and delays world sync.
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
        // 500 KB at 153,600 B/s adds ~3.25 s before sync can resume.
        Assert.True(t1 - t0 >= 2.5, $"with={t1:F2}s vs without={t0:F2}s");
    }
}
