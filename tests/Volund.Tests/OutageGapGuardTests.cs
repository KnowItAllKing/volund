using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class OutageGapGuardTests
{
    private static List<string> MethodCalls(ModuleDefinition module, TypeDefinition type, string methodName)
    {
        var method = type.Methods.Single(m => m.Name == methodName);
        return method.Body.Instructions
            .Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).FullName)
            .ToList();
    }

    private static List<string> AllNestedLambdaCalls(TypeDefinition type, string methodFragment)
    {
        var calls = new List<string>();
        foreach (var nested in type.NestedTypes)
        {
            foreach (var m in nested.Methods.Where(m => m.Name.Contains(methodFragment)))
            {
                calls.AddRange(m.Body.Instructions
                    .Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && i.Operand is MethodReference)
                    .Select(i => ((MethodReference)i.Operand).FullName));
            }
        }
        return calls;
    }

    [Fact]
    public void OwnerNetworkReceiveAndAvailableGuardAgainstInterruptedRouter()
    {
        string dll = Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll");
        using var module = ModuleDefinition.ReadModule(dll);
        var type = module.GetType("Volund.Game.OwnerNetwork");
        Assert.NotNull(type);

        var availCalls = MethodCalls(module, type, "get_Available");
        Assert.Contains(availCalls, c => c.Contains("OwnerNetwork::get_Interrupted") || c.Contains("ServiceStates::Interruptions"));

        var receiveCalls = AllNestedLambdaCalls(type, "<Start>");
        Assert.Contains(receiveCalls, c => c.Contains("OwnerNetwork::get_Live"));
        Assert.DoesNotContain(receiveCalls, c => c.Contains("OwnerNetwork::get_Router"));
    }

    [Fact]
    public void HoldNetworkAvailableAndIsClosingGuardAgainstInterruptedService()
    {
        string dll = Path.Combine(RegistryTests.RepoRoot(), "src", "Volund", "bin", RegistryTests.Configuration, "Volund.dll");
        using var module = ModuleDefinition.ReadModule(dll);
        var holdNet = module.GetType("Volund.Game.HoldNetwork");
        var bodyHolds = module.GetType("Volund.BodyHolds");
        Assert.NotNull(holdNet);
        Assert.NotNull(bodyHolds);

        var availCalls = MethodCalls(module, holdNet, "get_Available");
        Assert.Contains(availCalls, c => c.Contains("HoldNetwork::get_Interrupted") || c.Contains("ServiceStates::Interruptions"));

        var isClosingCalls = MethodCalls(module, bodyHolds, "IsClosing");
        Assert.Contains(isClosingCalls, c => c.Contains("HoldNetwork::get_Live"));
        Assert.DoesNotContain(isClosingCalls, c => c.Contains("HoldNetwork::get_Service"));
    }
}
