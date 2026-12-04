using Volund.Checking;
using Volund.Registry;

namespace Volund.Tests
{
    /// <summary>
    /// Services that build on other services: the links are declared once, status follows them the same way at start-up,
    /// in the offline checker and after a fault in mid-session, and each change is logged once with its cause.
    /// </summary>
    [Collection(SerialState.Name)]
    public class ServiceLinkTests
    {
        private static ServiceStatus Ok(string id) => new ServiceStatus(id, ServiceState.Available, null, id + ": available.");
        private static ServiceStatus Off(string id) => new ServiceStatus(id, ServiceState.Disabled,
            new[] { new DependencyFailure("x.entry", true, "e", null, "gone", "missing", null) }, id + ": disabled; required dependencies failed: x.entry.");

        private static readonly Service A = new Service("a", "A"), B = new Service("b", "B"), C = new Service("c", "C"), D = new Service("d", "D");

        [Fact]
        public void TheDeclaredLinksAreExactlyTheseAndValid()
        {
            var links = Catalog.Main.Links.Select(l => l.ToString()).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[]
            {
                "body-holds -> bodies (optional)",
                "body-holds -> loose-bodies (optional)",
                "body-holds -> peer-channel (required)",
                "damage-credit -> health (required)",
                "damage-credit -> owner-requests (optional)",
                "damage-credit -> peer-channel (optional)",
                "owner-requests -> peer-channel (required)",
                "server-records -> peer-channel (required)",
            }, links);
            Assert.All(Catalog.Main.Links, l => Assert.StartsWith("src/Volund/Registry/Catalog.cs:", l.DeclaredAt));
        }

        [Fact]
        public void ACycleOrUnknownServiceIsRefusedWhenTheCatalogIsBuilt()
        {
            var cycle = new[] { ServiceLink.Requires(A, B, "x"), ServiceLink.Requires(B, A, "y") };
            var error = Assert.Throws<InvalidOperationException>(() => Catalog.Build(new[] { A, B }, cycle));
            Assert.Contains("cycle", error.Message);
            error = Assert.Throws<InvalidOperationException>(() => Catalog.Build(new[] { A }, new[] { ServiceLink.Requires(A, B, "x") }));
            Assert.Contains("unknown service", error.Message);
        }

        [Fact]
        public void ARequiredDependencyDisablesAndAnOptionalOneDegradesAlongTheWholeChain()
        {
            var links = new[] { ServiceLink.Requires(B, A, "b cannot send"), ServiceLink.Requires(C, B, "c cannot ask"), ServiceLink.Uses(D, B, "d loses its reports") };
            var result = ServiceStatusRules.Follow(new[] { Off("a"), Ok("b"), Ok("c"), Ok("d") }, links).ToDictionary(s => s.Service);
            Assert.Equal(ServiceState.Disabled, result["b"].State);
            Assert.Equal(ServiceState.Disabled, result["c"].State);
            Assert.Equal(ServiceState.Degraded, result["d"].State);
            DependencyFailure cause = Assert.Single(result["c"].Failures);
            Assert.Equal(("b", true, "dependency", "disabled"), (cause.EntryId, cause.Required, cause.Outcome, cause.Found));
            Assert.Contains("C cannot ask.", cause.Detail);
            Assert.Contains("x.entry", result["c"].Summary);
            Assert.Contains("builds on b", result["c"].Summary);
            Assert.Contains("d loses its reports while b is disabled", result["d"].Summary);
            Assert.False(Assert.Single(result["d"].Failures).Required);
            Assert.Same(result["a"], result["a"]);
            Assert.Equal(ServiceState.Available, ServiceStatusRules.Follow(new[] { Ok("a"), Ok("b") }, links)[1].State);
        }

        [Fact]
        public void APendingDependencyKeepsItsDependentPendingAndUnknownServicesAreIgnored()
        {
            var links = new[] { ServiceLink.Requires(B, A, "x"), ServiceLink.Requires(C, D, "y") };
            var pending = new ServiceStatus("a", ServiceState.Pending, null, "a: pending.");
            var result = ServiceStatusRules.Follow(new[] { pending, Ok("b"), Ok("c") }, links);
            Assert.Equal(ServiceState.Pending, result[1].State);
            Assert.Equal(ServiceState.Available, result[2].State);
        }

