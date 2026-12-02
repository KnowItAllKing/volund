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

        // The game adapter behind Peers.IsAdmin and the server's AskAdmin reply asks the rule with the guard's live status.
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
    }
}
