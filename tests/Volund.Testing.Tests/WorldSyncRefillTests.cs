using Volund.Contracts;
using Volund.Net;
using Volund.Testing;
using Xunit.Abstractions;

namespace Volund.Tests;

// The game-mode world-sync refill (NetKitOptions.SyncRefill = Game, the default). Game lines are cited in NetKit.cs.
public class WorldSyncRefillTests
{
    private static readonly Source Probe = new("mod.example", "probe");
    private static readonly Source RecordSource = new("example.refill", "records");
    private readonly ITestOutputHelper output;

    public WorldSyncRefillTests(ITestOutputHelper output) => this.output = output;

    private static NetKit Ready(NetKitOptions options = null)
    {
        var kit = new NetKit(1, options: options);
        for (int i = 0; i < 4; i++) kit.Step();
        kit.Step(1.01f);
        Assert.Single(kit.Server.Ready);
        return kit;
    }

    [Theory]
    // SendZDOToPeers2: a cycle is the check frames plus the frames until the timer, reset when the first peer becomes
    // due, passes 0.05 s. At 50 fps that is max(3, N + 1) frames per cycle.
    [InlineData(0, 3)]
    [InlineData(2, 3)]
    [InlineData(4, 5)]
    [InlineData(10, 11)]
    public void EachPeerIsCheckedOncePerSendCycle(int peers, int framesPerCycle)
    {
        var kit = Ready(new NetKitOptions { SyncPeers = peers, RoundTripSeconds = 100 });
        var link = kit.Link(kit.Server, kit.Clients[0]);
        // A long round trip keeps every byte unacknowledged, so the checks find the queue full and send nothing.
        link.QueuedBytes = 9000;
        link.StartSyncRefill(100000);
        long start = link.SyncChecks;
        const int frames = 330;
        for (int i = 0; i < frames; i++) kit.Step(0.02f);
        Assert.InRange(link.SyncChecks - start, frames / framesPerCycle - 1, frames / framesPerCycle + 1);
    }

    [Fact]
    public void CheckAboveThresholdSendsNothingAndAtThresholdOverrunsByOneObject()
    {
        var kit = Ready(new NetKitOptions { RoundTripSeconds = 10, RoundTripJitterSeconds = 0 });
        var link = kit.Link(kit.Server, kit.Clients[0]);
        link.QueuedBytes = KitLink.SyncRefillThreshold + 1;
        link.StartSyncRefill(100000);
        for (int i = 0; i < 25; i++) kit.Step(0.02f);
        // Eight checks found 8,193 bytes, 2,047 bytes of room: no package, no backlog spent.
        Assert.True(link.SyncChecks >= 7);
        Assert.Equal(0, link.SyncPackages);
        Assert.Equal(100000, link.SyncBacklogBytes);
        Assert.Equal(KitLink.SyncRefillThreshold + 1, link.QueuedBytes);

        link.QueuedBytes = KitLink.SyncRefillThreshold;
        Assert.True(kit.RunUntil(() => link.SyncPackages == 1, 0.1f));
        // 2,048 bytes of room: the package writes 300-byte objects while it is at most 2,048 bytes, so seven objects
        // (4 + 7 x 300 = 2,104), then 12 bytes of terminator and 8 of RPC header.
        Assert.Equal(100000 - 7 * 300, link.SyncBacklogBytes);
        Assert.Equal(KitLink.SyncRefillThreshold + 4 + 7 * 300 + 12 + 8, link.QueuedBytes);
        Assert.InRange(link.QueuedBytes, KitLink.SyncRefillTarget + 1, KitLink.SyncRefillTarget + 300 + 24);
        for (int i = 0; i < 25; i++) kit.Step(0.02f);
        Assert.Equal(1, link.SyncPackages);
    }

