using Volund.Testing;

namespace Volund.Tests;

public class PeerConnectionTests
{
    private static readonly Source Source = new("mod.example", "channel");
    private static readonly byte[] One = { 1 };

    private static NetKit Ready(int clients = 1)
    {
        var kit = new NetKit(clients);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        Assert.Equal(clients, kit.Server.Ready.Count);
        return kit;
    }

    [Fact]
    public void RelayFloodLeavesCapacityForOtherSendersEachSecond()
    {
        var kit = Ready(3);
        var a = kit.Clients[0]; var b = kit.Clients[1]; var c = kit.Clients[2];
        var seen = new List<ChannelMessage>();
        using var s = kit.Server.Open(Source, 1, _ => { });
        using var ca = a.Open(Source, 1, _ => { });
        using var cb = b.Open(Source, 1, _ => { });
        using var cc = c.Open(Source, 1, seen.Add);
        for (int second = 0; second < 3; second++)
        {
            for (int i = 0; i < 100; i++) ca.ToPeer(c.Peer, One);
            Assert.Equal(SendResult.Sent, cb.ToPeer(c.Peer, One));
            kit.Step(); kit.Step();
            kit.Step(1.01f);
        }
        Assert.Equal(99, seen.Count(m => m.Sender == a.Peer));
        Assert.Equal(3, seen.Count(m => m.Sender == b.Peer));
        Assert.Equal(201, kit.Server.RelayDrops);
    }

    // A relay the queue limit admits is never refused by the per-sender share alone: a sender's first frame to a
    // destination each second passes, however many clients share the destination's limits.
    [Theory]
    [InlineData(2, 8000)]
    [InlineData(4, 8000)]
    [InlineData(10, 8000)]
    [InlineData(10, 2000)]
    public void ALoneSendersFirstRelayEachSecondPassesWhateverItsShare(int clients, int payload)
    {
        var kit = Ready(clients);
        var a = kit.Clients[0]; var target = kit.Clients[1];
        var seen = new List<ChannelMessage>();
        using var s = kit.Server.Open(Source, 8192, _ => { });
        var others = kit.Clients.Skip(2).Select(c => c.Open(Source, 8192, _ => { })).ToList();
        using var sender = a.Open(Source, 8192, _ => { });
        using var receiver = target.Open(Source, 8192, seen.Add);
        kit.Step(); kit.Step();
        for (int second = 0; second < 2; second++)
        {
            Assert.Equal(SendResult.Sent, sender.ToPeer(target.Peer, new byte[payload]));
            Assert.True(kit.RunUntil(() => seen.Count == second + 1, 1));
            kit.Step(1.01f);
        }
        Assert.All(seen, m => Assert.Equal((a.Peer, payload), (m.Sender, m.Payload.Length)));
        Assert.Equal(0, kit.Server.RelayDrops);
        // Beyond the first frame the share applies again, and a drop is counted only on the server.
        Assert.Equal(SendResult.Sent, sender.ToPeer(target.Peer, new byte[payload]));
        Assert.Equal(SendResult.Sent, sender.ToPeer(target.Peer, new byte[payload]));
        for (int i = 0; i < 5; i++) kit.Step();
        Assert.Equal(3, seen.Count);
        Assert.Equal(1, kit.Server.RelayDrops);
        foreach (var c in others) c.Dispose();
    }

