using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

/// <summary>
/// No 1.0.32 client sends "PlayerID": it writes its player ID on its own character (Player.SetPlayerID), and the
/// server reads it there, from the character that connection owns, or reports 0. The game's object type cannot be built outside Unity (its type initializer calls the
/// engine), so these read the built adapter; Volund.Testing.Tests runs the same rule on the kit's server.
/// </summary>
public class ReportedPlayerIdTests
{
    private static MethodDefinition Method(string type, string name, Func<MethodDefinition, bool> pick) =>
        Assert.Single(CallbackDisciplineTests.Volund().GetType(type).Methods, m => m.Name == name && m.HasBody && pick(m));

    private static bool Reads(Instruction i, string field) =>
        i.OpCode == OpCodes.Ldfld && ((FieldReference)i.Operand).Name == field;

    private static bool Calls(Instruction i, string type, string name) =>
        i.Operand is MethodReference r && r.DeclaringType.FullName == type && r.Name == name;

    private static List<Instruction> RemoteIdentity() => Method("Volund.Game.PeerNetwork", "Identify",
        m => m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "ZNetPeer").Body.Instructions.ToList();

    [Fact]
    public void ARemotePeersIdComesFromTheCharacterOfThatPeer()
    {
        var code = RemoteIdentity();
        int call = code.FindIndex(i => Calls(i, "Volund.Game.BodyPeers", "Identify"));
        Assert.True(call > 0, "Identify(ZNetPeer) does not read the character through BodyPeers.Identify.");
        // Arguments: the current network, then this peer's own ID (the id field read from the peer argument).
        int sender = code.FindLastIndex(call, i => Reads(i, "id"));
        Assert.True(sender > 0 && code[sender + 1].OpCode == OpCodes.Ldarg_1, "The sender is not the identified peer's own ID.");
        Assert.Contains(code.Take(sender), i => Reads(i, "net"));
    }

    // ZNetPeer.m_playerID is set only by the "PlayerID" call, which no 1.0.32 client sends, and it takes any number with
    // no tie to an owned character. Volund never reads it or declares it: without an owned character the ID is 0.
    [Fact]
    public void ThePeerPlayerFieldIsNeverRead()
    {
        static IEnumerable<TypeDefinition> All(TypeDefinition t) => new[] { t }.Concat(t.NestedTypes.SelectMany(All));
        var uses = CallbackDisciplineTests.Volund().Types.SelectMany(All).SelectMany(t => t.Methods).Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions
                .Where(i => i.Operand is FieldReference { Name: "m_playerID" } || i.Operand is string text && text == "m_playerID")
                .Select(i => $"{m.FullName}: {i}"))
            .ToList();
        Assert.Empty(uses);
    }

    // A ready peer is identified with or without a character: after a join, on the respawn screen, after death. Only
    // the player ID reads zero then.
    [Fact]
    public void APeerWithoutACharacterIsStillIdentified()
    {
        var remote = RemoteIdentity();
        Assert.Single(remote, i => i.OpCode == OpCodes.Ret);
        Assert.DoesNotContain(remote, i => i.OpCode == OpCodes.Throw);
        var code = Method("Volund.Game.PeerNetwork", "Identify",
            m => m.Parameters.Count == 2 && m.Parameters[0].ParameterType.FullName == "System.Int64").Body.Instructions.ToList();
        Assert.DoesNotContain(code, i => Calls(i, "Volund.Game.BodyPeers", "Identify"));
        int inner = code.FindIndex(i => Calls(i, "Volund.Game.PeerNetwork", "Identify"));
        Assert.True(inner > 0, "Identify(long) does not build the identity from the ready peer.");
        var after = code.Skip(inner + 1).ToList();
        Assert.DoesNotContain(after, i => i.OpCode.FlowControl == FlowControl.Cond_Branch || i.OpCode == OpCodes.Ldc_I4_0);
        Assert.Contains(after, i => i.OpCode == OpCodes.Ldc_I4_1);
    }

    // BodyPeers.Identify keeps a character's ID only while the asking connection owns that character, so a client that
    // reports someone else's character, or one the server has not received, gives no ID.
    [Fact]
    public void OnlyACharacterTheSenderOwnsGivesAnId()
    {
        var code = Method("Volund.Game.BodyPeers", "Identify", m => m.Parameters.Count == 4).Body.Instructions.ToList();
        int owner = code.FindIndex(i => Calls(i, "Volund.Game.BodyWorld", "CurrentOwner"));
        int id = code.FindIndex(i => Calls(i, "Volund.Game.BodyWorld", "CharacterIdentity"));
        Assert.True(owner > 0 && id > owner, "The owner is not checked before the character's ID is read.");
        Assert.Equal(OpCodes.Ldarg_1, code[owner + 1].OpCode);
        // Equal owner: the character's ID. Any other owner: zero.
        var compare = code[owner + 2];
        var (same, other) = compare.OpCode == OpCodes.Beq || compare.OpCode == OpCodes.Beq_S ? ((Instruction)compare.Operand, compare.Next) :
            compare.OpCode == OpCodes.Bne_Un || compare.OpCode == OpCodes.Bne_Un_S ? (compare.Next, (Instruction)compare.Operand) :
            throw new Xunit.Sdk.XunitException($"The owner is compared with the sender by {compare}.");
        Assert.Equal(OpCodes.Ldc_I4_0, other.OpCode);
        Assert.True(code.IndexOf(same) <= id, $"An equal owner does not lead to the character's ID ({same}).");
    }

    // The game creates every object a client spawns under that client's session ID, which is the server's ID for the
    // connection. A character the sender owns but did not create (taken over through replicated ownership) gives no ID.
    [Fact]
    public void OnlyACharacterTheSenderCreatedGivesAnId()
    {
        var code = Method("Volund.Game.BodyPeers", "Identify", m => m.Parameters.Count == 4).Body.Instructions.ToList();
        int creator = code.FindIndex(i => i.OpCode == OpCodes.Ldsfld && ((FieldReference)i.Operand).Name == "Creator");
        int owner = code.FindIndex(i => Calls(i, "Volund.Game.BodyWorld", "CurrentOwner"));
        Assert.True(creator > 0 && creator < owner, "The creator is not checked before the owner.");
        int get = code.FindIndex(creator, i => i.Operand is MethodReference { Name: "Get" });
        Assert.True(get > creator && get < owner, "The creator is not read from the character.");
        Assert.Equal(OpCodes.Ldarg_1, code[get + 1].OpCode);
        var compare = code[get + 2];
        Assert.True(compare.OpCode == OpCodes.Bne_Un || compare.OpCode == OpCodes.Bne_Un_S,
            $"The creator is compared with the sender by {compare}.");
        Assert.Equal(OpCodes.Ldc_I4_0, ((Instruction)compare.Operand).OpCode);
    }
}
