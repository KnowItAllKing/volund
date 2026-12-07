using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class TeardownWiringTests
{
    [Fact]
    public void DisposingAHookUnpatchesItsOwnTargetAndPatch()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var dispose = dll.GetType("Volund.Game.Hook").Methods.Single(m => m.Name == "Dispose").Body.Instructions.ToList();
        var unpatch = Assert.Single(dispose, i =>
            i.Operand is MethodReference m && m.DeclaringType.FullName == "HarmonyLib.Harmony" && m.Name == "Unpatch");
        Assert.Equal(new[] { "System.Reflection.MethodBase", "System.Reflection.MethodInfo" },
            ((MethodReference)unpatch.Operand).Parameters.Select(p => p.ParameterType.FullName));
        int call = dispose.IndexOf(unpatch);
        Assert.Equal(new[] { "ldarg.0", "ldfld Hook._target", "ldarg.0", "ldfld Hook._patch" },
            dispose.Skip(call - 4).Take(4).Select(Describe));
    }

    [Fact]
    public void DestroyingThePluginRequestsItsTeardown()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var destroy = dll.GetType("Volund.Game.VolundPlugin").Methods.Single(m => m.Name == "OnDestroy").Body.Instructions.ToList();
        var request = Assert.Single(destroy, i => i.Operand is MethodReference m &&
            m.DeclaringType.FullName == "Volund.Control.CallbackGuard" && m.Name == "RequestShutdown");
        int call = destroy.IndexOf(request);
        Assert.Equal(new[] { "ldsfld Callbacks.Guard", "ldsfld VolundPlugin.s_shutdown" },
            destroy.Skip(call - 2).Take(2).Select(Describe));
    }

    private static string Describe(Instruction i) =>
        i.Operand is FieldReference f ? $"{i.OpCode} {f.DeclaringType.Name}.{f.Name}" : i.OpCode.ToString();
}
