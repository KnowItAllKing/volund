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

        [Theory]
        [InlineData("--Volund-test-outages")]
        [InlineData("--VOLUND-TEST-OUTAGES")]
        public void TheEnablingArgumentIsCaseSensitive(string flag)
        {
            TestOutages.Start(new[] { flag }, headless: false);
            Assert.False(TestOutages.Enabled);
            Assert.Throws<InvalidOperationException>(() => TestOutages.Inject(Owner, ServiceNames.Wind, "probe"));
            Assert.True(Api.IsUsable(ServiceNames.Wind));
        }

        [Theory]
        [InlineData("")]
        [InlineData(" 	")]
        public void AnOutageNeedsANonBlankReason(string reason)
        {
            Assert.Throws<ArgumentException>("reason", () => TestOutages.Inject(Owner, ServiceNames.Wind, reason));
            Assert.True(Api.IsUsable(ServiceNames.Wind));
            Assert.Empty(lines);
        }

        [Fact]
        public void ASecondOutageOnTheSameServiceThrowsWithoutChangingTheFirst()
        {
            using var outage = TestOutages.Inject(Owner, ServiceNames.Wind, "first");
            var before = Api.GetStatus(ServiceNames.Wind);
            Assert.Throws<InvalidOperationException>(() => TestOutages.Inject(Owner, ServiceNames.Wind, "second"));
            Assert.Same(before, Api.GetStatus(ServiceNames.Wind));
            TestOutages.Deliver();
            Assert.Single(heard);
            Assert.Single(lines);
            outage.Dispose();
            Assert.True(Api.IsUsable(ServiceNames.Wind));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ALogListenerCanFaultTheServiceDuringInjectionOrDisposal(bool onInject)
        {
            ServiceState observed = ServiceState.Unknown;
            void FaultInListener(string _)
            {
                ServiceStates.Warn = null;
                observed = Api.GetState(ServiceNames.Wind);
                ServiceStates.Fault(ServiceNames.Wind, "listener operation", new InvalidOperationException("real fault"));
            }

            if (onInject) ServiceStates.Warn = FaultInListener;
            var outage = TestOutages.Inject(Owner, ServiceNames.Wind, "probe");
            if (!onInject) ServiceStates.Warn = FaultInListener;
            outage.Dispose();
            Assert.Equal(onInject ? ServiceState.Disabled : ServiceState.Available, observed);
            var status = Api.GetStatus(ServiceNames.Wind);
            Assert.Equal(ServiceState.Disabled, status.State);
            Assert.Contains("real fault", Assert.Single(status.Failures).Detail);
        }

        [Fact]
        public void AProbeFailureFoundDuringAnOutageSurvivesDisposal()
        {
            var services = new[] { ServiceCatalog.Bodies, ServiceCatalog.LooseBodies, ServiceCatalog.SurfaceFootprints };
            var catalog = Catalog.Build(services, typeof(Volund.Registry.Dependencies.LocationComponents));
            var check = new SelfCheck(catalog, null, null);
            var view = new ReflectionView(Array.Empty<System.Reflection.Assembly>());
            check.Run(view, null);
            Assert.Equal(ServiceState.Available, Api.GetState(ServiceNames.Bodies));
            using var outage = TestOutages.Inject(Owner, ServiceNames.Bodies, "probe");
            check.CompleteWorldTypes(view, inspectingLocation: false);
            var active = Api.GetStatus(ServiceNames.Bodies);
            Assert.Equal(ServiceState.Disabled, active.State);
            Assert.Contains(active.Failures, f => f.Outcome == "missing");
            outage.Dispose();
            var after = Api.GetStatus(ServiceNames.Bodies);
            Assert.Equal(ServiceState.Degraded, after.State);
            Assert.Contains(after.Failures, f => f.Outcome == "missing");
            Assert.DoesNotContain(after.Failures, f => f.EntryId == "test-outage");
        }

        // The self-check report records the real check results and genuine faults, never an injected outage: not while
        // the outage is active, and so not after it ends either. The log lines stay the record of test use.
        [Fact]
        public void TheSelfCheckReportNeverRecordsATestOutage()
        {
            string path = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"), "volund-selfcheck.json");
            try
            {
                var (check, view) = BodyCheck(path);
                var outage = TestOutages.Inject(Owner, ServiceNames.Bodies, "probe");
                check.CompleteWorldTypes(view, inspectingLocation: false);
                Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Bodies));
                AssertNoOutageIn(check, path);
                Assert.Equal(ServiceState.Degraded, check.Report.Services.Single(s => s.Service == ServiceNames.Bodies).State);
                outage.Dispose();
                AssertNoOutageIn(check, path);
                Assert.Single(lines, l => l.Contains("bodies disabled by an injected test outage (probe, by example.tests)"));
                Assert.Single(lines, l => l.Contains("test outage (probe, by example.tests) for bodies ended"));
            }
            finally { Directory.Delete(Path.GetDirectoryName(path), true); }
        }

        [Fact]
        public void AGenuineFaultDuringAnOutageAppearsInTheSelfCheckReport()
        {
            string path = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"), "volund-selfcheck.json");
            try
            {
                var (check, view) = BodyCheck(path);
                using (TestOutages.Inject(Owner, ServiceNames.Bodies, "probe"))
                {
                    ServiceStates.Fault(ServiceNames.Bodies, "stepping", new InvalidOperationException("real fault"));
                    check.CompleteWorldTypes(view, inspectingLocation: false);
                }
                AssertNoOutageIn(check, path);
                var bodies = check.Report.Services.Single(s => s.Service == ServiceNames.Bodies);
                Assert.Equal(ServiceState.Disabled, bodies.State);
                Assert.Contains(bodies.Failures, f => f.Outcome == "faulted" && f.Detail.Contains("real fault"));
                Assert.Contains("real fault", File.ReadAllText(path));
            }
            finally { Directory.Delete(Path.GetDirectoryName(path), true); }
        }

        private static (SelfCheck, ReflectionView) BodyCheck(string reportPath)
        {
            var services = new[] { ServiceCatalog.Bodies, ServiceCatalog.LooseBodies, ServiceCatalog.SurfaceFootprints };
            var catalog = Catalog.Build(services, typeof(Volund.Registry.Dependencies.LocationComponents));
            var check = new SelfCheck(catalog, null, null) { ReportPath = reportPath };
            var view = new ReflectionView(Array.Empty<System.Reflection.Assembly>());
            check.Run(view, null);
            Assert.True(File.Exists(reportPath));
            return (check, view);
        }

        private static void AssertNoOutageIn(SelfCheck check, string reportPath)
        {
            Assert.All(check.Report.Services, s => Assert.DoesNotContain(s.Failures, f => f.EntryId == "test-outage"));
            string json = File.ReadAllText(reportPath);
            Assert.DoesNotContain("test-outage", json);
            Assert.DoesNotContain("injected", json);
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
            Assert.Single(lines, l => l.Contains("test outage (fallback run, by example.tests) for peer-channel ended"));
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
            Assert.Single(lines, l => l.Contains("test outage (probe, by example.tests) for wind ended"));
        }

        // Every state change is in effect before its log line is written, for genuine faults and degradations as for outages.
        [Fact]
        public void AGenuineFaultIsAlreadyInEffectWhenItsLogLineIsWritten()
        {
            ServiceState observed = ServiceState.Unknown;
            ServiceStates.Warn = _ => observed = Api.GetState(ServiceNames.Wind);
            ServiceStates.Fault(ServiceNames.Wind, "stepping", new InvalidOperationException("real"));
            Assert.Equal(ServiceState.Disabled, observed);
        }

        [Fact]
        public void ADegradationIsAlreadyInEffectWhenItsLogLineIsWritten()
        {
            ServiceState observed = ServiceState.Unknown;
            ServiceStates.Warn = _ => observed = Api.GetState(ServiceNames.Health);
            ServiceStates.Degrade(ServiceNames.Health, "health.floor", "selecting floors", new InvalidOperationException("real"));
            Assert.Equal(ServiceState.Degraded, observed);
        }

        // A degradation adds its failure but never lowers a worse state found by the check.
        [Fact]
        public void ADegradationOverADisabledCheckKeepsTheServiceDisabled()
        {
            ServiceStates.Publish(new[] { new ServiceStatus(ServiceNames.Health, ServiceState.Disabled,
                new[] { new DependencyFailure("x.required", true, "a", "b", "probe", "missing", null) }, "health: disabled.") });
            ServiceStates.Degrade(ServiceNames.Health, "health.floor", "selecting floors", new InvalidOperationException("real"));
            var status = Api.GetStatus(ServiceNames.Health);
            Assert.Equal(ServiceState.Disabled, status.State);
            Assert.Contains(status.Failures, f => f.EntryId == "health.floor");
            Assert.Contains(status.Failures, f => f.EntryId == "x.required");
        }

        [Fact]
        public void AnInjectionOverAGenuineFaultRestoresTheFaultNotTheService()
        {
            ServiceStates.Fault(ServiceNames.Wind, "stepping", new InvalidOperationException("real"));
            var faulted = ServiceStates.GetOwn(ServiceNames.Wind);
            using (TestOutages.Inject(Owner, ServiceNames.Wind, "probe"))
                Assert.Contains(ServiceStates.GetOwn(ServiceNames.Wind).Failures, f => f.EntryId == "test-outage");
            TestOutages.Deliver();
            Assert.Equal(faulted.Failures, ServiceStates.GetOwn(ServiceNames.Wind).Failures);
            Assert.Equal(ServiceState.Disabled, Api.GetState(ServiceNames.Wind));
        }

        // Each time a service stops being usable counts once, also when it follows a service it builds on; ending the
        // outage does not take the count back. A runtime object built before is stale even if no update saw the outage.
        [Fact]
        public void EachInterruptionCountsOnceIncludingAFollowedOne()
        {
            long holds = ServiceStates.Interruptions(ServiceNames.BodyHolds), owners = ServiceStates.Interruptions(ServiceNames.OwnerRequests);
            using (TestOutages.Inject(Owner, ServiceNames.BodyHolds, "probe")) { }
            Assert.Equal(holds + 1, ServiceStates.Interruptions(ServiceNames.BodyHolds));
            Assert.Equal(owners, ServiceStates.Interruptions(ServiceNames.OwnerRequests));
            using (TestOutages.Inject(Owner, ServiceNames.PeerChannel, "probe")) { }
            Assert.Equal(holds + 2, ServiceStates.Interruptions(ServiceNames.BodyHolds));
            Assert.Equal(owners + 1, ServiceStates.Interruptions(ServiceNames.OwnerRequests));
            Assert.True(Api.IsUsable(ServiceNames.BodyHolds));
        }
    }
}