    [Fact]
    public void EveryReadySenderGetsItsFirstRelayThroughEvenAfterTheDestinationsTotalIsSpent()
    {
        var kit = Ready(4);
        var target = kit.Clients[3];
        var seen = new List<ChannelMessage>();
        using var s = kit.Server.Open(Source, 8192, _ => { });
        var senders = kit.Clients.Take(3).Select(c => c.Open(Source, 8192, _ => { })).ToList();
        using var receiver = target.Open(Source, 8192, seen.Add);
        kit.Step(); kit.Step();
        // Each frame alone fills half the destination's 16,384-byte total, so the third sender's comes after it is spent.
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(SendResult.Sent, senders[i].ToPeer(target.Peer, new byte[8000]));
            Assert.True(kit.RunUntil(() => seen.Count == i + 1, 1));
        }
        Assert.Equal(kit.Clients.Take(3).Select(c => c.Peer), seen.Select(m => m.Sender));
        Assert.Equal(0, kit.Server.RelayDrops);
        foreach (var c in senders) c.Dispose();
    }

    [Fact]
    public void ARelayTheServerCouldNeverForwardIsRefusedAtTheSender()
    {
        var kit = Ready(2);
        var a = kit.Clients[0]; var target = kit.Clients[1];
        var seen = new List<ChannelMessage>();
        using var s = kit.Server.Open(Source, 8192, _ => { });
        using var sender = a.Open(Source, 8192, _ => { });
        using var receiver = target.Open(Source, 8192, seen.Add);
        kit.Step(); kit.Step();
        // Frame: 11-byte header, the channel key, the payload and an 8-byte sender stamp, against the 8,128-byte queue limit.
        int largest = 8128 - 11 - System.Text.Encoding.UTF8.GetByteCount("11/mod.examplechannel") - 8;
        Assert.Equal(SendResult.TooLarge, sender.ToPeer(target.Peer, new byte[largest + 1]));
        Assert.Equal(SendResult.Sent, sender.ToServer(new byte[largest + 1]));
        Assert.Equal(SendResult.Sent, sender.ToPeer(target.Peer, new byte[largest]));
        Assert.True(kit.RunUntil(() => seen.Count == 1, 1));
        Assert.Equal(largest, seen.Single().Payload.Length);
        Assert.Equal(0, kit.Server.RelayDrops);
    }

    [Fact]
    public void StalledDestinationYieldsWithoutBlockingOthers()
    {
        var kit = Ready(3);
        var a = kit.Clients[0]; var b = kit.Clients[1]; var stalled = kit.Clients[2];
        var atB = new List<ChannelMessage>();
        var atStalled = new List<ChannelMessage>();
        using var s = kit.Server.Open(Source, 1, _ => { });
        using var ca = a.Open(Source, 1, _ => { });
        using var cb = b.Open(Source, 1, atB.Add);
        using var cs = stalled.Open(Source, 1, atStalled.Add);
        kit.Link(kit.Server, stalled).QueuedBytes = 20000;
        ca.ToPeer(stalled.Peer, One);
        ca.ToPeer(b.Peer, One);
        Assert.Equal(SendResult.Partial, s.ToAll(One, out var each));
        Assert.Equal(SendResult.RateLimited, each[stalled.Peer]);
        Assert.Equal(SendResult.Sent, each[b.Peer]);
        kit.Step(); kit.Step();
        Assert.Empty(atStalled);
        Assert.Equal(2, atB.Count);
        Assert.Equal(1, kit.Server.RelayDrops);
    }

    [Fact]
    public void ConnectionHandlesWorkAsDictionaryKeys()
    {
        var kit = new NetKit(4);
        var handles = new List<PeerConnection>();
        kit.Server.Joined += handles.Add;
        for (int i = 0; i < 6; i++) kit.Step();
        Assert.Equal(4, handles.Count);
        Assert.Equal(4, handles.Distinct().Count());
        Assert.True(handles.Select(h => h.GetHashCode()).Distinct().Count() > 1);
        var byHandle = handles.ToDictionary(h => h, h => h.Peer);
        Assert.All(handles, h => Assert.Equal(h.Peer, byHandle[h]));
    }

    [Fact]
    public void NoisyChannelLeavesAnotherChannelsWarningVisible()
    {
        var kit = Ready();
        using var noisy = kit.Server.Open(new Source("mod.one", "noisy"), 1, _ => throw new InvalidOperationException("noisy"));
        using var quiet = kit.Server.Open(new Source("mod.two", "quiet"), 1, _ => throw new InvalidOperationException("quiet broke"));
        using var n = kit.Clients[0].Open(new Source("mod.one", "noisy"), 1, _ => { });
        using var q = kit.Clients[0].Open(new Source("mod.two", "quiet"), 1, _ => { });
        for (int i = 0; i < 5; i++) n.ToServer(One);
        q.ToServer(One);
        kit.Step();
        Assert.Contains(kit.Trace, t => t.Data.Contains("quiet broke"));
        Assert.Equal(4, kit.Server.SuppressedWarnings);
    }

    [Fact]
    public void RestartChangesTheServerPeerId()
    {
        var kit = Ready();
        long before = kit.Server.Peer;
        var joined = new List<PeerConnection>();
        var left = new List<PeerConnection>();
        kit.Clients[0].Joined += joined.Add;
        kit.Clients[0].Left += left.Add;
        kit.RestartServer();
        for (int i = 0; i < 6; i++) kit.Step();
        Assert.NotEqual(before, kit.Server.Peer);
        Assert.Equal(before, Assert.Single(left).Peer);
        Assert.Equal(kit.Server.Peer, Assert.Single(joined).Peer);
    }

    [Fact]
    public void BarePeerIdFollowsANewcomer()
    {
        var kit = Ready(2);
        var a = kit.Clients[0]; var b = kit.Clients[1];
        ChannelMessage request = default;
        var atB = new List<ChannelMessage>();
        using var s = kit.Server.Open(Source, 1, m => request = m);
        using var ca = a.Open(Source, 1, _ => { });
        using var cb = b.Open(Source, 1, atB.Add);
        ca.ToServer(One);
        kit.Step();
        long aId = a.Peer;
        Assert.Equal(aId, request.Connection.Peer);
        kit.Relog(a);
        kit.Relog(b, aId);
        for (int i = 0; i < 6; i++) kit.Step();
        Assert.Equal(SendResult.Sent, s.ToPeer(request.Sender, One));
        Assert.Equal(SendResult.NotConnected, s.ToPeer(request.Connection, One));
        kit.Step();
        Assert.Single(atB);
    }

    [Fact]
    public void DepartedSendersHeldRelayIsDiscardedByTheReceiver()
    {
        var kit = Ready(2);
        var a = kit.Clients[0]; var c = kit.Clients[1];
        var seen = new List<ChannelMessage>();
        using var s = kit.Server.Open(Source, 1, _ => { });
        using var ca = a.Open(Source, 1, _ => { });
        using var cc = c.Open(Source, 1, seen.Add);
        var down = kit.Link(kit.Server, c);
        down.Hold();
        Assert.Equal(SendResult.Sent, ca.ToPeer(c.Peer, One));
        kit.Step();
        kit.Relog(a, a.Peer);
        for (int i = 0; i < 6; i++) kit.Step();
        down.Release();
        for (int i = 0; i < 4; i++) kit.Step();
        Assert.Empty(seen);
    }

    [Fact]
    public void PreRestartHandleDoesNotMatchTheReconnectedClient()
    {
        var kit = new NetKit(1);
        var c = kit.Clients[0];
        PeerConnection before = default;
        kit.Server.Joined += h => before = h;
        for (int i = 0; i < 6; i++) kit.Step();
        Assert.Equal(c.Peer, before.Peer);
        PeerConnection after = default;
        Channel fresh = null;
        kit.ServerStarted += server => { server.Joined += h => after = h; fresh = server.Open(Source, 1, _ => { }); };
        kit.RestartServer();
        for (int i = 0; i < 6; i++) kit.Step();
        Assert.Equal(before.Peer, after.Peer);
        Assert.Equal(before.Generation, after.Generation);
        Assert.False(before == after);
        Assert.True(before != after);
        Assert.Equal(SendResult.NotConnected, fresh.ToPeer(before, One));
        Assert.Equal(SendResult.Sent, fresh.ToPeer(after, One));
    }

    [Theory]
    [InlineData(4)] // stamped application message
    [InlineData(7)] // membership announcement
    [InlineData(8)] // departure
    public void DelayedFramesFromAnOlderGenerationCannotReplaceTheCurrentSender(byte kind)
    {
        var kit = new NetKit(2);
        var a = kit.Clients[0]; var b = kit.Clients[1];
        var observed = new List<PeerConnection>();
        b.Joined += observed.Add;
        for (int i = 0; i < 5; i++) kit.Step();
        var seen = new List<ChannelMessage>();
        kit.Server.Open(Source, 1, _ => { });
        var ca = a.Open(Source, 1, _ => { });
        b.Open(Source, 1, seen.Add);
        ca.ToPeer(b.Peer, One);
        kit.Step(); kit.Step();
        Assert.Equal(observed.Single(h => h.Peer == a.Peer), Assert.Single(seen).Connection);
        kit.Disconnect(a);
        kit.Step();
        byte[] stale = kit.Trace.Where(t => t.Kind == "send" && t.From == kit.Server.Peer && t.To == b.Peer)
            .Select(t => Convert.FromBase64String(t.Data)).First(f => f[0] == kind);
        kit.Connect(a);
        for (int i = 0; i < 5; i++) kit.Step();
        kit.Transmit(kit.Server, b.Peer, stale);
        kit.Step();
        ca.ToPeer(b.Peer, One);
        kit.Step(); kit.Step();
        Assert.Equal(2, seen.Count);
        Assert.Equal(observed.Last(h => h.Peer == a.Peer), seen.Last().Connection);
        Assert.NotEqual(seen.First().Connection, seen.Last().Connection);
    }

    [Fact]
    public void DirectAndSelfDeliveriesCarryUsableSenderHandles()
    {
        var kit = Ready();
        var c = kit.Clients[0];
        var atServer = new List<ChannelMessage>();
        var atClient = new List<ChannelMessage>();
        var server = kit.Server.Open(Source, 1, atServer.Add);
        var client = c.Open(Source, 1, atClient.Add);
        server.ToServer(One);
        client.ToServer(One);
        kit.Step();
        foreach (var m in atServer)
        {
            Assert.Equal(m.Sender, m.Connection.Peer);
            Assert.Equal(m.FromServer ? SendResult.Queued : SendResult.Sent, server.ToPeer(m.Connection, One));
        }
        kit.Step();
        Assert.Equal(kit.Server.Peer, Assert.Single(atClient).Connection.Peer);
        Assert.Equal(SendResult.Sent, client.ToPeer(atClient[0].Connection, One));
        client.ToPeer(c.Peer, One);
        kit.Step(); kit.Step();
        Assert.Equal(c.Peer, atClient.Last().Connection.Peer);
        Assert.Equal(SendResult.Sent, client.ToPeer(atClient.Last().Connection, One));
    }

    [Fact]
    public void UpdateFromAHandlerCannotReenterDelivery()
    {
        var kit = Ready(0);
        var order = new List<string>();
        var channel = kit.Server.Open(Source, 1, _ =>
        {
            order.Add("enter");
            kit.Server.Protocol.Update();
            order.Add("leave");
        });
        channel.ToServer(One); channel.ToServer(One);
        kit.Step();
        Assert.Equal(new[] { "enter", "leave", "enter", "leave" }, order);
    }

    [Fact]
    public void MismatchLogsOncePerConnection()
    {
        var kit = new NetKit(1, options: new NetKitOptions { ClientVersions = new[] { 99 } });
        kit.Link(kit.Clients[0], kit.Server).Duplicate = 1;
        for (int i = 0; i < 5; i++) kit.Step();
        Assert.Single(kit.Trace, t => t.Kind == "warning" && t.Data.Contains("announced protocol 99"));
    }

    [Fact]
    public void QueueLeavesTheWorldSyncMinimumEvenBeforeWorldSyncRuns()
    {
        var kit = Ready(2);
        var c = kit.Clients[0]; var b = kit.Clients[1];
        var seen = new List<ChannelMessage>();
        var server = kit.Server.Open(Source, 1, _ => { });
        var send = c.Open(Source, 1, _ => { });
        b.Open(Source, 1, seen.Add);
        var link = kit.Link(kit.Server, b);
        server.ToPeer(b.Peer, One);
        int size = Convert.FromBase64String(kit.Trace.Last().Data).Length;
        link.QueuedBytes = 8128 - size;
        Assert.Equal(SendResult.Sent, server.ToPeer(b.Peer, One));
        Assert.Equal(0, kit.Server.QueueRefusals);
        link.QueuedBytes++;
        Assert.Equal(SendResult.RateLimited, server.ToPeer(b.Peer, One));
        Assert.Equal(1, kit.Server.QueueRefusals);
        link.QueuedBytes = 8192;
        send.ToPeer(b.Peer, One);
        kit.Step(); kit.Step();
        Assert.Equal(1, kit.Server.RelayDrops);
        Assert.Equal(1, kit.Server.QueueRefusals);
    }

    [Fact]
    public void NewSendersFirstRelayPassesButLaterOnesRespectOutstandingDestinationBytes()
    {
        var kit = Ready(2);
        var target = kit.Clients[0]; var later = kit.Clients[1];
        kit.Disconnect(later);
        var seen = new List<ChannelMessage>();
        kit.Server.Open(Source, 7000, _ => { });
        var loop = target.Open(Source, 7000, seen.Add);
        for (int i = 0; i < 2; i++) loop.ToPeer(target.Peer, new byte[6000]);
        kit.Step(); kit.Step();
        Assert.Equal(2, seen.Count);
        kit.Connect(later);
        for (int i = 0; i < 4; i++) kit.Step();
        // 12,080 of the destination's 16,384 bytes are spent: the newcomer's first frame passes, its second would pass
        // its own share (8,192) but not the destination's remaining total.
        var channel = later.Open(Source, 7000, _ => { });
        channel.ToPeer(target.Peer, new byte[3000]);
        channel.ToPeer(target.Peer, new byte[3000]);
        kit.Step(); kit.Step();
        Assert.Equal(3, seen.Count);
        Assert.Equal(later.Peer, seen.Last().Sender);
        Assert.Equal(1, kit.Server.RelayDrops);
    }
}
