using Volund.Checking;
using Volund.Registry;

namespace Volund.Tests
{
    [Collection(SerialState.Name)]
    public class TestOutageTests : IDisposable
    {
        private static readonly Source Owner = new Source("example.tests", "fallback");
        private readonly List<string> lines = new List<string>();
        private readonly List<ServiceStatus> heard = new List<ServiceStatus>();
        private readonly Action<ServiceStatus> listen;

        public TestOutageTests()
        {
            ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
            ServiceStates.Publish(ServiceCatalog.All.Select(s => new ServiceStatus(s.Id, ServiceState.Available, null, s.Id + ": available.")).ToArray());
            ServiceStates.Warn = lines.Add;
            listen = heard.Add;
            Api.StatusChanged += listen;
            TestOutages.Start(new[] { "valheim.exe", TestOutages.Argument }, headless: false);
        }

        public void Dispose()
        {
            Api.StatusChanged -= listen;
            ServiceStates.Warn = null;
            TestOutages.Start(Array.Empty<string>(), headless: false);
            ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
        }

        private static (string, ServiceState)[] Snapshot() =>
            ServiceCatalog.All.Select(s => (s.Id, Api.GetState(s.Id))).ToArray();

        [Fact]
        public void WithoutTheArgumentEveryCallThrowsAndChangesNothing()
        {
            TestOutages.Start(new[] { "valheim.exe", "--other" }, headless: false);
            Assert.False(TestOutages.Enabled);
            var before = Snapshot();
            Assert.Throws<InvalidOperationException>(() => TestOutages.Inject(Owner, ServiceNames.PeerChannel, "probe"));
            Assert.Throws<InvalidOperationException>(() => TestOutages.Deliver());
            ServiceStates.Deliver();
            Assert.Equal(before, Snapshot());
            Assert.Equal(ServiceState.Available, ServiceStates.GetOwn(ServiceNames.PeerChannel).State);
            Assert.Empty(heard);
            Assert.Empty(lines);
        }

        [Fact]
        public void RefusedOnAHeadlessProcessInsideACallbackAndForUnknownServices()
        {
            TestOutages.Start(new[] { TestOutages.Argument }, headless: true);
            Assert.False(TestOutages.Enabled);
            Assert.Throws<InvalidOperationException>(() => TestOutages.Inject(Owner, ServiceNames.PeerChannel, "probe"));
            TestOutages.Start(new[] { TestOutages.Argument }, headless: false);
            Assert.Throws<ArgumentException>(() => TestOutages.Inject(Owner, "not-a-service", "probe"));
            Assert.Throws<ArgumentException>(() => TestOutages.Inject(default, ServiceNames.Wind, "probe"));
            Assert.True(Api.IsUsable(ServiceNames.Wind));
            Exception insideCallback = null;
            Action<ServiceStatus> inner = _ =>
            {
                try { TestOutages.Inject(Owner, ServiceNames.Health, "inside"); }
                catch (Exception e) { insideCallback = e; }
            };
            Api.StatusChanged += inner;
            try
            {
                using (TestOutages.Inject(Owner, ServiceNames.Wind, "outer")) TestOutages.Deliver();
            }
            finally { Api.StatusChanged -= inner; }
            Assert.IsType<InvalidOperationException>(insideCallback);
            Assert.True(Api.IsUsable(ServiceNames.Health));
            var other = new Thread(() =>
            {
                try { TestOutages.Inject(Owner, ServiceNames.Health, "thread"); }
                catch (Exception e) { insideCallback = e; }
            });
            insideCallback = null;
            other.Start(); other.Join();
            Assert.IsType<InvalidOperationException>(insideCallback);
        }

