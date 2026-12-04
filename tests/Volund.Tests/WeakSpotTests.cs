using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Net;

namespace Volund.Tests;

// A requested hit keeps its weak spot: the requester resolves the index on its own instance as Character.Damage does,
// carries it in the serialized hit, and the owner gives the hit its own instance's collider for that index, from which
// its Character.Damage resolves the same weak spot.
public class WeakSpotTests
{
    [Fact]
    public void TheOwnerFindsItsWeakSpotOnlyAtAnIndexItHas()
    {
        var spots = new[] { "head", "tail" };
        Assert.Equal("head", WeakSpots.At(spots, 0));
        Assert.Equal("tail", WeakSpots.At(spots, 1));
        Assert.Null(WeakSpots.At(spots, 2));
        Assert.Null(WeakSpots.At(spots, -1));
        Assert.Null(WeakSpots.At(Array.Empty<string>(), 0));
        Assert.Null(WeakSpots.At<string>(null, 0));
    }

    private static Instruction Call(MethodDefinition method, string type, string name) =>
        Assert.Single(method.Body.Instructions, i => i.Operand is MethodReference m && m.DeclaringType.Name == type && m.Name == name);

    // The game facts the carry rests on, in both builds.
    [Theory]
    [InlineData("game")]
    [InlineData("server")]
    public void AWeakSpotIndexMeansTheSameSpotOnEveryInstanceOfAPrefab(string role)
    {
        string path = Path.Combine(Path.GetDirectoryName(RegistryTests.Managed), role, "assembly_valheim.dll");
        Assert.True(File.Exists(path), $"Required {role} references missing: {path}.");
        using var module = ModuleDefinition.ReadModule(path);
        var character = module.GetType("Character");
        // Character.Damage resolves m_weakSpot from m_hitCollider and nothing else before sending the hit.
        var damage = character.Methods.Single(m => m.Name == "Damage" && m.Parameters.Count == 1);
        var find = Call(damage, "Character", "FindWeakSpotIndex");
        Assert.Equal(OpCodes.Ldfld, find.Previous.OpCode);
        Assert.Equal("m_hitCollider", ((FieldReference)find.Previous.Operand).Name);
        Assert.Equal(OpCodes.Stfld, find.Next.OpCode);
        Assert.Equal("m_weakSpot", ((FieldReference)find.Next.Operand).Name);
        // The owner applies the weak spot at the received index.
        var rpc = character.Methods.Single(m => m.Name == "RPC_Damage");
        var at = Call(rpc, "Character", "GetWeakSpot");
        Assert.Equal("m_weakSpot", ((FieldReference)at.Previous.Operand).Name);
        // The index travels in the serialized hit.
        var hit = module.GetType("HitData");
        Assert.Contains(hit.Methods.Single(m => m.Name == "Serialize").Body.Instructions, i => i.OpCode == OpCodes.Ldfld && ((FieldReference)i.Operand).Name == "m_weakSpot");
        Assert.Contains(hit.Methods.Single(m => m.Name == "Deserialize").Body.Instructions, i => i.OpCode == OpCodes.Stfld && ((FieldReference)i.Operand).Name == "m_weakSpot");
        // m_weakSpots is a prefab field the game never assigns, and each spot's collider is its own component.
        var writes = module.Types.SelectMany(t => t.Methods.Concat(t.NestedTypes.SelectMany(n => n.Methods))).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions.Where(i => (i.OpCode == OpCodes.Stfld || i.OpCode == OpCodes.Ldflda) && i.Operand is FieldReference f &&
                (f.Name == "m_weakSpots" && f.DeclaringType.Name == "Character" || f.Name == "m_collider" && f.DeclaringType.Name == "WeakSpot"))
            .Select(i => m.DeclaringType.Name + "." + m.Name + " " + ((FieldReference)i.Operand).Name)).ToList();
        Assert.Equal(new[] { "WeakSpot.Awake m_collider" }, writes);
    }

    [Fact]
    public void AValidRequesterViewResolvesItsColliderRegardlessOfOwnership()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var hits = dll.GetType("Volund.Health").NestedTypes.Single(t => t.Name == "RequestedHits");
        var resolve = hits.Methods.Single(m => m.Name == "Resolve");
        var fields = resolve.Body.Instructions.Where(i => i.Operand is FieldReference)
            .Select(i => ((FieldReference)i.Operand).Name).ToArray();
        Assert.Equal(new[] { "View", "Valid", "findWeakSpot", "hitCollider" }, fields);
        Assert.DoesNotContain(resolve.Body.Instructions, i => i.Operand is MethodReference m &&
            m.DeclaringType.Name == "Health" && (m.Name == "Ready" || m.Name == "Owned"));
        var live = hits.Methods.Single(m => m.Name == "Live");
        Assert.Contains(hits.NestedTypes.SelectMany(t => t.Methods), m => m.Name.Contains($"<{live.Name}>") &&
            m.Body.Instructions.Any(i => i.Operand is MethodReference called && called.Name == "Ready"));
    }

    // Past the next nop or unconditional branch: where control goes from an instruction.
    private static Instruction Settle(Instruction i)
    {
        while (i.OpCode == OpCodes.Nop || i.OpCode == OpCodes.Br || i.OpCode == OpCodes.Br_S)
            i = i.OpCode == OpCodes.Nop ? i.Next : (Instruction)i.Operand;
        return i;
    }

    // The requester resolves the index only on a valid view and sends -1 on any other, not the reverse.
    [Fact]
    public void TheRequesterResolvesOnlyOnAValidView()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var resolve = dll.GetType("Volund.Health").NestedTypes.Single(t => t.Name == "RequestedHits").Methods.Single(m => m.Name == "Resolve");
        var valid = Assert.Single(resolve.Body.Instructions, i => i.OpCode == OpCodes.Ldsfld && ((FieldReference)i.Operand).Name == "Valid");
        var invoke = valid.Next;
        while (!(invoke.Operand is MethodReference m && m.Name == "Invoke")) invoke = invoke.Next;
        var branch = Settle(invoke.Next);
        bool onTrue = branch.OpCode == OpCodes.Brtrue || branch.OpCode == OpCodes.Brtrue_S;
        Assert.True(onTrue || branch.OpCode == OpCodes.Brfalse || branch.OpCode == OpCodes.Brfalse_S, $"Resolve tests Valid with {branch}.");
        var whenValid = Settle(onTrue ? (Instruction)branch.Operand : branch.Next);
        var whenInvalid = Settle(onTrue ? branch.Next : (Instruction)branch.Operand);
        Assert.Equal(OpCodes.Ldc_I4_M1, whenInvalid.OpCode);
        Assert.True(whenValid.OpCode == OpCodes.Ldarg_0 && whenValid.Next.OpCode == OpCodes.Ldfld &&
            ((FieldReference)whenValid.Next.Operand).Name == "findWeakSpot", $"A valid view goes to {whenValid}, not to the weak spot lookup.");
    }

    // The adapter resolves before it serializes and restores before it submits.
    [Fact]
    public void TheAdapterCarriesAndRestoresTheIndexAroundTheNativeCalls()
    {
        var hits = CallbackDisciplineTests.Volund().GetType("Volund.Health").NestedTypes.Single(t => t.Name == "RequestedHits");
        int At(MethodDefinition method, Func<Instruction, bool> match) => method.Body.Instructions.ToList().FindIndex(i => match(i));
        bool Calls(Instruction i, string name) => i.Operand is MethodReference m && m.Name == name;
        bool Loads(Instruction i, string field) => i.OpCode == OpCodes.Ldfld && ((FieldReference)i.Operand).Name == field;
        var encode = hits.Methods.Single(m => m.Name == "Encode");
        int resolve = At(encode, i => Calls(i, "Resolve"));
        Assert.True(resolve >= 0 && resolve < At(encode, i => Loads(i, "write")), "Encode must resolve the weak spot before it serializes the hit.");
        var apply = hits.Methods.Single(m => m.Name == "Apply");
        var restore = hits.Methods.Concat(hits.NestedTypes.SelectMany(t => t.Methods)).Where(m => m.HasBody)
            .Where(m => m.Body.Instructions.Any(i => Calls(i, "Restore"))).ToList();
        Assert.NotEmpty(restore);
        int submit = At(apply, i => Calls(i, "TryHit"));
        int guarded = At(apply, i => i.Operand is MethodReference m && m.Name == "Run" && m.DeclaringType.Name.StartsWith("ServiceGate"));
        Assert.True(guarded >= 0 && guarded < submit, "Apply must restore the weak spot before it submits the hit.");
    }
}
