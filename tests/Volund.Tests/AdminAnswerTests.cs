using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Net;

namespace Volund.Tests
{
    public class AdminAnswerTests
    {
        [Fact]
        public void ARemoteAnswerNeedsTheGuardAndTheHostsOwnDoesNot()
        {
            Assert.True(AdminAnswers.Decide(true, false, false));
            Assert.True(AdminAnswers.Decide(true, true, false));
            Assert.False(AdminAnswers.Decide(false, false, true));
            Assert.True(AdminAnswers.Decide(false, true, true));
            Assert.False(AdminAnswers.Decide(false, true, false));
        }

        [Fact]
        public void TheGameAdapterPassesTheGuardsStatusToTheRule()
        {
            var network = CallbackDisciplineTests.Volund().GetType("Volund.Game.PeerNetwork");
            var methods = network.Methods.Concat(network.NestedTypes.SelectMany(t => t.Methods)).Where(m => m.HasBody).ToList();
            var decide = Assert.Single(methods, m => m.Body.Instructions.Any(i => i.Operand is MethodReference r &&
                r.DeclaringType.FullName == "Volund.Net.AdminAnswers" && r.Name == "Decide"));
            var code = decide.Body.Instructions;
            int usable = code.ToList().FindIndex(i => i.Operand is MethodReference r && r.DeclaringType.FullName == "Volund.Api" && r.Name == "IsUsable");
            Assert.True(usable > 0, decide.FullName + " does not read a service status.");
            Assert.Equal("admin-list-guard", code[usable - 1].Operand as string);
            Assert.Contains("<Admin>", decide.FullName);
        }

        [Fact]
        public void TheOwnNumberIsAnAdminOnlyWithALocalPlayer()
        {
            var network = CallbackDisciplineTests.Volund().GetType("Volund.Game.PeerNetwork");
            var own = Assert.Single(network.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody && m.Name.Contains("<IsAdmin>")),
                m => m.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldfld && ((FieldReference)i.Operand).Name == "localPlayer"));
            var read = own.Body.Instructions.Single(i => i.OpCode == OpCodes.Ldfld && ((FieldReference)i.Operand).Name == "localPlayer").Next;
            Assert.True(read.Operand is MethodReference get && get.Name == "Get", $"localPlayer is read with {read}.");
            Assert.Equal(OpCodes.Ldnull, read.Next.OpCode);
            var compare = read.Next.Next;
            Assert.True(compare.Operand is MethodReference m && m.DeclaringType.FullName == "UnityEngine.Object" && m.Name == "op_Inequality",
                $"The local player is compared with null by {compare}.");
            var next = compare.Next;
            while (next.OpCode == OpCodes.Nop || next.OpCode == OpCodes.Br || next.OpCode == OpCodes.Br_S)
                next = next.OpCode == OpCodes.Nop ? next.Next : (Instruction)next.Operand;
            Assert.Equal(OpCodes.Ret, next.OpCode);
        }
    }
}
