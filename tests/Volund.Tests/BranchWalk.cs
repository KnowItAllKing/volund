using Mono.Cecil.Cil;

namespace Volund.Tests;

internal static class BranchWalk
{
    internal static List<Instruction> WithoutNops(Mono.Cecil.MethodDefinition method) =>
        method.Body.Instructions.Where(i => i.OpCode.Code != Code.Nop).ToList();

    internal static int Index(List<Instruction> code, Instruction target)
    {
        while (target.OpCode.Code == Code.Nop) target = target.Next;
        return code.IndexOf(target);
    }

    /// <summary>Runs the constant, null-check and branch instructions from <paramref name="start"/> with <paramref name="top"/>
    /// on the stack (true for a reference that is not null), and returns the index of the first instruction that is not one of
    /// them.</summary>
    internal static int Land(List<Instruction> code, int start, bool top)
    {
        var stack = new Stack<bool>();
        stack.Push(top);
        var locals = new Dictionary<int, bool>();
        int at = start;
        for (int steps = 0; steps < code.Count; steps++)
        {
            var i = code[at];
            switch (i.OpCode.Code)
            {
                case Code.Ldc_I4_0: stack.Push(false); break;
                case Code.Ldc_I4_1: stack.Push(true); break;
                case Code.Ldnull when code[at + 1].OpCode.Code == Code.Cgt_Un: at++; break;
                case Code.Ldnull when code[at + 1].OpCode.Code == Code.Ceq: stack.Push(!stack.Pop()); at++; break;
                case Code.Ceq when stack.Count >= 2: stack.Push(stack.Pop() == stack.Pop()); break;
                case Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3 or Code.Stloc_S or Code.Stloc when stack.Count >= 1:
                    locals[Local(i)] = stack.Pop(); break;
                case Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3 or Code.Ldloc_S or Code.Ldloc when locals.ContainsKey(Local(i)):
                    stack.Push(locals[Local(i)]); break;
                case Code.Br or Code.Br_S: at = Index(code, (Instruction)i.Operand); continue;
                case Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S when stack.Count >= 1:
                    bool value = stack.Pop();
                    bool onTrue = i.OpCode.Code is Code.Brtrue or Code.Brtrue_S;
                    if (value == onTrue) { at = Index(code, (Instruction)i.Operand); continue; }
                    break;
                default: return at;
            }
            at++;
        }
        return at;
    }

    internal static IEnumerable<int> Targets(List<Instruction> code, Instruction i) => i.Operand switch
    {
        Instruction target => [Index(code, target)],
        Instruction[] targets => targets.Select(t => Index(code, t)),
        _ => [],
    };

    internal static int Local(Instruction i) => i.OpCode.Code switch
    {
        Code.Stloc_0 or Code.Ldloc_0 => 0,
        Code.Stloc_1 or Code.Ldloc_1 => 1,
        Code.Stloc_2 or Code.Ldloc_2 => 2,
        Code.Stloc_3 or Code.Ldloc_3 => 3,
        _ => ((VariableDefinition)i.Operand).Index,
    };
}
