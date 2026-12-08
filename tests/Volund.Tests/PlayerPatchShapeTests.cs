using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Check;
using Volund.Registry.Dependencies;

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

    [Fact]
    public void TheStartPostfixMultipliesTheRangeOfALocalMeleeSwingOfAHeldKind()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var postfix = dll.GetType("Volund.Game.MeleeReachDriver").Methods.Single(m => m.Name == "StartPostfix");
        Assert.True(postfix.IsStatic);
        Assert.Equal(new[] { "Attack __instance", "System.Boolean __result", "Humanoid character", "ItemDrop/ItemData weapon" },
            postfix.Parameters.Select(p => p.ParameterType.FullName + " " + p.Name));
        Assert.DoesNotContain(postfix.CustomAttributes, a => a.AttributeType.Name.StartsWith("Harmony", StringComparison.Ordinal));

        var code = BranchWalk.WithoutNops(postfix);
        string[] scale = ["ldsfld MeleeReachDriver.s_range", "ldarg.0", "callvirt GameField`2::Ref", "dup", "ldind.r4",
            "ldsfld MeleeReachDriver.s_reaches", "ldarg.2", "ldc.i4.0", RegistryTests.Configuration == "Debug" ? "ldloc.1" : "ldloc.0",
            "callvirt SpeedFactors::Product", "mul", "stind.r4"];
        string[] guard = RegistryTests.Configuration == "Debug"
            ? ["ldarg.1", "brfalse 10", "ldsfld MeleeReachDriver.s_reaches", "callvirt SpeedFactors::get_Count", "brfalse 10", "volatile.",
               "ldsfld MeleeReachDriver.s_usable", "ldc.i4.0", "ceq", "br 11", "ldc.i4.1", "stloc.0", "ldloc.0", "brfalse 15", "br 77",
               "ldarg.2", "ldsfld MeleeReachDriver.s_local", "callvirt GameStaticField`1::Get", "bne.un 23", "ldarg.3", "ldnull", "ceq", "br 24",
               "ldc.i4.1", "stloc.3", "ldloc.3", "brfalse 28", "leave 77",
               "ldsfld MeleeReachDriver.s_kind", "ldarg.3", "callvirt GameField`2::Get", "stloc.1",
               "ldsfld MeleeReachDriver.s_reaches", "ldarg.2", "ldloc.1", "callvirt SpeedFactors::Holds", "ldc.i4.0", "ceq", "stloc.s V_4",
               "ldloc.s V_4", "brfalse 42", "leave 77",
               "ldsfld MeleeReachDriver.s_type", "ldarg.0", "callvirt GameField`2::Get", "stloc.2", "ldloc.2", "brfalse 54", "ldloc.2",
               "ldc.i4.1", "ceq", "ldc.i4.0", "ceq", "br 55", "ldc.i4.0", "stloc.s V_5", "ldloc.s V_5", "brfalse 59", "leave 77"]
            : ["ldarg.1", "brfalse 8", "ldsfld MeleeReachDriver.s_reaches", "callvirt SpeedFactors::get_Count", "brfalse 8", "volatile.",
               "ldsfld MeleeReachDriver.s_usable", "brtrue 9", "ret",
               "ldarg.2", "ldsfld MeleeReachDriver.s_local", "callvirt GameStaticField`1::Get", "bne.un 15", "ldarg.3", "brtrue 16", "leave 54",
               "ldsfld MeleeReachDriver.s_kind", "ldarg.3", "callvirt GameField`2::Get", "stloc.0",
               "ldsfld MeleeReachDriver.s_reaches", "ldarg.2", "ldloc.0", "callvirt SpeedFactors::Holds", "brtrue 26", "leave 54",
               "ldsfld MeleeReachDriver.s_type", "ldarg.0", "callvirt GameField`2::Get", "stloc.1", "ldloc.1", "brfalse 36", "ldloc.1",
               "ldc.i4.1", "beq 36", "leave 54"];
        string[] fault = RegistryTests.Configuration == "Debug"
            ? ["leave 77", "stloc.s V_6", "ldstr \"scaling a swing's reach\"", "ldloc.s V_6", "call MeleeReachDriver::Fault", "leave 77", "ret"]
            : ["leave 54", "stloc.2", "ldstr \"scaling a swing's reach\"", "ldloc.2", "call MeleeReachDriver::Fault", "leave 54", "ret"];
        Assert.Equal(guard.Concat(scale).Concat(fault), code.Select(i => Describe(i, code)));
        string managed = RegistryTests.Managed;
        if (File.Exists(Path.Combine(managed, Assemblies.Valheim + ".dll")))
        {
            using var view = new CecilView(managed);
            var kinds = view.FindTypeDefinition(Assemblies.Valheim, "Attack").NestedTypes.Single(t => t.Name == "AttackType");
            Assert.Equal(0, kinds.Fields.Single(f => f.Name == "Horizontal").Constant);
            Assert.Equal(1, kinds.Fields.Single(f => f.Name == "Vertical").Constant);
        }

        var handler = Assert.Single(postfix.Body.ExceptionHandlers);
        Assert.Equal(RegistryTests.Configuration == "Debug" ? 15 : 9, BranchWalk.Index(code, handler.TryStart));
        Assert.Equal(guard.Length + scale.Length + 1, BranchWalk.Index(code, handler.HandlerStart));
        Assert.Equal("System.Exception", handler.CatchType.FullName);
        Assert.DoesNotContain(code, i => i.OpCode.Code is Code.Starg or Code.Starg_S or Code.Stfld);
    }

    [Fact]
    public void TheStartPostfixIsInstalledLastOnAttackStart()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var install = dll.GetType("Volund.Game.MeleeReachDriver").Methods.Single(m => m.Name == "Install");
        var code = BranchWalk.WithoutNops(install);
        var hooks = code.Where(i => i.Operand is MethodReference m && m.DeclaringType.Name == "Hooks").ToList();
        var call = Assert.Single(hooks);
        int at = code.IndexOf(call);
        Assert.Equal(new[] { "ldsfld ServiceCatalog.MeleeReach", "ldsfld PlayerDependencies.AttackStart", "ldtoken MeleeReachDriver",
                "call Type::GetTypeFromHandle", "ldstr \"StartPostfix\"", "ldnull", "ldnull", "call AccessTools::Method", "ldc.i4.0", "ldnull",
                "call Hooks::Postfix" },
            code.Skip(at - 10).Take(11).Select(i => Describe(i, code)));
        Assert.Equal("priority", ((MethodReference)call.Operand).Parameters[3].Name);
    }

    internal static string Describe(Instruction i, List<Instruction> code) => i.Operand switch
    {
        VariableDefinition v => $"{i.OpCode} V_{v.Index}",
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