        // The injection follows the service links and notifies exactly as a genuine fault does.
        [Fact]
        public void AnInjectionChangesAndNotifiesExactlyLikeAGenuineFault()
        {
            var entry = Catalog.Main.Entries.First(e => e.Id == "net.package-bytes");
            ServiceStates.Fault(ServiceNames.PeerChannel, "sending frame", new DependencyUnavailableException(entry, "test."));
            Assert.Empty(heard);
            ServiceStates.Deliver();
            var genuine = heard.Select(s => (s.Service, s.State)).ToArray();
            var genuineStates = Snapshot();
            Assert.Contains((ServiceNames.OwnerRequests, ServiceState.Disabled), genuine);

            ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
            ServiceStates.Publish(ServiceCatalog.All.Select(s => new ServiceStatus(s.Id, ServiceState.Available, null, s.Id + ": available.")).ToArray());
            heard.Clear(); lines.Clear();
            var outage = TestOutages.Inject(Owner, ServiceNames.PeerChannel, "fallback run");
            Assert.Empty(heard);
            Assert.False(Api.IsUsable(ServiceNames.PeerChannel));
            Assert.False(ServiceStates.GetOwn(ServiceNames.PeerChannel).IsUsable);
            Assert.Contains("injected test outage", Api.GetStatus(ServiceNames.PeerChannel).Summary);
            Assert.Contains("fallback run", Api.GetStatus(ServiceNames.PeerChannel).Failures.Single(f => f.EntryId == "test-outage").Detail);
            TestOutages.Deliver();
            Assert.Equal(genuine, heard.Select(s => (s.Service, s.State)).ToArray());
            Assert.Equal(genuineStates, Snapshot());
            foreach (string dependent in new[] { ServiceNames.OwnerRequests, ServiceNames.ServerRecords, ServiceNames.BodyHolds })
                Assert.Contains(Api.GetStatus(dependent).Failures, f => f.EntryId == ServiceNames.PeerChannel && f.Required);
            Assert.Equal(ServiceState.Degraded, Api.GetState(ServiceNames.DamageCredit));
            Assert.Single(lines, l => l.Contains("peer-channel disabled by an injected test outage (fallback run, by example.tests)"));

            heard.Clear();
            outage.Dispose();
            outage.Dispose();
            TestOutages.Deliver();
            Assert.All(ServiceCatalog.All, s => Assert.Equal(ServiceState.Available, Api.GetState(s.Id)));
            Assert.Equal(genuine.Select(g => g.Item1).OrderBy(x => x), heard.Select(s => s.Service).OrderBy(x => x));
            Assert.Single(lines, l => l.Contains("test outage of peer-channel (fallback run, by example.tests) ended; its earlier status returns"));
        }

        [Fact]
        public void AGenuineFaultDuringAnInjectionStays()
        {
            var outage = TestOutages.Inject(Owner, ServiceNames.Wind, "probe");
            ServiceStates.Fault(ServiceNames.Wind, "stepping", new InvalidOperationException("real"));
            outage.Dispose();
            TestOutages.Deliver();
            var status = Api.GetStatus(ServiceNames.Wind);
            Assert.Equal(ServiceState.Disabled, status.State);
            Assert.Contains(status.Failures, f => f.Outcome == "faulted" && f.Detail.Contains("real"));
            Assert.Single(lines, l => l.Contains("wind (probe, by example.tests) ended; a later status stays"));
        }

        [Fact]
        public void AnInjectionOverAGenuineFaultRestoresTheFaultNotTheService()
        {
            ServiceStates.Fault(ServiceNames.Wind, "stepping", new InvalidOperationException("real"));
            var faulted = ServiceStates.GetOwn(ServiceNames.Wind);
            using (TestOutages.Inject(Owner, ServiceNames.Wind, "probe"))
                Assert.Contains(ServiceStates.GetOwn(ServiceNames.Wind).Failures, f => f.EntryId == "test-outage");
            TestOutages.Deliver();
            Assert.Same(faulted, ServiceStates.GetOwn(ServiceNames.Wind));
            Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Wind));
        }
    }
}
