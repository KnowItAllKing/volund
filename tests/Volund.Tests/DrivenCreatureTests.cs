using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class DrivenCreatureTests
{
    private static readonly string[] SpeedIds = ["_forwardSpeed", "_sidewaySpeed", "_turnSpeed"];

    [Fact]
    public void EveryCommandRestsTheAnimation()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var write = Creature(dll, "Write");
        var code = BranchWalk.WithoutNops(write);
        ReachedOnEveryWay(write, code, Call(code, "RestAnimation"));
    }

    [Fact]
    public void EveryCommandForgetsTheSpotOnTheDeckWhereItsFieldResolved()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var write = Creature(dll, "Write");
        var code = BranchWalk.WithoutNops(write);
        int resolved = Call(code, "get_Resolved");
        Assert.Equal("ldsfld LastAttachBody", Describe(code[resolved - 1]));
        ReachedOnEveryWay(write, code, resolved);

        int forget = BranchWalk.Land(code, resolved + 1, true), rest = BranchWalk.Land(code, resolved + 1, false);
        Assert.Equal(new[] { "ldsfld DeckAnchor", "ldarg.0", "ldfld _character", "ldnull", "callvirt Set" },
            code.Skip(forget).Take(rest - forget).Select(Describe));
        Assert.Equal(new[] { "ldarg.0", "call RestAnimation", "ret" }, code.Skip(rest).Select(Describe));
    }

    [Fact]
    public void RestingWritesEachParameterThatHasAnId()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var code = BranchWalk.WithoutNops(Creature(dll, "RestAnimation"));
        int missing = Call(code, "op_Equality");
        Assert.Equal(new[] { "ldarg.0", "ldfld _animation", "ldnull", "call op_Equality" }, code.Take(missing + 1).Select(Describe));
        Assert.Equal(Code.Ret, code[BranchWalk.Land(code, missing + 1, true)].OpCode.Code);

        int at = BranchWalk.Land(code, missing + 1, false);
        foreach (string id in SpeedIds)
            at = GuardedWrite(code, at, id, ["ldsfld SetFloat", "callvirt get_Call", "ldarg.0", "ldfld _animation", $"ldsflda {id}", "call get_Value",
                "ldc.r4 0", "callvirt Invoke"]);
        at = GuardedWrite(code, at, "_onGround", ["ldsfld SetBool", "callvirt get_Call", "ldarg.0", "ldfld _animation", "ldsflda _onGround", "call get_Value",
            "ldsfld Ground", "callvirt get_Call", "ldarg.0", "ldfld _character", "callvirt Invoke", "callvirt Invoke"]);
        Assert.Equal(code.Count - 1, at);
        Assert.Equal(Code.Ret, code[at].OpCode.Code);
    }

    [Fact]
    public void AnIdIsReadOnlyThroughEntriesThatResolved()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var code = BranchWalk.WithoutNops(Bodies(dll, "ParameterId"));
        Assert.Equal(new[] { "ldsfld AnimatorGetHash", "callvirt get_Resolved" }, code.Take(2).Select(Describe));
        int setter = BranchWalk.Land(code, 2, true);
        Assert.Equal(new[] { "ldarg.1", "callvirt get_Resolved" }, code.Skip(setter).Take(2).Select(Describe));
        int usable = BranchWalk.Land(code, setter + 2, true);
        Assert.Equal(new[] { "ldarg.0", "call Usable" }, code.Skip(usable).Take(2).Select(Describe));
        int read = BranchWalk.Land(code, usable + 2, true);
        Assert.Equal(new[] { "ldsfld Hash", "callvirt get_Call", "ldarg.0", "callvirt get_Key", "callvirt Invoke", "newobj .ctor" },
            code.Skip(read).Take(6).Select(Describe));
        foreach (int answer in new[] { 2, setter + 2, usable + 2 })
            Assert.Equal("initobj Nullable`1", Describe(code[BranchWalk.Land(code, answer, false) + 1]));
    }

    [Fact]
    public void EveryClaimReadsTheIdsAgain()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var claim = BranchWalk.WithoutNops(Bodies(dll, "Claim"));
        int granted = BranchWalk.Land(claim, Call(claim, "Claim") + 1, true);
        Assert.Equal("call ReadParameterIds", Describe(claim[granted]));

        var code = BranchWalk.WithoutNops(Bodies(dll, "ReadParameterIds"));
        Assert.Equal(new[]
        {
            "ldsfld ForwardSpeed", "ldsfld AnimatorSetFloat", "call ParameterId", "stsfld _forwardSpeed",
            "ldsfld SidewaySpeed", "ldsfld AnimatorSetFloat", "call ParameterId", "stsfld _sidewaySpeed",
            "ldsfld TurnSpeedParam", "ldsfld AnimatorSetFloat", "call ParameterId", "stsfld _turnSpeed",
            "ldsfld OnGround", "ldsfld AnimatorSetBool", "call ParameterId", "stsfld _onGround", "ret",
        }, code.Select(Describe));
    }

    [Fact]
    public void ACreatureWithoutAReadableAnimatorIsStillBuilt()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var code = BranchWalk.WithoutNops(Creature(dll, ".ctor"));
        int entry = code.IndexOf(Assert.Single(code, i => Describe(i) == "ldsfld ZAnim"));
        Assert.Equal("callvirt get_Resolved", Describe(code[entry + 1]));
        Assert.Equal(new[] { "ldsfld Animation", "ldarg.1", "callvirt Get" },
            code.Skip(BranchWalk.Land(code, entry + 2, true)).Take(3).Select(Describe));
        int none = BranchWalk.Land(code, entry + 2, false);
        Assert.Equal(new[] { "ldnull", "stfld _animation" }, code.Skip(none).Take(2).Select(Describe));
    }

    [Theory]
    [InlineData("Animation", "ZAnim")]
    [InlineData("Hash", "AnimatorGetHash")]
    [InlineData("SetFloat", "AnimatorSetFloat")]
    [InlineData("SetBool", "AnimatorSetBool")]
    [InlineData("DeckAnchor", "LastAttachBody")]
    public void EachBindingUsesItsOwnEntry(string field, string entry)
    {
        using var dll = CallbackDisciplineTests.Volund();
        var code = BranchWalk.WithoutNops(Bodies(dll, ".cctor"));
        int set = code.IndexOf(Assert.Single(code, i => Describe(i) == "stsfld " + field));
        Assert.Equal("ldsfld " + entry, Describe(code[set - 2]));
    }

    [Theory]
    [InlineData("SetFloat", "Creature::RestAnimation")]
    [InlineData("SetBool", "Creature::RestAnimation")]
    [InlineData("Animation", "Creature::.ctor")]
    [InlineData("RestAnimation", "Creature::Write")]
    [InlineData("ReadParameterIds", "CreatureBodies::Claim")]
    [InlineData("DeckAnchor", "Creature::Write")]
    public void NothingElseTouchesTheAnimationOrTheSpot(string member, string user)
    {
        using var dll = CallbackDisciplineTests.Volund();
        Assert.Equal(new[] { user }, Users(dll, member));
    }

    private static int GuardedWrite(List<Instruction> code, int at, string id, string[] write)
    {
        Assert.Equal(new[] { "ldsflda " + id, "call get_HasValue" }, code.Skip(at).Take(2).Select(Describe));
        int first = BranchWalk.Land(code, at + 2, true), next = BranchWalk.Land(code, at + 2, false);
        Assert.Equal(write, code.Skip(first).Take(next - first).Select(Describe));
        return next;
    }

    private static void ReachedOnEveryWay(MethodDefinition method, List<Instruction> code, int at)
    {
        Assert.Empty(method.Body.ExceptionHandlers);
        Assert.All(code.Take(at), i =>
        {
            Assert.False(i.OpCode.FlowControl is FlowControl.Return or FlowControl.Throw, "a way ends before " + Describe(code[at]));
            Assert.All(BranchWalk.Targets(code, i), target => Assert.True(target <= at, "a branch passes over " + Describe(code[at])));
        });
    }

    private static TypeDefinition Owner(ModuleDefinition dll) => dll.GetType("Volund.Game.CreatureBodies");

    private static MethodDefinition Bodies(ModuleDefinition dll, string name) => Assert.Single(Owner(dll).Methods, m => m.Name == name);

    private static MethodDefinition Creature(ModuleDefinition dll, string name) =>
        Assert.Single(Owner(dll).NestedTypes.Single(t => t.Name == "Creature").Methods, m => m.Name == name);

    private static string[] Users(ModuleDefinition dll, string member) =>
        dll.GetTypes().Where(t => t == Owner(dll) || t.DeclaringType == Owner(dll)).SelectMany(t => t.Methods)
            .Where(m => m.HasBody && m.Body.Instructions.Any(i => i.OpCode.Code != Code.Stsfld && i.Operand is MemberReference used &&
                used.Name == member && (used.DeclaringType.Name is "CreatureBodies" or "Creature")))
            .Select(m => m.DeclaringType.Name + "::" + m.Name).ToArray();

    private static int Call(List<Instruction> code, string name) =>
        code.IndexOf(Assert.Single(code, i => i.Operand is MethodReference m && m.Name == name));

    private static string Describe(Instruction i) => i.Operand switch
    {
        MemberReference m => $"{i.OpCode} {m.Name}",
        float value => $"{i.OpCode} {value}",
        _ => i.OpCode.ToString(),
    };
}