    [Fact]
    public void BytesLeaveOnlyWhenAcknowledged()
    {
        var kit = Ready(new NetKitOptions { RoundTripSeconds = 0.2, RoundTripJitterSeconds = 0 });
        var link = kit.Link(kit.Server, kit.Clients[0]);
        link.DrainBytesPerSecond = 153600;
        link.QueuedBytes = 6000;
        // 6,000 bytes take 39 ms to send at 153,600 B/s; none is acknowledged before 0.2 s after its packet left.
        for (int i = 0; i < 10; i++) kit.Step(0.02f);
        Assert.Equal(6000, link.QueuedBytes);
        kit.Step(0.02f);
        Assert.Equal(6000 - 2 * 1200, link.QueuedBytes);
        kit.Step(0.02f);
        Assert.Equal(0, link.QueuedBytes);

        // With no round trip the send rate alone paces the queue: 15,360 bytes leave in 0.1 s.
        var fast = Ready(new NetKitOptions { RoundTripSeconds = 0, RoundTripJitterSeconds = 0 });
        var socket = fast.Link(fast.Server, fast.Clients[0]);
        socket.DrainBytesPerSecond = 153600;
        socket.QueuedBytes = 15360;
        for (int i = 0; i < 2; i++) fast.Step(0.02f);
        Assert.InRange(socket.QueuedBytes, 15360 - 6144, 15360 - 6144 + 1200);
        for (int i = 0; i < 4; i++) fast.Step(0.02f);
        Assert.Equal(0, socket.QueuedBytes);
    }

    [Fact]
    public void QueueDipsBelowTheLibraryCapBetweenChecks()
    {
        int Dips(SyncRefillMode mode, out int samples)
        {
            var kit = new NetKit(1, options: new NetKitOptions { JoinSyncBytes = 200000, SyncRefill = mode });
            var link = kit.Link(kit.Server, kit.Clients[0]);
            int dips = 0;
            samples = 0;
            while (link.SyncBacklogBytes > 0)
            {
                kit.Step(0.02f);
                if (link.SyncBacklogBytes == 0) break;
                samples++;
                if (link.QueuedBytes <= PeerProtocol.QueueLimit - 200) dips++;
            }
            return dips;
        }
        int game = Dips(SyncRefillMode.Game, out int gameSamples);
        int harsh = Dips(SyncRefillMode.Instant, out _);
        output.WriteLine($"game: {game} of {gameSamples} library updates found room for a 200-byte frame");
        // The game's check runs once per cycle, so the library sees the queue between checks with room to send.
        Assert.True(game >= gameSamples / 10, $"{game} of {gameSamples}");
        Assert.Equal(0, harsh);
    }

    internal sealed class JoinProbe
    {
        public double SyncSeconds;
        public readonly List<double> ReplyWaits = new(), LatchWaits = new();
        public int Unanswered, LatchUnanswered;
        public double FirstReply => ReplyWaits.Count == 0 ? double.NaN : ReplyWaits[0];
        public double MaxReply => ReplyWaits.Count == 0 ? double.NaN : ReplyWaits.Max();
        public double MaxLatch => LatchWaits.Count == 0 ? double.NaN : LatchWaits.Max();
        public static double Median(List<double> v) => v.Count == 0 ? double.NaN : v.OrderBy(x => x).ElementAt(v.Count / 2);
        public override string ToString() => FormattableString.Invariant(
            $"sync {SyncSeconds:F1} s; reply first {FirstReply:F2} median {Median(ReplyWaits):F2} max {MaxReply:F2} ({ReplyWaits.Count} answered, {Unanswered} not); latch median {Median(LatchWaits):F2} max {MaxLatch:F2} ({LatchWaits.Count} answered, {LatchUnanswered} not)");
    }

