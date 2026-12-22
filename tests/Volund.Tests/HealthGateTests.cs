using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class HealthGateTests
{
    private static readonly Dictionary<string, (string Reason, string GameCall)> Reviewed = new()
    {
        ["Health.EndHeal"] = ("Only puts a thread-static field back.", null),
        ["Health.RoutedStatus"] = ("Sets and puts back two thread-static fields around the game's own call.", "RoutedHit"),
        ["Health.DirectStatus"] = ("The game's own call follows the gated marking.", "Apply"),
        ["Health.SetupTomb"] = ("The game's own call precedes the gated copy.", "TombSetup"),
        ["Items.PickTarget"] = ("The game's own call answers when no plan does.", "Find"),
        ["Items.PickCell"] = ("Reads the plan's cell, or makes the game's own call.", "Slot"),
        ["RecordService.EnterLocalRoute"] = ("Only reads and sets a flag.", null),
        ["RecordService.ExitRoute"] = ("Only puts a flag back.", null),
    };

    private static string Name(MethodDefinition m) => m.DeclaringType.Name + "." + m.Name;

    [Fact]
    public void EveryMethodRunningInsideAForgivenCallCatchesItsOwnFault()
    {
        using var hooks = new HitHooks();
        var gates = new GateRules(hooks.Volund);
        var running = hooks.Running();
        var wrong = new List<string>();
        foreach (var (method, where) in running)
        {
            if (Reviewed.TryGetValue(Name(method), out var reviewed))
            {
                var game = reviewed.GameCall == null ? [] : GameCall(method, reviewed.GameCall);
                if (reviewed.GameCall != null && (game.Length != 2 || game.Any(i => GateRules.Caught(method, i))))
                    wrong.Add($"{Name(method)} must make the game's own call through {reviewed.GameCall} once, outside every catch");
                var escapes = gates.Escapes(method, fields: true, except: game);
                wrong.AddRange(escapes.Select(e => $"{Name(method)}, {where}, is reviewed as safe, but {e}"));
            }
            else if (!gates.HasGate(method)) wrong.Add($"{Name(method)}, {where}, has no gate");
            else if (gates.Escape(method) is { } escape) wrong.Add($"{Name(method)}, {where}, can throw outside its gate: {escape}");
        }
        wrong.AddRange(Reviewed.Keys.Except(running.Keys.Select(Name)).Select(n => n + " is reviewed, but runs in no forgiven call"));
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    private static Instruction[] GameCall(MethodDefinition method, string binding)
    {
        var code = method.Body.Instructions.ToList();
        var reads = code.Where(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference f && f.Name == binding).ToList();
        return reads.Count != 1 ? [] : code.SkipWhile(i => i != reads[0]).Where(i => i.Operand is MethodReference m &&
            (m.Name == "get_Call" && i.Previous == reads[0] || m.Name == "Invoke" && m.DeclaringType.Name.StartsWith("Action`", StringComparison.Ordinal)
                || m.Name == "Invoke" && m.DeclaringType.Name.StartsWith("Func`", StringComparison.Ordinal))).ToArray();
    }
}
