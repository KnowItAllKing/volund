using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Control;

namespace Volund.Tests;

public class HealthAnchorTests
{
    [Fact]
    public void DamageTextGateFollowsTheMinimumHitReturn()
    {
        string path = Path.Combine(RegistryTests.Managed,  "assembly_valheim.dll");
        using var module = ModuleDefinition.ReadModule(path);
        var code = module.GetType("Character").Methods.Single(m => m.Name == "ApplyDamage").Body.Instructions.ToList();
        int total = code.FindIndex(i => i.OpCode == OpCodes.Stloc_1);
        int gate = code.FindIndex(total + 1, i => i.OpCode == OpCodes.Ldarg_2);
        Assert.True(gate > total);
        Assert.Equal(OpCodes.Ret, code[gate - 1].OpCode);
        int display = code.FindIndex(gate, i => i.Operand is MethodReference m && m.DeclaringType.Name == "DamageText" && m.Name == "ShowText");
        Assert.True(display > gate);
        Assert.Contains(code.GetRange(gate, display - gate), i => i.OpCode == OpCodes.Ldloc_0);
    }

    [Theory]
    [InlineData("native")]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("ambiguous")]
    [InlineData("missing")]
    public void MatchScaledLossStoreInNativeApplyDamage(string shape)
    {
        string path = Path.Combine(RegistryTests.Managed,  "assembly_valheim.dll");
        if (!File.Exists(path)) return;
        using var module = ModuleDefinition.ReadModule(path);
        var code = module.GetType("Character").Methods.Single(m => m.Name == "ApplyDamage").Body.Instructions.ToList();
        bool IsTotal(int i) => code[i].Operand is MethodReference m && m.DeclaringType.Name == "HitData" && m.Name == "GetTotalDamage";
        int index = code.FindIndex(i => i.OpCode == OpCodes.Stloc_1) - 1;
        var original = code[index];
        Assert.True(IsTotal(index));
        if (shape == "missing") code.RemoveAt(index + 1);
        if (shape is "before" or "after" or "ambiguous")
        {
            int insert = shape == "before" ? index : index + 2;
            code.InsertRange(insert, new[] { Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Callvirt, (MethodReference)original.Operand),
                Instruction.Create(shape == "ambiguous" ? OpCodes.Stloc_1 : OpCodes.Pop) });
        }
        int found = HealthAnchors.ScaledTotal(code.Count, IsTotal, i => code[i].OpCode == OpCodes.Stloc_1);
        if (shape is "ambiguous" or "missing") Assert.Equal(-1, found);
        else Assert.Same(original, code[found]);
    }
}
