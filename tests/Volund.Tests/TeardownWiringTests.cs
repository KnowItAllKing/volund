using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class TeardownWiringTests
{
    [Fact]
    public void DisposingAHookUnpatchesItsOwnTargetAndPatch()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var dispose = dll.GetType("Volund.Game.Hook").Methods.Single(m => m.Name == "Dispose");
        var code = WithoutNops(dispose);
        var handler = Assert.Single(dispose.Body.ExceptionHandlers);
        int tryStart = code.IndexOf(Landing(handler.TryStart));
        string[] guard = RegistryTests.Configuration == "Debug"
            ? ["ldarg.0", "ldfld Hook._harmony", "ldnull", "ceq", "stloc.0", "ldloc.0", $"brfalse {tryStart}", $"br {code.Count - 1}"]
            : ["ldarg.0", "ldfld Hook._harmony", $"brtrue {tryStart}", "ret"];
        Assert.Equal(guard, code.Take(guard.Length).Select(i => Describe(i, code)));
        Assert.Equal("ret", Describe(code[^1], code));

        var unpatch = Assert.Single(code, i =>
            i.Operand is MethodReference m && m.DeclaringType.FullName == "HarmonyLib.Harmony" && m.Name == "Unpatch");
        Assert.Equal(new[] { "System.Reflection.MethodBase", "System.Reflection.MethodInfo" },
            ((MethodReference)unpatch.Operand).Parameters.Select(p => p.ParameterType.FullName));
        int call = code.IndexOf(unpatch);
        Assert.Equal(new[] { "ldarg.0", "ldfld Hook._harmony", "ldarg.0", "ldfld Hook._target", "ldarg.0", "ldfld Hook._patch", "callvirt Harmony::Unpatch" },
            code.Skip(call - 6).Take(7).Select(i => Describe(i, code)));
        Assert.True(handler.TryStart.Offset <= unpatch.Offset && unpatch.Offset < handler.TryEnd.Offset,
            "the Unpatch call must be inside the try");

        var clear = Assert.Single(code, i => Describe(i, code) == "stfld Hook._harmony");
        Assert.True(code.IndexOf(clear) > call, "_harmony must be cleared after the Unpatch call");
    }

    [Fact]
    public void DestroyingThePluginRequestsItsTeardown()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var destroy = dll.GetType("Volund.Game.VolundPlugin").Methods.Single(m => m.Name == "OnDestroy");
        Assert.False(destroy.IsStatic, "Unity calls OnDestroy only as an instance method");
        Assert.Empty(destroy.Parameters);
        var code = WithoutNops(destroy);
        Assert.Equal(new[] { "ldsfld Callbacks.Guard", "ldsfld VolundPlugin.s_shutdown", "callvirt CallbackGuard::RequestShutdown", "ret" },
            code.Select(i => Describe(i, code)));
    }

    private static List<Instruction> WithoutNops(MethodDefinition method) =>
        method.Body.Instructions.Where(i => i.OpCode.Code != Code.Nop).ToList();

    private static Instruction Landing(Instruction i)
    {
        while (i.OpCode.Code == Code.Nop) i = i.Next;
        return i;
    }

    private static string Describe(Instruction i, List<Instruction> code) => i.Operand switch
    {
        FieldReference f => $"{i.OpCode} {f.DeclaringType.Name}.{f.Name}",
        MethodReference m => $"{i.OpCode} {m.DeclaringType.Name}::{m.Name}",
        Instruction target => $"{LongForm(i.OpCode)} {code.IndexOf(Landing(target))}",
        _ => i.OpCode.ToString(),
    };

    private static string LongForm(OpCode op) => op.Name.EndsWith(".s") ? op.Name[..^2] : op.Name;
}
