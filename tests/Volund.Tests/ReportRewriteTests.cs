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
    /// <summary>When the self-check report is rewritten at runtime, and the peer channel's counters in it.</summary>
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

        private static PeerCounters Refusals(long n) => new(0, 0, 0, n, 0, 0);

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
            // Nothing new: no write, however late.
            check.PeerCounters(Refusals(3), 500, final: false);
            Expect(2, 3);
            check.PeerCounters(Refusals(4), 500, final: false);
            Expect(3, 4);
            check.PeerCounters(Refusals(5), 501, final: false);
            Expect(3, 4);
            // Shutdown writes what is not yet written, once.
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
            // Written once; the counters' minute is not reset by it either way.
            check.WriteStatusChanges();
            Assert.Equal(writes + 1, check.Writes);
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
            check.PeerCounters(new PeerCounters(0, 0, 0, 0, keptDrops: 5, keptSent: 7, libraryKeptDrops: 2, libraryKeptSent: 3), 0, final: false);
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
            public double Now => 0;
            public bool Available => true;
            public int Sent;
            public bool Transmit(long peer, byte[] frame) { Sent++; return true; }
            public bool Admin(long peer) => false;
            public bool HostAdmin() => true;
            public int QueuedBytes(long peer) => 10240;
            public void Warn(string error) { }
        }

        [Fact]
        public void AFaultInTheSyncFlushDegradesOnlyThePeerChannelAndNamesTheFlush()
        {
            ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
            try
            {
                ServiceStates.Publish(ServiceCatalog.All.Select(s => new ServiceStatus(s.Id, ServiceState.Available, null, s.Id + ": available")).ToArray());
                var transport = new FullQueue();
                var protocol = new PeerProtocol(transport, new CallbackGuard(_ => { })) { Local = 1, Server = 1 };
                protocol.Connect(2);
                var hello = new byte[9];
                BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(1), PeerProtocol.Version);
                protocol.Receive(2, hello);
                using var channel = protocol.Open(new Source("mod.example", "kept"), 64, _ => { }, new ChannelOptions { KeepSeconds = 5 });
                Assert.Equal(SendResult.Queued, channel.ToPeer(protocol.Connection(2), new byte[] { 1 }));

                // The reporter the game's hook uses (PeerNetwork.SyncFlush).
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
                // Every service is still usable; the per-frame flush still sends the frame when room returns.
                Assert.All(ServiceCatalog.All, s => Assert.True(Api.IsUsable(s.Id), s.Id));
                Assert.Equal(1, protocol.KeptCount);
            }
            finally { ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id)); }
        }
    }
}
