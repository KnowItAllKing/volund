using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class SplitAnchorTests
{
    [Theory]
    [ClientBuildData("game")]
    [InlineData("server")]
    public void StatusDamageAnchorFitsBothBuilds(string role)
    {
        string path = Path.Combine(Path.GetDirectoryName(RegistryTests.Managed), role, "assembly_valheim.dll");
        Assert.True(File.Exists(path), $"Required {role} references missing: {path}. Configure VolundRefs for both builds.");
        using var module = ModuleDefinition.ReadModule(path);
        var rpc = module.GetType("Character").Methods.Single(m => m.Name == "RPC_Damage");
        var code = rpc.Body.Instructions;
        bool Reads(Instruction i, string field) => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference f &&
            f.DeclaringType.FullName == "HitData/DamageTypes" && f.Name == field;
        var poison = Assert.Single(code, i => Reads(i, "m_poison"));
        int at = code.IndexOf(poison);
        var channels = code[at - 1];
        var hit = code[at - 2];
        Assert.Equal(OpCodes.Ldflda, channels.OpCode);
        var field = (FieldReference)channels.Operand;
        Assert.Equal(("HitData", "m_damage"), (field.DeclaringType.FullName, field.Name));
        Assert.Equal(OpCodes.Ldarg_2, hit.OpCode);
        int lastArmour = code.ToList().FindLastIndex(i => i.Operand is MethodReference m && m.DeclaringType.Name == "HitData" && m.Name == "ApplyArmor");
        int apply = code.ToList().FindIndex(i => i.Operand is MethodReference m && m.DeclaringType.Name == "Character" && m.Name == "ApplyDamage");
        Assert.Equal(apply, Volund.Checking.HealthRewrite.CallIndex(code.ToList(),
            i => i.Operand is MethodReference m && m.DeclaringType.Name == "Character" && m.Name == "ApplyDamage", Volund.Registry.Dependencies.HealthDependencies.Apply, 1));
        Assert.InRange(at - 2, lastArmour + 1, apply - 1);
        int resistance = code.ToList().FindIndex(i => i.Operand is MethodReference m && m.DeclaringType.Name == "HitData" && m.Name == "ApplyResistance");
        Assert.InRange(resistance, 0, lastArmour - 1);
        Assert.Contains(code.Skip(resistance).Take(at - 2 - resistance),
            i => i.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch && ReferenceEquals(i.Operand, hit));
        var rest = code.Skip(at + 1).Take(apply - at).ToList();
        Assert.Contains(rest, i => Reads(i, "m_fire"));
        Assert.Contains(rest, i => Reads(i, "m_spirit"));
        Assert.True(rest.FindIndex(i => Reads(i, "m_fire")) < rest.FindIndex(i => Reads(i, "m_spirit")));
    }
}
