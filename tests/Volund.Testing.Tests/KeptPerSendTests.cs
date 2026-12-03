using System.Buffers.Binary;
using Volund.Control;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// The per-send kept form (Channel.ToPeer with a keep time, replace key and tag), the per-channel share, the kept-sent
// counter and OnSent, and kept frames across a service outage and unload. Each kit test runs in both refill modes.
public class KeptPerSendTests
{
    private static readonly Source Source = new("mod.example", "kept");
    private static readonly Source Other = new("mod.example", "other");
    private static readonly Source Third = new("mod.example", "third");
    private static readonly byte[] One = { 1 };

    private static NetKit Ready(SyncRefillMode mode, int clients = 1)
    {
        var kit = new NetKit(clients, options: new NetKitOptions { SyncRefill = mode });
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        Assert.Equal(clients, kit.Server.Ready.Count);
        return kit;
    }

    private static PeerConnection Handle(NetKit kit, KitMachine client) => kit.Server.Protocol.Connection(client.Peer);

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void APerSendKeepTimeOverTheChannelsMaximumIsRefused(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        using var kept = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var plain = kit.Server.Open(Other, 64, _ => { });
        var c = Handle(kit, client);
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        foreach (double bad in new[] { 5.001, 30, double.PositiveInfinity, double.NaN, 0, -1 })
            Assert.Throws<ArgumentOutOfRangeException>(() => kept.ToPeer(c, One, bad));
        Assert.Equal(0, kit.Server.Protocol.KeptCount);
        Assert.Equal(SendResult.Queued, kept.ToPeer(c, One, 5));
        Assert.Equal(SendResult.Queued, kept.ToPeer(c, One, 0.25));
        // Only on a channel opened with a keep time, and only from the server.
        Assert.Throws<InvalidOperationException>(() => plain.ToPeer(c, One, 1));
        using var clientSide = client.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        Assert.Equal(SendResult.Unavailable, clientSide.ToPeer(client.Protocol.Connection(kit.Server.Peer), One, 1));
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void APerSendKeepTimeSetsThatFramesDeadline(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        var drops = new List<KeptSendDrop>();
        using var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 10, OnDropped = drops.Add });
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(Handle(kit, client), new byte[] { 1 }, 0.5, tag: "short"));
        Assert.Equal(SendResult.Queued, channel.ToPeer(Handle(kit, client), new byte[] { 2 }, 10, tag: "long"));
        kit.Step(0.45f);
        Assert.Empty(drops);
        kit.Step(0.1f);
        var drop = Assert.Single(drops);
        Assert.Equal((KeptDropReason.Expired, "short", (byte)1), (drop.Reason, (string)drop.Tag, drop.Payload[0]));
        Assert.Equal(1, kit.Server.Protocol.KeptCount);
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void ANewerFrameReplacesTheOlderUnsentOneWithTheSameKeyAndGoesToTheBack(SyncRefillMode mode)
    {
        var kit = Ready(mode, clients: 2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        var drops = new List<KeptSendDrop>();
        var otherDrops = new List<KeptSendDrop>();
        var seenA = new List<byte>();
        var seenB = new List<byte>();
        using var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        using var other = kit.Server.Open(Other, 64, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = otherDrops.Add });
        using var rxA = a.Open(Source, 64, m => seenA.Add(m.Payload[0]));
        using var rxA2 = a.Open(Other, 64, m => seenA.Add(m.Payload[0]));
        using var rxB = b.Open(Source, 64, m => seenB.Add(m.Payload[0]));
        kit.Link(kit.Server, a).QueuedBytes = 10240;
        kit.Link(kit.Server, b).QueuedBytes = 10240;
        var ca = Handle(kit, a);
        var cb = Handle(kit, b);

        Assert.Equal(SendResult.Queued, channel.ToPeer(ca, new byte[] { 1 }, 5, "health", "first"));
        Assert.Equal(SendResult.Queued, channel.ToPeer(ca, new byte[] { 2 }, 5, tag: "plain"));
        // The same key on another channel or to another connection is a different frame.
        Assert.Equal(SendResult.Queued, other.ToPeer(ca, new byte[] { 3 }, 5, "health", "other channel"));
        Assert.Equal(SendResult.Queued, channel.ToPeer(cb, new byte[] { 4 }, 5, "health", "other connection"));
        long refusals = kit.Server.QueueRefusals;
        Assert.Equal(SendResult.Queued, channel.ToPeer(ca, new byte[] { 5 }, 5, "health", "second"));
        Assert.Equal(refusals, kit.Server.QueueRefusals);
        kit.Step();
        var replaced = Assert.Single(drops);
        Assert.Equal((KeptDropReason.Replaced, "first", (byte)1, ca), (replaced.Reason, (string)replaced.Tag, replaced.Payload[0], replaced.Connection));
        Assert.Empty(otherDrops);
        // A replacement is the caller's choice, not a loss: not counted as a kept drop.
        Assert.Equal(0, kit.Server.KeptDrops);
        Assert.Equal(4, kit.Server.Protocol.KeptCount);

        kit.Link(kit.Server, a).QueuedBytes = 0;
        kit.Link(kit.Server, b).QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => seenA.Count == 3 && seenB.Count == 1, 2));
        for (int i = 0; i < 4; i++) kit.Step();
        // The channel's order: the unkeyed frame, then the replacement at the back; the other channel on its own.
        Assert.Equal(new byte[] { 2, 5 }, seenA.Where(x => x != 3).ToArray());
        Assert.Contains((byte)3, seenA);
        Assert.Equal(new byte[] { 4 }, seenB);
        Assert.Single(drops);
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void AKeyWhoseOlderFrameWasAlreadySentReplacesNothing(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        var drops = new List<KeptSendDrop>();
        var seen = new List<byte>();
        using var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        using var rx = client.Open(Source, 64, m => seen.Add(m.Payload[0]));
        var link = kit.Link(kit.Server, client);
        var c = Handle(kit, client);
        // Sent at once, then kept and flushed: both are gone from the server before the next frame with the key.
        Assert.Equal(SendResult.Sent, channel.ToPeer(c, new byte[] { 1 }, 5, "k"));
        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 2 }, 5, "k"));
        link.QueuedBytes = 0;
        kit.Step();
        Assert.Equal(0, kit.Server.Protocol.KeptCount);
        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 3 }, 5, "k"));
        link.QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => seen.Count == 3, 1));
        Assert.Equal(new byte[] { 1, 2, 3 }, seen);
        Assert.Empty(drops);

        // Room again before the library's next update: the newer frame goes at once and the older, unsent one is
        // replaced; it never arrives.
        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 4 }, 5, "k", "older"));
        link.QueuedBytes = 0;
        Assert.Equal(SendResult.Sent, channel.ToPeer(c, new byte[] { 5 }, 5, "k", "newer"));
        Assert.True(kit.RunUntil(() => seen.Count == 4, 1));
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Equal(new byte[] { 1, 2, 3, 5 }, seen);
        Assert.Equal((KeptDropReason.Replaced, "older"), (Assert.Single(drops).Reason, (string)drops[0].Tag));
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void ResendingWithTheSameKeyExtendsTheDeadline(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        var drops = new List<KeptSendDrop>();
        var seen = new List<byte>();
        using var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 1, OnDropped = drops.Add });
        using var rx = client.Open(Source, 64, m => seen.Add(m.Payload[0]));
        var link = kit.Link(kit.Server, client);
        var c = Handle(kit, client);
        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 1 }, 1, "pos", 1));
        kit.Step(0.8f);
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 2 }, 1, "pos", 2));
        // Past the first frame's deadline (1.0 s) but within the replacement's (1.8 s).
        kit.Step(0.5f);
        Assert.Equal(new[] { (KeptDropReason.Replaced, 1) }, drops.Select(d => (d.Reason, (int)d.Tag)).ToArray());
        Assert.Equal(1, kit.Server.Protocol.KeptCount);
        link.QueuedBytes = 0;
        Assert.True(kit.RunUntil(() => seen.Count == 1, 1));
        Assert.Equal(new byte[] { 2 }, seen);
        Assert.Equal(0, kit.Server.KeptDrops);
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void OneChannelFilledToItsShareWhileAnotherStillKeeps(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        var drops = new List<KeptSendDrop>();
        using var full = kit.Server.Open(Source, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        using var other = kit.Server.Open(Other, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        var c = Handle(kit, client);

        // Frames: 32 on one channel, then the share refuses and counts like the connection's budget does.
        for (int i = 0; i < ChannelOptions.MaxKeptFramesPerChannel; i++)
            Assert.Equal(SendResult.Queued, full.ToPeer(c, new[] { (byte)i }, 5, "k" + i, i));
        long refusals = kit.Server.QueueRefusals;
        Assert.Equal(SendResult.RateLimited, full.ToPeer(c, One));
        Assert.Equal(SendResult.KeptFull, full.ToPeer(c, One, 5, tag: "over"));
        Assert.Equal(refusals + 2, kit.Server.QueueRefusals);
        // A key already kept on the full channel still replaces: the share counts the older frame as gone.
        Assert.Equal(SendResult.Queued, full.ToPeer(c, One, 5, "k3", "replacement"));
        // The other channel still keeps its own 32.
        for (int i = 0; i < ChannelOptions.MaxKeptFramesPerChannel; i++)
            Assert.Equal(SendResult.Queued, other.ToPeer(c, One, 5));
        Assert.Equal(SendResult.KeptFull, other.ToPeer(c, One, 5));
        Assert.Equal(64, kit.Server.Protocol.KeptCount);
        kit.Step();
        Assert.Equal((KeptDropReason.Replaced, 3), (Assert.Single(drops).Reason, (int)drops[0].Tag));
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void TheShareHolds32768BytesAndReplacingAtTheShareStillWorks(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        var drops = new List<KeptSendDrop>();
        using var channel = kit.Server.Open(Source, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        using var other = kit.Server.Open(Other, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        var c = Handle(kit, client);
        int overhead = kit.Server.Protocol.FrameSize(channel, 0);
        for (int i = 0; i < 4; i++) Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[8000 - overhead], 5, "k" + i, i));
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[768 - overhead], 5, "last", 4)); // 32,768 exactly
        Assert.Equal(SendResult.KeptFull, channel.ToPeer(c, One, 5, tag: "over"));
        Assert.Equal(SendResult.KeptFull, channel.ToPeer(c, new byte[8001 - overhead], 5, "k0", "too big to replace"));
        // Nothing was replaced by the refused frame.
        kit.Step();
        Assert.Empty(drops);
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[8000 - overhead], 5, "k0", "replacement"));
        kit.Step();
        Assert.Equal((KeptDropReason.Replaced, 0), (Assert.Single(drops).Reason, (int)drops[0].Tag));
        Assert.Equal(SendResult.Queued, other.ToPeer(c, new byte[8000], 5));
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void AFullConnectionBudgetIsVisibleToThePerSendForm(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        using var a = kit.Server.Open(Source, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var b = kit.Server.Open(Other, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var third = kit.Server.Open(Third, 8192, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        kit.Link(kit.Server, client).QueuedBytes = 10240;
        var c = Handle(kit, client);
        for (int i = 0; i < 32; i++)
        {
            Assert.Equal(SendResult.Queued, a.ToPeer(c, One, 5));
            Assert.Equal(SendResult.Queued, b.ToPeer(c, One, 5));
        }
        long refusals = kit.Server.QueueRefusals;
        // The third channel is well under its share; the connection is at 64 frames.
        Assert.Equal(SendResult.KeptFull, third.ToPeer(c, One, 5, tag: "budget"));
        // The plain form keeps its 0.6.0 answer.
        Assert.Equal(SendResult.RateLimited, third.ToPeer(c, One));
        Assert.Equal(refusals + 2, kit.Server.QueueRefusals);
        // The library's replies keep their own reserve.
        Assert.Equal(SendResult.Queued, third.ToPeerKept(c, One, 5));
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void OnSentAndTheKeptSentCounterCountOnlyFramesThatWereKept(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        var sent = new List<KeptSendSent>();
        var seen = new List<byte>();
        using var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5, OnSent = sent.Add });
        using var rx = client.Open(Source, 64, m => seen.Add(m.Payload[0]));
        var link = kit.Link(kit.Server, client);
        var c = Handle(kit, client);
        Assert.Equal(SendResult.Sent, channel.ToPeer(c, new byte[] { 1 }, 5, tag: "at once"));
        Assert.Equal(SendResult.Sent, channel.ToPeer(c, new byte[] { 2 }));
        kit.Step();
        Assert.Empty(sent);
        Assert.Equal(0, kit.Server.KeptSent);

        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 3 }, 5, tag: "kept"));
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 4 }));
        kit.Step(0.5f);
        Assert.Empty(sent);
        link.QueuedBytes = 0;
        kit.Step();
        Assert.Equal(2, kit.Server.KeptSent);
        Assert.Equal(2, sent.Count);
        Assert.Equal(("kept", c), ((string)sent[0].Tag, sent[0].Connection));
        Assert.Null(sent[1].Tag);
        Assert.InRange(sent[0].KeptSeconds, 0.5, 0.6);
        // Once each, never again.
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Equal(2, sent.Count);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, seen);
        Assert.Equal(0, kit.Server.KeptDrops);
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void KeptFramesAreSentAndCountedDuringAJoin(SyncRefillMode mode)
    {
        var kit = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 200_000, SyncRefill = mode });
        var client = kit.Clients[0];
        var down = kit.Link(kit.Server, client);
        var sent = new List<KeptSendSent>();
        var drops = new List<KeptSendDrop>();
        var seen = new List<byte>();
        using var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 30, OnSent = sent.Add, OnDropped = drops.Add });
        using var rx = client.Open(Source, 64, m => seen.Add(m.Payload[0]));
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Contains(client.Peer), 2));
        byte next = 0;
        int queued = 0, steps = 0;
        long sentDuringJoin = 0;
        while (down.SyncBacklogBytes > 0 && steps < 3000)
        {
            kit.Step();
            if (next < 40 && ++steps % 12 == 0)
            {
                var result = channel.ToPeer(Handle(kit, client), new[] { ++next }, 30, tag: (int)next);
                if (result == SendResult.Queued) queued++;
                else Assert.Equal(SendResult.Sent, result);
            }
            sentDuringJoin = kit.Server.KeptSent;
        }
        Assert.True(kit.RunUntil(() => seen.Count == next, 30));
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.True(queued > 0, "the join kept some frames");
        Assert.True(sentDuringJoin > 0, "kept frames went out while the sync ran");
        Assert.Equal(queued, kit.Server.KeptSent);
        Assert.Equal(queued, sent.Count);
        Assert.Equal(sent.Select(s => (int)s.Tag).Distinct().Count(), sent.Count);
        Assert.Empty(drops);
        Assert.Equal(0, kit.Server.KeptDrops);
        Assert.Equal(Enumerable.Range(1, next).Select(i => (byte)i).ToArray(), seen.ToArray());
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void TheCapCountsTheFrameItselfAtTheExactEdge(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        var seen = new List<byte>();
        using var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var rx = client.Open(Source, 64, m => seen.Add(m.Payload[0]));
        var link = kit.Link(kit.Server, client);
        var c = Handle(kit, client);
        var reply = new byte[12];
        // 11-byte header + 18-byte key + 12-byte payload = 41 bytes, compared with 8,128 less what is queued.
        int frame = kit.Server.Protocol.FrameSize(channel, reply.Length);
        Assert.Equal(41, frame);
        link.QueuedBytes = PeerProtocol.QueueLimit - frame - 1;
        Assert.Equal(SendResult.Sent, channel.ToPeer(c, reply));
        link.QueuedBytes = PeerProtocol.QueueLimit - frame;
        Assert.Equal(SendResult.Sent, channel.ToPeer(c, reply));
        link.QueuedBytes = PeerProtocol.QueueLimit - frame + 1;
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, reply));
        // The consumer's case: 8,128 bytes queued keeps a 12-byte reply.
        link.QueuedBytes = 0;
        kit.Step();
        link.QueuedBytes = PeerProtocol.QueueLimit;
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, reply, 5));
        // A kept frame goes when the same test passes: one byte over stays, the exact edge goes.
        link.QueuedBytes = PeerProtocol.QueueLimit - frame + 1;
        kit.Step();
        Assert.Equal(1, kit.Server.Protocol.KeptCount);
        link.QueuedBytes = PeerProtocol.QueueLimit - frame;
        kit.Step();
        Assert.Equal(0, kit.Server.Protocol.KeptCount);
        Assert.Equal(2, kit.Server.KeptSent);
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void ALeavingClientIsDisconnectedAndARestartEndsTheSession(SyncRefillMode mode)
    {
        var kit = Ready(mode, clients: 2);
        var a = kit.Clients[0];
        var b = kit.Clients[1];
        var drops = new List<KeptSendDrop>();
        var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 10, OnDropped = drops.Add });
        kit.Link(kit.Server, a).QueuedBytes = 10240;
        kit.Link(kit.Server, b).QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(Handle(kit, a), new byte[] { 1 }, 10, tag: "left"));
        Assert.Equal(SendResult.Queued, channel.ToPeer(Handle(kit, b), new byte[] { 2 }, 10, tag: "restart"));
        kit.Disconnect(a);
        kit.Step();
        Assert.Equal((KeptDropReason.Disconnected, "left"), (Assert.Single(drops).Reason, (string)drops[0].Tag));
        kit.RestartServer();
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Equal(2, drops.Count);
        Assert.Equal((KeptDropReason.SessionEnded, "restart"), (drops[1].Reason, (string)drops[1].Tag));
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void CountsTellTheLibrarysRepliesFromConsumerChannels(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        using var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 1 });
        using var other = kit.Server.Open(Other, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        using var library = kit.Server.Open(Third, 64, _ => { });
        var link = kit.Link(kit.Server, client);
        var c = Handle(kit, client);
        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 1 }, 1, "k"));
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 2 }, 1, "k"));
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 3 }, 0.5));
        Assert.Equal(SendResult.Queued, other.ToPeer(c, new byte[] { 4 }));
        Assert.Equal(SendResult.Queued, library.ToPeerKept(c, new byte[] { 5 }, 0.5));
        Assert.Equal(SendResult.Queued, library.ToPeerKept(c, new byte[] { 6 }, 5));
        Assert.Equal((2, 1, 2), (channel.Kept, other.Kept, library.Kept));
        kit.Step(0.6f);
        link.QueuedBytes = 0;
        kit.Step();
        // Per channel: kept now, sent after keeping, dropped, replaced.
        Assert.Equal((0, 1L, 1L, 1L), (channel.Kept, channel.KeptSent, channel.KeptDrops, channel.KeptReplaced));
        Assert.Equal((0, 1L, 0L, 0L), (other.Kept, other.KeptSent, other.KeptDrops, other.KeptReplaced));
        Assert.Equal((0, 1L, 1L, 0L), (library.Kept, library.KeptSent, library.KeptDrops, library.KeptReplaced));
        // Per server: the totals and the library's part of each.
        Assert.Equal((3L, 1L), (kit.Server.KeptSent, kit.Server.LibraryKeptSent));
        Assert.Equal((2L, 1L), (kit.Server.KeptDrops, kit.Server.LibraryKeptDrops));
    }

    [Theory]
    [InlineData(SyncRefillMode.Game)]
    [InlineData(SyncRefillMode.Instant)]
    public void TheCountersSnapshotMatchesTheMachineAndAllocatesNothing(SyncRefillMode mode)
    {
        var kit = Ready(mode);
        var client = kit.Clients[0];
        using var channel = kit.Server.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 0.5 });
        using var library = kit.Server.Open(Other, 64, _ => { });
        var link = kit.Link(kit.Server, client);
        var c = Handle(kit, client);
        link.QueuedBytes = 10240;
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, One, 0.5));
        Assert.Equal(SendResult.Queued, library.ToPeerKept(c, One, 5));
        Assert.Equal(SendResult.RateLimited, library.ToPeer(c, One));
        kit.Step(0.6f);
        link.QueuedBytes = 0;
        kit.Step();
        var server = kit.Server.Counters;
        Assert.Equal((kit.Server.RateDrops, kit.Server.RelayDrops, kit.Server.SuppressedWarnings, kit.Server.QueueRefusals),
            (server.RateDrops, server.RelayDrops, server.WarningsSuppressed, server.QueueRefusals));
        Assert.Equal((kit.Server.KeptSent, kit.Server.KeptDrops, kit.Server.LibraryKeptSent, kit.Server.LibraryKeptDrops),
            (server.KeptSent, server.KeptDrops, server.LibraryKeptSent, server.LibraryKeptDrops));
        Assert.Equal((0L, 1L, 1L, 0L), (server.ChannelKeptSent, server.ChannelKeptDrops, server.LibraryKeptSent, server.LibraryKeptDrops));
        // A client's snapshot is its own.
        Assert.Equal(default, client.Counters);
        long total = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) total += kit.Server.Counters.KeptSent;
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(1000, total);
    }

    private sealed class QueueTransport : IPeerTransport
    {
        public double Now { get; set; }
        public bool Available { get; set; } = true;
        public int Queue { get; set; }
        public readonly List<(long Peer, byte[] Frame)> Sent = new();
        public bool Transmit(long peer, byte[] frame) { Sent.Add((peer, frame)); return Available; }
        public bool Admin(long peer) => false;
        public bool HostAdmin() => true;
        public int QueuedBytes(long peer) => Queue;
        public void Warn(string error) { }
    }

    private static PeerProtocol Server(QueueTransport t, CallbackGuard guard)
    {
        var p = new PeerProtocol(t, guard) { Local = 1, Server = 1 };
        p.Connect(2);
        var hello = new byte[9];
        BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(1), PeerProtocol.Version);
        p.Receive(2, hello);
        t.Sent.Clear();
        return p;
    }

    [Fact]
    public void FramesHeldWhenTheServiceStopsAreDroppedAndNeverSentAfterAReopen()
    {
        var t = new QueueTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = Server(t, guard);
        var drops = new List<KeptSendDrop>();
        var inside = new List<bool>();
        var channel = p.Open(Source, 64, _ => { }, new ChannelOptions
        {
            KeepSeconds = 5,
            OnDropped = d => { drops.Add(d); inside.Add(guard.InCallback); }
        });
        var c = p.Connection(2);
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 1 }, 5, "k", "a"));
        Assert.Equal(SendResult.Queued, channel.ToPeer(c, new byte[] { 2 }));
        Assert.Equal(SendResult.Queued, channel.ToPeerKept(c, new byte[] { 3 }, 5));

        // The peer channel faults (or a test outage starts): the plugin's update calls this instead of the tick.
        t.Available = false;
        p.DropKeptWhileUnavailable();
        Assert.Equal(0, p.KeptCount);
        Assert.Equal(3, p.KeptDrops);
        Assert.Equal(Enumerable.Repeat(KeptDropReason.Unavailable, 3), drops.Select(d => d.Reason));
        Assert.Equal("a", drops[0].Tag);
        Assert.All(inside, Assert.True);
        // Nothing to report twice.
        p.DropKeptWhileUnavailable();
        Assert.Equal(3, drops.Count);

        // The consumer disposes and reopens on the status change; the service comes back with room.
        channel.Dispose();
        t.Available = true;
        p.Update();
        using var reopened = p.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        p.Update();
        t.Queue = 0;
        for (int i = 0; i < 3; i++) { t.Now += 0.02; p.Update(); p.FlushBeforeSync(2); }
        Assert.Empty(t.Sent);
        Assert.Equal(0, p.KeptSent);
    }

    [Fact]
    public void FramesHeldAtUnloadAreDroppedAndNeverSentAfterAReopen()
    {
        var t = new QueueTransport { Queue = 10240 };
        var guard = new CallbackGuard(_ => { });
        var p = Server(t, guard);
        var drops = new List<KeptSendDrop>();
        var channel = p.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5, OnDropped = drops.Add });
        Assert.Equal(SendResult.Queued, channel.ToPeer(p.Connection(2), new byte[] { 1 }, 5, tag: "held"));
        p.Shutdown(notifyDrops: true);
        Assert.Equal((KeptDropReason.SessionEnded, "held"), (Assert.Single(drops).Reason, (string)drops[0].Tag));

        // Same source, same peer, room at once: nothing old goes out.
        p.Local = p.Server = 1;
        p.Connect(2);
        var hello = new byte[9];
        BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(1), PeerProtocol.Version);
        p.Receive(2, hello);
        t.Sent.Clear();
        using var reopened = p.Open(Source, 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
        t.Queue = 0;
        for (int i = 0; i < 3; i++) { t.Now += 0.02; p.Update(); p.FlushBeforeSync(2); }
        Assert.Empty(t.Sent);
        Assert.Single(drops);
    }
}
