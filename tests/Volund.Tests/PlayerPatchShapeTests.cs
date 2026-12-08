using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class PlayerPatchShapeTests
{
    [Fact]
    public void ThePushbackPrefixMultipliesTheForceOnlyForTheLocalPlayer()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var driver = dll.GetType("Volund.Game.PlayerHoldsDriver");
        var prefix = driver.Methods.Single(m => m.Name == "PushbackPrefix");
        Assert.True(prefix.IsStatic);
        Assert.Equal(new[] { "Character __instance", "System.Single& pushForce" },
            prefix.Parameters.Select(p => p.ParameterType.FullName + " " + p.Name));
        Assert.Equal("System.Void", prefix.ReturnType.FullName);

        var code = BranchWalk.WithoutNops(prefix);
        string[] guard = RegistryTests.Configuration == "Debug"
            ? ["ldsfld PlayerHoldsDriver.s_knockbacks", "callvirt SpeedFactors::get_Count", "brfalse 8", "volatile.",
               "ldsfld PlayerHoldsDriver.s_knockbackUsable", "ldc.i4.0", "ceq", "br 9", "ldc.i4.1", "stloc.0", "ldloc.0", "brfalse 13", "br 35",
               "ldarg.0", "ldsfld PlayerHoldsDriver.s_local", "callvirt GameStaticField`1::Get", "ceq", "stloc.1", "ldloc.1", "brfalse 29"]
            : ["ldsfld PlayerHoldsDriver.s_knockbacks", "callvirt SpeedFactors::get_Count", "brfalse 6", "volatile.",
               "ldsfld PlayerHoldsDriver.s_knockbackUsable", "brtrue 7", "ret",
               "ldarg.0", "ldsfld PlayerHoldsDriver.s_local", "callvirt GameStaticField`1::Get", "bne.un 20"];
        string[] scale = ["ldarg.1", "ldarg.1", "ldind.r4", "ldsfld PlayerHoldsDriver.s_knockbacks", "ldarg.0", "ldc.i4.0",
            "callvirt SpeedFactors::Product", "mul", "stind.r4"];
        string[] fault = RegistryTests.Configuration == "Debug"
            ? ["leave 35", "stloc.2", "ldstr \"scaling a pushback\"", "ldloc.2", "call PlayerHoldsDriver::FaultKnockback", "leave 35", "ret"]
            : ["leave 26", "stloc.0", "ldstr \"scaling a pushback\"", "ldloc.0", "call PlayerHoldsDriver::FaultKnockback", "leave 26", "ret"];
        Assert.Equal(guard.Concat(scale).Concat(fault), code.Select(i => Describe(i, code)));

        var handler = Assert.Single(prefix.Body.ExceptionHandlers);
        Assert.Equal(guard.Length - (RegistryTests.Configuration == "Debug" ? 7 : 4), BranchWalk.Index(code, handler.TryStart));
        Assert.Equal(guard.Length + scale.Length + 1, BranchWalk.Index(code, handler.HandlerStart));
        Assert.Equal("System.Exception", handler.CatchType.FullName);
        Assert.DoesNotContain(code, i => i.OpCode.Code is Code.Starg or Code.Starg_S);
    }

    [Fact]
    public void ThePushbackPrefixIsInstalledOnTheTwoArgumentPushback()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var install = dll.GetType("Volund.Game.PlayerHoldsDriver").Methods.Single(m => m.Name == "InstallKnockback");
        var code = BranchWalk.WithoutNops(install);
        int at = code.FindIndex(i => Describe(i, code) == "call Hooks::Prefix");
        Assert.True(at > 0, "InstallKnockback calls Hooks.Prefix");
        Assert.Equal(new[] { "ldsfld ServiceCatalog.PlayerKnockback", "ldsfld TraversalDependencies.Push", "ldtoken PlayerHoldsDriver",
                "call Type::GetTypeFromHandle", "ldstr \"PushbackPrefix\"", "ldnull", "ldnull", "call AccessTools::Method", "ldc.i4 400", "call Hooks::Prefix" },
            code.Skip(at - 9).Take(10).Select(i => Describe(i, code)));
    }

    internal static string Describe(Instruction i, List<Instruction> code) => i.Operand switch
    {
        FieldReference f => $"{i.OpCode} {f.DeclaringType.Name}.{f.Name}",
        MethodReference m => $"{i.OpCode} {m.DeclaringType.Name}::{m.Name}",
        TypeReference t => $"{i.OpCode} {t.Name}",
        Instruction target => $"{LongForm(i.OpCode)} {BranchWalk.Index(code, target)}",
        string s => $"{i.OpCode} \"{s}\"",
        int n => $"{i.OpCode} {n}",
        _ => i.OpCode.ToString(),
    };

    private static string LongForm(OpCode op) => op.Name.EndsWith(".s") ? op.Name[..^2] : op.Name;
}
