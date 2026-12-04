using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Checking;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Tests;

[Collection(SerialState.Name)]
public class SyncFlushWiringTests
{
    // PeerNetwork.SyncFlush static initializer must wire ServiceGate.Degrader, not ServiceStates.Fault.
    [Fact]
    public void PeerNetworkSyncFlushUsesDegraderNotFault()
    {
        string dll = Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll");
        using var module = ModuleDefinition.ReadModule(dll);
        var type = module.GetType("Volund.Game.PeerNetwork");
        Assert.NotNull(type);
        var cctor = type.Methods.Single(m => m.Name == ".cctor");
        var calls = cctor.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).FullName)
            .ToList();
        Assert.Contains(calls, c => c.Contains("ServiceGate::Degrader"));
        Assert.DoesNotContain(calls, c => c.Contains("ServiceStates::Fault"));
    }

    // net.object-sync and net.object-sync-peer must be Required by peer-channel.
    [Fact]
    public void ObjectSyncDependenciesAreRequiredByPeerChannel()
    {
        Assert.Contains(ServiceCatalog.PeerChannel, NetDependencies.ObjectSync.RequiredBy);
        Assert.Contains(ServiceCatalog.PeerChannel, NetDependencies.SyncPeer.RequiredBy);
    }

    // A genuine fault in one service while another has an active test outage must NOT write the outage into the report.
    [Fact]
    public void GenuineFaultDuringTestOutageDoesNotWriteOutageToReport()
    {
        Catalog catalog = FixtureDependencies.Catalog();
        ServiceStates.Reset(catalog.Services.Select(s => s.Id));
        string path = Path.Combine(Path.GetTempPath(), "volund-tests", Guid.NewGuid().ToString("N"), "volund-selfcheck.json");
        var check = new SelfCheck(catalog, _ => { }, _ => { }) { ReportPath = path };
        check.Run(new ReflectionView(new[] { Fixture.LoadGame() }), new GameIdentity { Version = "test" });
        check.WriteStatusChanges();

        var outage = ServiceStates.Inject(FixtureServices.Push.Id, "test outage");
        try
        {
            ServiceStates.Fault(FixtureServices.Walk.Id, "testing", new InvalidOperationException("real fault"));
            check.WriteStatusChanges();

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var services = doc.RootElement.GetProperty("services").EnumerateArray().ToList();
            var walk = services.Single(s => s.GetProperty("id").GetString() == FixtureServices.Walk.Id);
            var swim = services.Single(s => s.GetProperty("id").GetString() == FixtureServices.Push.Id);
            Assert.Equal("disabled", walk.GetProperty("state").GetString());
            Assert.Equal("available", swim.GetProperty("state").GetString());
        }
        finally
        {
            ServiceStates.RestoreInjected(FixtureServices.Push.Id, outage);
            ServiceStates.Reset(catalog.Services.Select(s => s.Id));
        }
    }
}