        [Fact]
        public void OneBrokenPeerChannelEntryTakesItsDependentsWithItOffline()
        {
            Catalog catalog = Catalog.Main;
            // An entry only the peer channel's own code uses.
            var results = catalog.Entries.Select(e => e.Id == "net.rpc-register"
                ? new EntryResult(e, EntryOutcome.Missing, detail: "not found")
                : new EntryResult(e, EntryOutcome.Ok)).ToList();
            var states = ServiceStatusRules.Follow(ServiceStatusRules.EvaluateAll(catalog.Services, results), catalog.Links).ToDictionary(s => s.Service);
            Assert.Equal(ServiceState.Disabled, states[ServiceNames.PeerChannel].State);
            foreach (string dependent in new[] { ServiceNames.OwnerRequests, ServiceNames.ServerRecords, ServiceNames.BodyHolds })
            {
                Assert.Equal(ServiceState.Disabled, states[dependent].State);
                Assert.Contains(states[dependent].Failures, f => f.EntryId == ServiceNames.PeerChannel && f.Outcome == "dependency" && f.Required);
                Assert.Contains("net.rpc-register", states[dependent].Summary);
            }
            Assert.Equal(ServiceState.Degraded, states[ServiceNames.DamageCredit].State);
            Assert.Contains("kill reports are not delivered", states[ServiceNames.DamageCredit].Summary);
            Assert.Equal(ServiceState.Available, states[ServiceNames.Health].State);
            Assert.Equal(ServiceState.Available, states[ServiceNames.WorldClock].State);
        }

        [Theory]
        [InlineData("body.synced-owner")]
        [InlineData("body.sync-velocity")]
        public void HoldsNeedAtLeastOneBodyProviderOffline(string missing)
        {
            var catalog = Catalog.Main;
            var results = catalog.Entries.Select(e => new EntryResult(e, e.Id == missing ? EntryOutcome.Missing : EntryOutcome.Ok)).ToList();
            var states = ServiceStatusRules.Follow(ServiceStatusRules.EvaluateAll(catalog.Services, results), catalog.Links)
                .ToDictionary(s => s.Service);
            Assert.Equal(ServiceState.Disabled, states[ServiceNames.Bodies].State);
            Assert.Equal(ServiceState.Disabled, states[ServiceNames.LooseBodies].State);
            AssertNoHoldProviders(states[ServiceNames.BodyHolds]);
        }

