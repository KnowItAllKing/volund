using Volund.Check;
using Volund.Checking;
using Volund.Registry;

namespace Volund.Tests
{
    /// <summary>The peer channel's counters belong to a running game's report only.</summary>
    [Collection(SerialState.Name)]
    public class ReportSummaryModeTests
    {
        [Fact]
        public void TheOfflineSummaryLineCarriesNoPeerCounters()
        {
            Catalog catalog = FixtureDependencies.Catalog();
            ServiceStates.Reset(catalog.Services.Select(s => s.Id));
            string reportPath = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"), "volund-selfcheck.json");
            var check = new SelfCheck(catalog, _ => { }, _ => { }) { ReportPath = reportPath };
            check.Run(new ReflectionView(new[] { Fixture.LoadGame() }), new GameIdentity { Version = "test" });
            check.Report.QueueRefusals = 7;
            Assert.Contains("peerQueueRefusals 7", check.Report.SummaryLine());

            check.Report.Mode = "offline";
            string line = check.Report.SummaryLine();
            Assert.StartsWith("volund-check", line);
            Assert.DoesNotContain("peerQueueRefusals", line);
            Assert.DoesNotContain("peerKept", line);
        }
    }
}