    // A client joins; from its first ready update it sends a request every 0.5 s until the sync ends. The server answers
    // each on a kept channel (KeepSeconds 30), and the client asks for a latch at the same times. Times are the wait
    // from the request to the answer's arrival on the client.
    internal static JoinProbe MeasureJoin(NetKitOptions options, float frame = 0.02f, Action<NetKit> setup = null)
    {
        var kit = new NetKit(1, options: options);
        setup?.Invoke(kit);
        var client = kit.Clients[0];
        var down = kit.Link(kit.Server, client);
        kit.Link(client, kit.Server).Delay = options.RoundTripSeconds / 2;
        var probe = new JoinProbe();
        double now = 0;
        var sent = new Dictionary<byte, double>();
        Channel server = null;
        server = kit.Server.Open(Probe, 64, m => server.ToPeer(m.Connection, m.Payload), new ChannelOptions { KeepSeconds = 30 });
        using var serverChannel = server;
        using var clientChannel = client.Open(Probe, 64, m =>
        {
            if (sent.Remove(m.Payload[0], out double at)) probe.ReplyWaits.Add(now - at);
        });
        var latchOptions = new RecordOptions { ClientLatchKeys = new[] { "gate" } };
        using var serverRecords = kit.Server.Records(RecordSource, latchOptions);
        using var clientRecords = client.Records(RecordSource, latchOptions);
        int pendingLatches = 0;
        byte next = 0;
        double nextProbe = 0;
        bool syncing = true;
        while (now < 600)
        {
            kit.Step(frame);
            now += frame;
            if (syncing && down.SyncBacklogBytes == 0)
            {
                syncing = false;
                probe.SyncSeconds = now;
            }
            if (!syncing && sent.Count == 0 && pendingLatches == 0) break;
            if (!syncing || now < nextProbe || !client.Ready.Contains(kit.Server.Peer)) continue;
            nextProbe = now + 0.5;
            if (clientChannel.ToServer(new[] { ++next }) == SendResult.Sent) sent[next] = now;
            double asked = now;
            pendingLatches++;
            clientRecords.RequestLatch("gate", 60, answer =>
            {
                pendingLatches--;
                if (answer.State != LatchState.NoAnswer) probe.LatchWaits.Add(now - asked);
                else probe.LatchUnanswered++;
            });
        }
        probe.Unanswered = sent.Count;
        return probe;
    }

    // Bound for a reply or latch answer while a client joins: 1 s from the request, a fifth of the 5 s a latch query
    // waits for its answer (RecordMessages.Ask) and well under the 5 s the server keeps the answer. The wait is a round
    // trip plus the time until the queue next dips below the library's cap, which in the game's model is a few check
    // cycles; the instant mode waits for the whole sync instead (3 to 19 s at these sizes).
    internal const double ReplyBound = 1.0;

    internal static void AssertWithinBound(JoinProbe probe)
    {
        Assert.Equal(0, probe.Unanswered);
        Assert.Equal(0, probe.LatchUnanswered);
        Assert.NotEmpty(probe.ReplyWaits);
        Assert.Equal(probe.ReplyWaits.Count, probe.LatchWaits.Count);
        Assert.True(probe.MaxReply <= ReplyBound, probe.ToString());
        Assert.True(probe.MaxLatch <= ReplyBound, probe.ToString());
    }

    [Theory]
    [InlineData(100_000)]
    [InlineData(500_000)]
    [InlineData(1_000_000)]
    [InlineData(3_000_000)]
    public void KeptReplyAndLatchAnswerArriveDuringAJoin(int bytes)
    {
        var probe = MeasureJoin(new NetKitOptions { JoinSyncBytes = bytes });
        output.WriteLine($"{bytes} B: {probe}");
        AssertWithinBound(probe);
    }

    [Theory]
    // The library retries kept frames on every update (PeerProtocol.Update -> FlushKept, once per frame from
    // VolundPlugin.Update), so with no jitter at all a reply still finds a dip unless the dips fall only in check frames.
    [InlineData(0.1, false)]
    [InlineData(0.1, true)]
    [InlineData(0.2, true)]
    [InlineData(0.3, false)]
    public void KeptReplyGetsThroughWithNoJitter(double roundTrip, bool libraryFirst)
    {
        var probe = MeasureJoin(new NetKitOptions
        {
            JoinSyncBytes = 1_000_000, RoundTripSeconds = roundTrip, RoundTripJitterSeconds = 0, LibraryUpdatesFirst = libraryFirst
        });
        output.WriteLine(probe.ToString());
        AssertWithinBound(probe);
    }

    [Fact]
    public void CheckBeforeLibraryWithRegularAcknowledgementsHoldsRepliesWithoutTheSyncFlush()
    {
        // The model's lock, with the server's flush before the object sync switched off: at a 0.2 s round trip with no
        // jitter, the check running first in the frame, the queue falls below the cap only in the frames the sync
        // checks, and the check refills it before the library's update looks. SyncFlushTests holds the fix.
        var probe = MeasureJoin(new NetKitOptions { JoinSyncBytes = 1_000_000, RoundTripSeconds = 0.2, RoundTripJitterSeconds = 0 },
            setup: kit => kit.SyncFlushOff = true);
        output.WriteLine(probe.ToString());
        Assert.True(probe.MaxReply > 10, probe.ToString());
        Assert.True(probe.LatchUnanswered > 0, probe.ToString());
    }
}