        [Theory]
        [InlineData(ServiceNames.Bodies, ServiceNames.LooseBodies)]
        [InlineData(ServiceNames.LooseBodies, ServiceNames.Bodies)]
        public void HoldsDegradeWhenEitherProviderFaultsAndDisableWhenBothFault(string first, string second)
        {
            ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
            try
            {
                ServiceStates.Publish(ServiceCatalog.All.Select(s => Ok(s.Id)).ToArray());
                ServiceStates.Fault(first, "body operation", new InvalidOperationException("first fault"));
                Assert.Equal(ServiceState.Degraded, Api.GetState(ServiceNames.BodyHolds));
                Assert.True(Api.IsUsable(second));
                ServiceStates.Fault(second, "body operation", new InvalidOperationException("second fault"));
                AssertNoHoldProviders(Api.GetStatus(ServiceNames.BodyHolds));
                Assert.True(Api.IsUsable(ServiceNames.PeerChannel));
            }
            finally { ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id)); }
        }

        // A provider still waiting for its deferred probe is not down: holds wait with it rather than disable.
        [Fact]
        public void HoldsStayPendingWhileOneProviderIsPendingAndTheOtherDisabled()
        {
            ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
            try
            {
                ServiceStates.Publish(ServiceCatalog.All.Where(s => s.Id != ServiceNames.Bodies).Select(s => Ok(s.Id)).ToArray());
                ServiceStates.Fault(ServiceNames.LooseBodies, "body operation", new InvalidOperationException("fault"));
                Assert.Equal(ServiceState.Pending, Api.GetState(ServiceNames.Bodies));
                Assert.Equal(ServiceState.Pending, Api.GetState(ServiceNames.BodyHolds));
                ServiceStates.Publish(new[] { Ok(ServiceNames.Bodies) });
                Assert.Equal(ServiceState.Degraded, Api.GetState(ServiceNames.BodyHolds));
            }
            finally { ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id)); }
        }

        private static void AssertNoHoldProviders(ServiceStatus holds)
        {
            Assert.Equal(ServiceState.Disabled, holds.State);
            foreach (string provider in new[] { ServiceNames.Bodies, ServiceNames.LooseBodies })
            {
                Assert.Contains(provider, holds.Summary);
                Assert.Contains(holds.Failures, f => f.EntryId == provider && f.Required);
            }
        }

        [Theory]
        [InlineData("envman.day-length")]
        [InlineData("envman.instance")]
        [InlineData("envman.skip-to-morning")]
        [InlineData("envman.skip-target")]
        [InlineData("surface.net")]
        [InlineData("surface.clock")]
        [InlineData("net.is-server")]
        [InlineData("body.serverpeer")]
        [InlineData("znet.world")]
        [InlineData("world.seed")]
        [InlineData("world.uid")]
        [InlineData("znet.receive-time")]
        [InlineData("znet.set-time")]
        [InlineData("znet.load-clock")]
        [InlineData("znet.load-error")]
        [InlineData("znet.stopped")]
        public void WorldClockNeedsEachMemberUsedWithoutAFallback(string id)
        {
            var entry = Assert.Single(Catalog.Main.Entries, e => e.Id == id);
            var clock = ServiceStatusRules.Evaluate(ServiceCatalog.WorldClock, new[] { new EntryResult(entry, EntryOutcome.Missing) });
            Assert.Equal(ServiceState.Disabled, clock.State);
            Assert.True(Assert.Single(clock.Failures).Required);
        }

        // The peer channel reads the local player only to answer admin for its own number: without it the channel is
        // degraded, not disabled.
        [Fact]
        public void ThePeerChannelOnlyDegradesWithoutTheLocalPlayer()
        {
            var entry = Assert.Single(Catalog.Main.Entries, e => e.Id == "player.local-player");
            var channel = ServiceStatusRules.Evaluate(ServiceCatalog.PeerChannel, new[] { new EntryResult(entry, EntryOutcome.Missing) });
            Assert.Equal(ServiceState.Degraded, channel.State);
            Assert.False(Assert.Single(channel.Failures).Required);
        }

        // The real credit-on-health link: health.rpcdamage is reached by credit's own code and listed for both,
        // health.damage is listed for health only, so only the link can take credit down with it.
        [Theory]
        [InlineData("health.rpcdamage")]
        [InlineData("health.damage")]
        public void OneBrokenHealthEntryTakesDamageCreditWithIt(string broken)
        {
            Catalog catalog = Catalog.Main;
            var results = catalog.Entries.Select(e => e.Id == broken
                ? new EntryResult(e, EntryOutcome.Missing, detail: "not found")
                : new EntryResult(e, EntryOutcome.Ok)).ToList();
            var states = ServiceStatusRules.Follow(ServiceStatusRules.EvaluateAll(catalog.Services, results), catalog.Links).ToDictionary(s => s.Service);
            Assert.Equal(ServiceState.Disabled, states[ServiceNames.Health].State);
            var credit = states[ServiceNames.DamageCredit];
            Assert.Equal(ServiceState.Disabled, credit.State);
            Assert.Contains(credit.Failures, f => f.EntryId == ServiceNames.Health && f.Outcome == "dependency" && f.Required);
            Assert.Contains(broken, credit.Summary);
            Assert.Contains("builds on health", credit.Summary);
            Assert.Equal(ServiceState.Available, states[ServiceNames.PeerChannel].State);
            Assert.Equal(ServiceState.Available, states[ServiceNames.OwnerRequests].State);
        }

        // An entry only health's floors use degrades health, which stays usable, so damage credit is untouched.
        [Fact]
        public void AnEntryOnlyFloorsUseLeavesDamageCreditAsHealthsStateImplies()
        {
            Catalog catalog = Catalog.Main;
            var results = catalog.Entries.Select(e => e.Id == "health.loaded-characters"
                ? new EntryResult(e, EntryOutcome.Missing, detail: "not found")
                : new EntryResult(e, EntryOutcome.Ok)).ToList();
            var states = ServiceStatusRules.Follow(ServiceStatusRules.EvaluateAll(catalog.Services, results), catalog.Links).ToDictionary(s => s.Service);
            Assert.Equal(ServiceState.Degraded, states[ServiceNames.Health].State);
            Assert.True(states[ServiceNames.Health].IsUsable);
            Assert.Equal(ServiceState.Available, states[ServiceNames.DamageCredit].State);
            Assert.DoesNotContain(states[ServiceNames.DamageCredit].Failures, f => f.EntryId == ServiceNames.Health);
        }

        [Fact]
        public void APeerChannelFaultInMidSessionDisablesItsDependentsAndLogsEachOnce()
        {
            var lines = new List<string>();
            ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
            ServiceStates.Warn = lines.Add;
            try
            {
                ServiceStates.Publish(ServiceCatalog.All.Select(s => Ok(s.Id)).ToArray());
                var heard = new List<ServiceStatus>();
                Action<ServiceStatus> listen = heard.Add;
                Api.StatusChanged += listen;
                try
                {
                    var entry = Catalog.Main.Entries.First(e => e.Id == "net.package-bytes");
                    ServiceStates.Fault(ServiceNames.PeerChannel, "sending frame", new DependencyUnavailableException(entry, "it did not pass the start-up self-check."));
                    ServiceStates.Fault(ServiceNames.PeerChannel, "sending frame", new InvalidOperationException("again"));
                    Assert.Empty(heard);
                    Assert.False(Api.IsUsable(ServiceNames.OwnerRequests));
                    Assert.False(Api.IsUsable(ServiceNames.ServerRecords));
                    Assert.False(Api.IsUsable(ServiceNames.BodyHolds));
                    Assert.Equal(ServiceState.Degraded, Api.GetState(ServiceNames.DamageCredit));
                    Assert.Equal(ServiceState.Available, Api.GetState(ServiceNames.Health));
                    Assert.Equal("net.package-bytes", Api.GetStatus(ServiceNames.PeerChannel).Failures[0].EntryId);
                    Assert.Equal(ServiceState.Available, ServiceStates.GetOwn(ServiceNames.OwnerRequests).State);
                    ServiceStates.Deliver();
                    Assert.Equal(new[] { ServiceNames.PeerChannel, ServiceNames.OwnerRequests, ServiceNames.DamageCredit, ServiceNames.ServerRecords, ServiceNames.BodyHolds }.OrderBy(s => s),
                        heard.Select(s => s.Service).Distinct().OrderBy(s => s));
                }
                finally { Api.StatusChanged -= listen; }
                Assert.Single(lines, l => l.Contains("peer-channel disabled after a fault in sending frame") && l.Contains("net.package-bytes"));
                foreach (string dependent in new[] { ServiceNames.OwnerRequests, ServiceNames.ServerRecords, ServiceNames.BodyHolds })
                    Assert.Single(lines, l => l.StartsWith($"Volund: {dependent}: disabled; it builds on peer-channel"));
                Assert.Single(lines, l => l.StartsWith("Volund: damage-credit: degraded; kill reports are not delivered while peer-channel is disabled"));
                Assert.Equal(5, lines.Count);
            }
            finally
            {
                ServiceStates.Warn = null;
                ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
            }
        }

        [Fact]
        public void AFaultedPartDegradesItsServiceOnceAndLeavesItUsable()
        {
            var lines = new List<string>();
            ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
            ServiceStates.Warn = lines.Add;
            try
            {
                ServiceStates.Publish(ServiceCatalog.All.Select(s => Ok(s.Id)).ToArray());
                ServiceStates.Degrade(ServiceNames.Health, "health.floor", "selecting floors", new InvalidOperationException("boom"));
                ServiceStates.Degrade(ServiceNames.Health, "health.floor", "selecting floors", new InvalidOperationException("again"));
                ServiceStatus health = Api.GetStatus(ServiceNames.Health);
                Assert.Equal(ServiceState.Degraded, health.State);
                Assert.True(health.IsUsable);
                DependencyFailure f = Assert.Single(health.Failures);
                Assert.Equal(("health.floor", false, "faulted"), (f.EntryId, f.Required, f.Outcome));
                // Credit requires health; a degraded health is still usable, so credit is unaffected.
                Assert.Equal(ServiceState.Available, Api.GetState(ServiceNames.DamageCredit));
                Assert.Single(lines);
            }
            finally
            {
                ServiceStates.Warn = null;
                ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
            }
        }

        [Fact]
        public void HealthRequiresNothingThatOnlyFloorsUse()
        {
            var optional = Catalog.Main.Entries.Where(e => e.Needs.Any(n => n.Service == ServiceCatalog.Health && n.Kind == NeedKind.Optional)).Select(e => e.Id).OrderBy(s => s).ToArray();
            Assert.Equal(new[] { "health.loaded-character", "health.loaded-characters" }, optional);
            var results = Catalog.Main.Entries.Select(e => optional.Contains(e.Id)
                ? new EntryResult(e, EntryOutcome.Missing, detail: "not found")
                : new EntryResult(e, EntryOutcome.Ok)).ToList();
            var health = ServiceStatusRules.Evaluate(ServiceCatalog.Health, results);
            Assert.Equal(ServiceState.Degraded, health.State);
            Assert.Equal(optional, health.Failures.Select(f => f.EntryId).OrderBy(s => s).ToArray());
        }
    }
}
