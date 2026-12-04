using Volund.Check;
using Volund.Registry;

namespace Volund.Tests
{
    /// <summary>
    /// Each service's requirement list holds what its code reaches in the built Volund.dll (the same check as
    /// <c>volund-check coverage</c>), and the check catches the breaks a merge or an edit can make.
    /// </summary>
    public class RegistryReachTests
    {
        private static string Dll => Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll");

        private static readonly Lazy<Reach.Result> s_actual = new Lazy<Reach.Result>(() => Reach.Analyse(Dll, Catalog.Main));

        private static IReadOnlyList<Need> Without(Dependency e, string entry, string service) =>
            e.Id == entry ? e.Needs.Where(n => n.Service.Id != service).ToArray() : e.Needs;

        [Fact]
        public void EveryServiceRequiresWhatItsCodeReaches()
        {
            Assert.True(File.Exists(Dll), "Build Volund first: " + Dll);
            Reach.Result result = s_actual.Value;
            Assert.Empty(result.Findings.Select(f => f.ToString()));
            // The analysis found each service's code: an empty root set would make the check vacuous.
            Assert.All(Catalog.Main.Services, s => Assert.True(result.Roots[s.Id] > 0, s.Id + " has no roots"));
            Assert.All(Reach.Strict, s => Assert.NotEmpty(result.Reached[s]));
        }

        [Theory]
        // The merges of this release that dropped a service from a shared entry, and the gaps the review found.
        [InlineData("net.key-user", ServiceNames.PeerChannel, ServiceNames.BodyHolds)]
        [InlineData("net.package-create", ServiceNames.PeerChannel, ServiceNames.PeerChannel)]
        [InlineData("net.package-create", ServiceNames.DamageCredit, ServiceNames.DamageCredit)]
        [InlineData("body.objectid", ServiceNames.BodyHolds, ServiceNames.BodyHolds)]
        [InlineData("loose.identity", ServiceNames.DamageCredit, ServiceNames.DamageCredit)]
        [InlineData("health.attacker", ServiceNames.Health, ServiceNames.DamageCredit)]
        [InlineData("character.nview", ServiceNames.TestInput, ServiceNames.TestInput)]
        public void DroppingAServiceFromAnEntryItReachesFails(string entry, string dropped, string reported)
        {
            Assert.Contains(Catalog.Main.Entries.Single(e => e.Id == entry).Needs, n => n.Service.Id == dropped);
            var result = Reach.Analyse(Dll, Catalog.Main, needs: e => Without(e, entry, dropped));
            Assert.Contains(result.Findings, f => f.Service == reported && f.Entry == entry && f.Path != null);
        }

        [Theory]
        [InlineData(ServiceNames.BodyHolds, "net.key-user")]
        [InlineData(ServiceNames.BodyHolds, "loose.identity")]
        [InlineData(ServiceNames.DamageCredit, "health.attacker")]
        public void DroppingALinkUncoversWhatTheDependentReachesThroughIt(string dependent, string entry)
        {
            var links = Catalog.Main.Links.Where(l => !(l.Dependent.Id == dependent && l.Kind == NeedKind.Required)).ToArray();
            var result = Reach.Analyse(Dll, Catalog.Main, links: links);
            Assert.Contains(result.Findings, f => f.Service == dependent && f.Entry == entry);
        }

        [Fact]
        public void AMirroredListIsRefusedForTheNewServices()
        {
            var mirror = Catalog.Main.Entries.Single(e => e.Id == "net.socket-queue");
            var result = Reach.Analyse(Dll, Catalog.Main, needs: e => e == mirror ? e.Needs.Append(Need.Required(ServiceCatalog.OwnerRequests)).ToArray() : e.Needs);
            Assert.Contains(result.Findings, f => f.Service == ServiceNames.OwnerRequests && f.Entry == "net.socket-queue" && f.Path == null);
        }

        [Fact]
        public void EveryReviewedSharedPathIsStillNeeded()
        {
            foreach (Reach.SharedPath path in Reach.Shared)
            {
                var result = Reach.Analyse(Dll, Catalog.Main, shared: Reach.Shared.Where(p => p != path).ToArray());
                Assert.True(result.Findings.Count > 0, $"Reach.Shared item {path.Target} is no longer needed; remove it.");
            }
        }

        [Fact]
        public void WatchOnlyEntriesAreTheMirroredCreditRules()
        {
            Assert.Equal(new[] { "credit.fire-dose", "credit.poison-dose", "credit.spirit-dose" },
                Catalog.Main.Entries.Where(e => e.IsWatchOnly).Select(e => e.Id).OrderBy(s => s, StringComparer.Ordinal));
        }
    }
}
