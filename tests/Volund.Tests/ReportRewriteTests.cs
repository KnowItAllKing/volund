using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using Volund.Check;
using Volund.Checking;
using Volund.Control;
using Volund.Net;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Tests
{
    [Collection(SerialState.Name)]
    public class ReportRewriteTests
    {
        private static (SelfCheck check, string path) Run()
        {
            Catalog catalog = FixtureDependencies.Catalog();
            ServiceStates.Reset(catalog.Services.Select(s => s.Id));
            string path = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"), "volund-selfcheck.json");
            var check = new SelfCheck(catalog, _ => { }, _ => { }) { ReportPath = path };
            Assembly game = Fixture.LoadGame();
            check.Run(new ReflectionView(new[] { game }), new GameIdentity { Version = "test" });
            return (check, path);
        }

        private static PeerChannelCounters Refusals(long n) => new(0, 0, 0, n, 0, 0, 0, 0);

        private static JsonElement Read(string path) => JsonDocument.Parse(File.ReadAllText(path)).RootElement;

        [Fact]
        public void CounterChangesAloneRewriteAtMostOnceAMinuteAndAtShutdown()
        {
            var (check, path) = Run();
            int writes = check.Writes;
            void Expect(int added, long refusals)
            {
                Assert.Equal(writes + added, check.Writes);
                Assert.Equal(refusals, Read(path).GetProperty("peerQueueRefusals").GetInt64());
            }
            check.PeerCounters(Refusals(1), 0, final: false);
            Expect(1, 1);
            check.PeerCounters(Refusals(2), 10, final: false);
            check.PeerCounters(Refusals(3), 59.9, final: false);
            Expect(1, 1);
            check.PeerCounters(Refusals(3), SelfCheck.CounterWriteSeconds, final: false);
            Expect(2, 3);
            check.PeerCounters(Refusals(3), 500, final: false);
            Expect(2, 3);
            check.PeerCounters(Refusals(4), 500, final: false);
            Expect(3, 4);
            check.PeerCounters(Refusals(5), 501, final: false);
            Expect(3, 4);
            check.PeerCounters(Refusals(5), 502, final: true);
            Expect(4, 5);
            check.PeerCounters(Refusals(5), 503, final: true);
            Expect(4, 5);
        }

        [Fact]
        public void AStatusChangeWritesAtOnceAndCarriesTheLatestCounters()
        {
            var (check, path) = Run();
            check.WriteStatusChanges();
            check.PeerCounters(Refusals(1), 0, final: false);
            check.PeerCounters(Refusals(2), 1, final: false);
            int writes = check.Writes;
            Assert.Equal(1, Read(path).GetProperty("peerQueueRefusals").GetInt64());

            ServiceStates.Fault(FixtureServices.Walk.Id, "testing", new InvalidOperationException("boom"));
            check.WriteStatusChanges();
            Assert.Equal(writes + 1, check.Writes);
            var root = Read(path);
            Assert.Equal(2, root.GetProperty("peerQueueRefusals").GetInt64());
            var walk = root.GetProperty("services").EnumerateArray().Single(s => s.GetProperty("id").GetString() == FixtureServices.Walk.Id);
            Assert.Equal("disabled", walk.GetProperty("state").GetString());
            check.WriteStatusChanges();
            Assert.Equal(writes + 1, check.Writes);
        }

        [Theory]
        [InlineData(false, "disabled")]
        [InlineData(true, "degraded")]
        public void AnyWriteHoldsTheStateOfItsMomentAndItsVerdict(bool part, string state)
        {
            var (check, path) = Run();
            string Verdict() => Read(path).GetProperty("verdict").GetString();
            Assert.Equal("ok", Verdict());
            var fault = new InvalidOperationException("boom");
            if (part) ServiceStates.Degrade(FixtureServices.Walk.Id, "walk.part", "testing", fault);
            else ServiceStates.Fault(FixtureServices.Walk.Id, "testing", fault);
            check.PeerCounters(Refusals(1), 0, final: false);
            var walk = Read(path).GetProperty("services").EnumerateArray().Single(s => s.GetProperty("id").GetString() == FixtureServices.Walk.Id);
            Assert.Equal(state, walk.GetProperty("state").GetString());
            Assert.Equal("degraded", Verdict());
            Assert.Contains($"walk {state}", check.Report.SummaryLine());

            int writes = check.Writes;
            check.WriteStatusChanges();
            Assert.Equal(writes, check.Writes);
        }

        [Fact]
        public void TheOfflineVerdictReadsOnlyTheEntries()
        {
            var report = new CheckReport { Mode = "offline", Services = { new ServiceStatus("walk", ServiceState.Degraded, null, "") } };
            Assert.Equal("ok", JsonDocument.Parse(report.ToJson()).RootElement.GetProperty("verdict").GetString());
        }

        [Fact]
        public void ATestOutageIsNeverWritten()
        {
            var (check, path) = Run();
            check.WriteStatusChanges();
            int writes = check.Writes;
            string before = File.ReadAllText(path);
            var outage = ServiceStates.Inject(FixtureServices.Walk.Id, "report test");
            check.WriteStatusChanges();
            ServiceStates.RestoreInjected(FixtureServices.Walk.Id, outage);
            check.WriteStatusChanges();
            Assert.Equal(writes, check.Writes);
            Assert.Equal(before, File.ReadAllText(path));
        }

        [Fact]
        public void TheReportSplitsKeptCountersBetweenLibraryRepliesAndChannels()
        {
            var (check, path) = Run();
            check.PeerCounters(new PeerChannelCounters(0, 0, 0, 0, libraryKeptSent: 3, libraryKeptDrops: 2, channelKeptSent: 4, channelKeptDrops: 3), 0, final: false);
            string line = check.Report.SummaryLine();
            Assert.Contains("peerKeptDrops 5 (library 2, channels 3)", line);
            Assert.Contains("peerKeptSent 7 (library 3, channels 4)", line);
            var root = Read(path);
            Assert.Equal((5, 2, 3), (root.GetProperty("peerKeptDrops").GetInt64(), root.GetProperty("peerKeptDropsLibrary").GetInt64(),
                root.GetProperty("peerKeptDropsChannels").GetInt64()));
            Assert.Equal((7, 3, 4), (root.GetProperty("peerKeptSent").GetInt64(), root.GetProperty("peerKeptSentLibrary").GetInt64(),
                root.GetProperty("peerKeptSentChannels").GetInt64()));
        }

        private sealed class FullQueue : IPeerTransport
        {
            public double Now { get; set; }
            public bool Available => true;
            public int Sent;
            public int Queue { get; set; } = 10240;
            public bool Transmit(long peer, byte[] frame) { Sent++; return true; }
            public bool Admin(long peer) => false;
            public bool HostAdmin() => true;
            public int QueuedBytes(long peer) => Queue;
            public void Warn(string error) { }
        }

        private static PeerProtocol ReadyServer(FullQueue transport)
        {
            var protocol = new PeerProtocol(transport, new CallbackGuard(_ => { })) { Local = 1, Server = 1 };
            protocol.Connect(2);
            var hello = new byte[9];
            BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(1), PeerProtocol.Version);
            protocol.Receive(2, hello);
            return protocol;
        }

        [Fact]
        public void TheLiveSnapshotMatchesTheReport()
        {
            var (check, path) = Run();
            var transport = new FullQueue();
            var protocol = ReadyServer(transport);
            using var plain = protocol.Open(new Source("mod.example", "plain"), 64, _ => { });
            using var kept = protocol.Open(new Source("mod.example", "kept"), 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
            var c = protocol.Connection(2);
            Assert.Equal(SendResult.RateLimited, plain.ToPeer(c, new byte[] { 1 }));
            Assert.Equal(SendResult.Queued, kept.ToPeer(c, new byte[] { 2 }, 0.5));
            Assert.Equal(SendResult.Queued, kept.ToPeer(c, new byte[] { 3 }, 5));
            Assert.Equal(SendResult.Queued, plain.ToPeerKept(c, new byte[] { 4 }, 0.5));
            Assert.Equal(SendResult.Queued, plain.ToPeerKept(c, new byte[] { 5 }, 5));
            for (int i = 0; i < 1001; i++) protocol.Send(plain, 1, new byte[] { 6 });
            transport.Now = 1;
            transport.Queue = 0;
            protocol.Update();
            var snapshot = protocol.Counters;
            Assert.Equal((1L, 1L, 1L, 1L, 1L), (snapshot.QueueRefusals, snapshot.LibraryKeptSent, snapshot.LibraryKeptDrops, snapshot.ChannelKeptSent, snapshot.ChannelKeptDrops));
            Assert.True(snapshot.RateDrops > 0);
            check.PeerCounters(snapshot, 0, final: true);
            var root = Read(path);
            long Field(string name) => root.GetProperty(name).GetInt64();
            Assert.Equal(snapshot.RateDrops, Field("peerRateDrops"));
            Assert.Equal(snapshot.RelayDrops, Field("peerRelayDrops"));
            Assert.Equal(snapshot.WarningsSuppressed, Field("peerWarningsSuppressed"));
            Assert.Equal(snapshot.QueueRefusals, Field("peerQueueRefusals"));
            Assert.Equal(snapshot.KeptSent, Field("peerKeptSent"));
            Assert.Equal(snapshot.KeptDrops, Field("peerKeptDrops"));
            Assert.Equal(snapshot.LibraryKeptSent, Field("peerKeptSentLibrary"));
            Assert.Equal(snapshot.ChannelKeptSent, Field("peerKeptSentChannels"));
            Assert.Equal(snapshot.LibraryKeptDrops, Field("peerKeptDropsLibrary"));
            Assert.Equal(snapshot.ChannelKeptDrops, Field("peerKeptDropsChannels"));
            int writes = check.Writes;
            check.PeerCounters(protocol.Counters, 1, final: true);
            Assert.Equal(writes, check.Writes);
        }

        [Fact]
        public void AFaultInTheSyncFlushDegradesOnlyThePeerChannelAndNamesTheFlush()
        {
            ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
            try
            {
                ServiceStates.Publish(ServiceCatalog.All.Select(s => new ServiceStatus(s.Id, ServiceState.Available, null, s.Id + ": available")).ToArray());
                var transport = new FullQueue();
                var protocol = ReadyServer(transport);
                using var channel = protocol.Open(new Source("mod.example", "kept"), 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
                Assert.Equal(SendResult.Queued, channel.ToPeer(protocol.Connection(2), new byte[] { 1 }));

                var flush = new ObjectSyncFlush(ServiceGate.Degrader(ServiceNames.PeerChannel, NetDependencies.ObjectSync.Id));
                int faults = ServiceStates.FaultCount;
                flush.Before<object>(protocol, _ => throw new InvalidOperationException("peer field moved"), null);
                Assert.True(flush.Off);
                Assert.Equal(faults + 1, ServiceStates.FaultCount);
                ServiceStatus channelStatus = Api.GetStatus(ServiceNames.PeerChannel);
                Assert.Equal(ServiceState.Degraded, channelStatus.State);
                Assert.True(channelStatus.IsUsable);
                DependencyFailure failure = Assert.Single(channelStatus.Failures);
                Assert.Equal(("net.object-sync", false, "faulted"), (failure.EntryId, failure.Required, failure.Outcome));
                Assert.Contains(ObjectSyncFlush.What, failure.Detail);
                Assert.All(ServiceCatalog.All, s => Assert.True(Api.IsUsable(s.Id), s.Id));
                Assert.Equal(1, protocol.KeptCount);
            }
            finally { ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id)); }
        }
    }
}
