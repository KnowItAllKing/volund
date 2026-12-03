using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Registry;

namespace Volund.Tests;

[Collection(SerialState.Name)]
public class OutageRestartWiringTests : IDisposable
{
    private static readonly Source Owner = new("example.wiring", "outage");

    public OutageRestartWiringTests()
    {
        ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
        ServiceStates.Publish(ServiceCatalog.All.Select(s => new ServiceStatus(s.Id, ServiceState.Available, null, s.Id + ": available.")).ToArray());
        TestOutages.Start(new[] { "valheim.exe", TestOutages.Argument }, headless: false);
    }

    public void Dispose()
    {
        TestOutages.Ended = null;
        TestOutages.Start(Array.Empty<string>(), headless: false);
        ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
    }

    [Fact]
    public void ServiceStatesResetClearsInterruptionCounts()
    {
        using (TestOutages.Inject(Owner, ServiceNames.BodyHolds, "probe")) { }
        Assert.Equal(1, ServiceStates.Interruptions(ServiceNames.BodyHolds));
        ServiceStates.Reset(ServiceCatalog.All.Select(s => s.Id));
        Assert.Equal(0, ServiceStates.Interruptions(ServiceNames.BodyHolds));
    }

    [Fact]
    public void DisposingAnOutageInvokesEndedOnceAndRejectsDisposalInsideCallback()
    {
        int ended = 0;
        TestOutages.Ended = () => ended++;
        var outage = TestOutages.Inject(Owner, ServiceNames.BodyHolds, "probe");
        Exception inCallback = null;
        Action<ServiceStatus> handler = _ =>
        {
            try { outage.Dispose(); }
            catch (Exception e) { inCallback = e; }
        };
        Api.StatusChanged += handler;
        try { TestOutages.Deliver(); }
        finally { Api.StatusChanged -= handler; }

        Assert.IsType<InvalidOperationException>(inCallback);
        Assert.Equal(0, ended);
        Assert.False(Api.IsUsable(ServiceNames.BodyHolds));

        outage.Dispose();
        outage.Dispose();
        Assert.Equal(1, ended);
        Assert.True(Api.IsUsable(ServiceNames.BodyHolds));
    }

    private static List<string> MethodCalls(string typeName, string methodName)
    {
        string dll = Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll");
        using var module = ModuleDefinition.ReadModule(dll);
        var type = module.GetType(typeName);
        Assert.NotNull(type);
        var method = type.Methods.Single(m => m.Name == methodName);
        return method.Body.Instructions
            .Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).FullName)
            .ToList();
    }

    [Fact]
    public void HoldNetworkRunningChecksInterruptedState()
    {
        var calls = MethodCalls("Volund.Game.HoldNetwork", "Running");
        Assert.Contains(calls, c => c.Contains("HoldNetwork::get_Interrupted") || c.Contains("ServiceStates::Interruptions"));
    }

    [Fact]
    public void OwnerNetworkLiveChecksInterruptedState()
    {
        var calls = MethodCalls("Volund.Game.OwnerNetwork", "get_Live");
        Assert.Contains(calls, c => c.Contains("OwnerNetwork::get_Interrupted") || c.Contains("ServiceStates::Interruptions"));
    }

    [Fact]
    public void OwnerNetworkStartReopensRequestedHits()
    {
        var calls = MethodCalls("Volund.Game.OwnerNetwork", "Start");
        Assert.Contains(calls, c => c.Contains("Health::ReopenRequests"));
    }
}
