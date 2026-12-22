using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class ReceivedCreditWiringTests
{
    private static ModuleDefinition Volund() => ModuleDefinition.ReadModule(
        Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll"));

    private static List<string> Calls(MethodDefinition method) => method.Body.Instructions
        .Where(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt)
        .Select(i => (MethodReference)i.Operand)
        .Select(m => m.DeclaringType.GetElementType().Name + "." + m.Name).ToList();

    private static IEnumerable<MethodDefinition> Methods(TypeDefinition type) =>
        type.Methods.Where(m => m.HasBody).Concat(type.NestedTypes.SelectMany(Methods));

    [Fact]
    public void BothReadersOfASummaryUseItsArrival()
    {
        using var module = Volund();
        var health = module.GetType("Volund.Health");
        foreach (string reader in new[] { "ReceivedLedger", "State" })
            Assert.Contains("Health.ReadSummary", Calls(health.Methods.Single(m => m.Name == reader)));
        Assert.Contains("ReceivedSummaries`1.Read", Calls(health.Methods.Single(m => m.Name == "ReadSummary")));
        Assert.All(Methods(health), m => Assert.DoesNotContain("CreditSummary.Decode", Calls(m)));

        var read = module.GetType("Volund.Control.ReceivedSummaries`1").Methods.Single(m => m.Name == "Read");
        var decode = Assert.Single(read.Body.Instructions, i => i.Operand is MethodReference { Name: "Decode" });
        Assert.Equal(3, ((MethodReference)decode.Operand).Parameters.Count);
        Assert.Contains(read.Body.Instructions, i => i.Operand is FieldReference { Name: "At" });
    }

    [Fact]
    public void AReceivedSummaryIsTrackedOnArrivalAndForgottenWhenTheOwnerWrites()
    {
        using var module = Volund();
        var health = module.GetType("Volund.Health");
        Assert.Contains("ReceivedSummaries`1.Track", Calls(health.Methods.Single(m => m.Name == "TrackReceivedSummary")));
        Assert.Contains("ReceivedSummaries`1.Forget", Calls(health.Methods.Single(m => m.Name == "ClearReceivedSummary")));
        Assert.Contains("ReceivedSummaries`1.Forget",
            Calls(health.Methods.Single(m => m.Name == "Publish" && m.Parameters[0].ParameterType.Name == "VictimState")));
        Assert.Contains("ReceivedSummaries`1.TakeOver", Calls(health.Methods.Single(m => m.Name == "State")));
    }

    [Fact]
    public void TheSweepChecksTheObjectBeforeItsExpiry()
    {
        using var module = Volund();
        Assert.Contains("ReceivedSummaries`1.Sweep",
            Calls(module.GetType("Volund.Health").Methods.Single(m => m.Name == "FlushCredit")));
        var sweep = BranchWalk.WithoutNops(module.GetType("Volund.Control.ReceivedSummaries`1").Methods.Single(m => m.Name == "Sweep"));
        int key = sweep.FindIndex(i => i.Operand is MethodReference { Name: "Invoke", DeclaringType: GenericInstanceType { ElementType.Name: "Func`2" } });
        int expiry = sweep.FindIndex(i => i.Operand is FieldReference { Name: "Item2" });
        Assert.InRange(key, 0, expiry - 1);
    }
}
