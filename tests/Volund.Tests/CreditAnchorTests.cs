using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class CreditAnchorTests
{
    [Theory]
    [ClientBuildData("game")]
    [InlineData("server")]
    public void CreditObservationsFitTheNativeStackOnBothBuilds(string role)
    {
        string path = Path.Combine(Path.GetDirectoryName(RegistryTests.Managed), role, "assembly_valheim.dll");
        Assert.True(File.Exists(path), $"Required {role} references missing: {path}. Configure VolundRefs for both builds.");
        using var module = ModuleDefinition.ReadModule(path);
        var character = module.GetType("Character");
        var rpc = character.Methods.Single(m => m.Name == "RPC_Damage");
        Instruction Call(MethodDefinition method, string type, string name) =>
            Assert.Single(method.Body.Instructions, i => i.Operand is MethodReference m && m.DeclaringType.Name == type && m.Name == name);
        var add = Call(rpc, "SEMan", "AddStatusEffect");
        Assert.Equal("StatusEffect", ((MethodReference)add.Operand).ReturnType.Name);
        var reset = (MethodReference)Call(rpc, "StatusEffect", "ResetTime").Operand;
        Assert.True(reset.HasThis);
        Assert.Empty(reset.Parameters);
        var apply = Call(rpc, "Character", "ApplyDamage");
        foreach (string channel in new[] { "Fire", "Spirit", "Poison" })
        {
            var split = Call(rpc, "Character", "Add" + channel + "Damage");
            Assert.True(split.Offset > apply.Offset);
            var method = (MethodReference)split.Operand;
            Assert.Equal(new[] { "System.Single", "System.Int16" }, method.Parameters.Select(p => p.ParameterType.FullName));
            Assert.True(method.HasThis);
            Assert.Equal("System.Void",method.ReturnType.FullName);
        }
        foreach (string type in new[] { "SE_Stats", "SE_Wet", "SE_Burning", "SE_Poison", "SE_Smoke" })
        {
            var tick = module.GetType(type).Methods.Single(m => m.Name == "UpdateStatusEffect");
            Assert.True(tick.HasThis);
            Call(tick, "Character", type is "SE_Stats" or "SE_Wet" ? "Damage" : "ApplyDamage");
        }
        Call(character.Methods.Single(m => m.Name == "ApplyDamage"), "Character", "SetHealth");
    }
}
