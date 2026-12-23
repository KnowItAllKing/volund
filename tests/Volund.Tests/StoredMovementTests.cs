using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Control;

namespace Volund.Tests;

public class StoredMovementTests
{
    [Fact]
    public void ADriveIsTakenOnce()
    {
        var player = new object();
        var stored = new StoredMovement();
        Assert.False(stored.Take(player));
        stored.Mark(player);
        stored.Mark(player);
        Assert.True(stored.Take(player));
        Assert.False(stored.Take(player));
        stored.Mark(player);
        Assert.True(stored.Take(player));
    }

    [Fact]
    public void OnlyTheDrivenPlayerTakesIt()
    {
        object player = new object(), other = new object();
        var stored = new StoredMovement();
        stored.Mark(player);
        Assert.False(stored.Take(other));
        Assert.True(stored.Take(player));
    }

    [Fact]
    public void ANewLocalPlayerDoesNotInheritIt()
    {
        object before = new object(), after = new object();
        var stored = new StoredMovement();
        stored.Mark(before);
        Assert.False(stored.Take(after));
        stored.Mark(after);
        Assert.False(stored.Take(before));
        Assert.True(stored.Take(after));
    }

    [Fact]
    public void OnlyTheDriveMarksAndOnlyTheWalkingPrefixTakes()
    {
        using var dll = CallbackDisciplineTests.Volund();
        Assert.Equal(new[] { "MotionDriver::ApplyDrive" }, Callers(dll, "Mark"));
        Assert.Equal(new[] { "MotionDriver::UpdateWalkingPrefix" }, Callers(dll, "Take"));
    }

    [Fact]
    public void EveryDriveThatWroteTheVelocityMarksItsPlayer()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var code = BranchWalk.WithoutNops(Driver(dll, "ApplyDrive"));
        int mark = Call(code, "Mark");
        Assert.Equal(new[] { "ldc.i4.1", "stsfld s_velocityWritten", "ldsflda s_storedMovement", "ldarg.0", "call Mark" }, Before(code, mark, 5));
        Assert.All(code.Take(mark), i =>
        {
            Assert.NotEqual(Code.Ret, i.OpCode.Code);
            Assert.All(BranchWalk.Targets(code, i), target => Assert.True(target < mark, "a branch passes over the mark"));
        });
    }

    [Fact]
    public void TheWalkingPrefixDropsTheMovementOnEveryWayIntoTheGamesStep()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var prefix = Driver(dll, "UpdateWalkingPrefix");
        var code = BranchWalk.WithoutNops(prefix);
        int branch = Call(code, "Branch"), take = Call(code, "Take"), drop = Call(code, "DropRootMotion");
        Assert.All(code.Take(branch), i => Assert.Equal(FlowControl.Next, i.OpCode.FlowControl));

        int runs = BranchWalk.Land(code, branch + 1, true);
        Assert.Equal("__runOriginal", Argument(prefix, code[runs]));
        int asks = BranchWalk.Land(code, runs + 1, true);
        Assert.Equal(new[] { "ldsflda s_storedMovement", "ldarg.0", "call Take" }, code.Skip(asks).Take(3).Select(Describe));
        Assert.Equal(take, asks + 2);
        int drops = BranchWalk.Land(code, take + 1, true);
        Assert.Equal(new[] { "ldarg.0", "call DropRootMotion" }, code.Skip(drops).Take(2).Select(Describe));
        Assert.Equal(drop, drops + 1);

        foreach (int answer in new[] { branch, runs, take })
            Assert.Equal(Code.Ret, code[BranchWalk.Land(code, answer + 1, false)].OpCode.Code);
    }

    [Fact]
    public void DroppingWritesZeroOnlyWhereTheFieldResolved()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var code = BranchWalk.WithoutNops(Driver(dll, "DropRootMotion"));
        int set = Call(code, "Set"), resolved = Call(code, "get_Resolved");
        Assert.Equal("ldsfld RootMotion", Describe(code[resolved - 1]));
        Assert.True(resolved < set, "the field is checked before it is written");
        Assert.Equal(new[] { "ldsfld s_rootMotion", "ldarg.0", "call get_zero", "callvirt Set" }, Before(code, set, 4));
    }

    private static MethodDefinition Driver(ModuleDefinition dll, string name) =>
        Assert.Single(dll.GetType("Volund.Game.MotionDriver").Methods, m => m.Name == name);

    private static string[] Callers(ModuleDefinition dll, string name) => dll.GetTypes().SelectMany(t => t.Methods)
        .Where(m => m.HasBody && m.Body.Instructions.Any(i =>
            i.Operand is MethodReference { DeclaringType.Name: nameof(StoredMovement) } called && called.Name == name))
        .Select(m => m.DeclaringType.Name + "::" + m.Name).ToArray();

    private static int Call(List<Instruction> code, string name) =>
        code.IndexOf(Assert.Single(code, i => i.Operand is MethodReference m && m.Name == name));

    private static IEnumerable<string> Before(List<Instruction> code, int last, int count) =>
        code.Skip(last + 1 - count).Take(count).Select(Describe);

    private static string Argument(MethodDefinition method, Instruction i) => i.OpCode.Code switch
    {
        Code.Ldarg_0 => method.Parameters[0].Name,
        Code.Ldarg_1 => method.Parameters[1].Name,
        Code.Ldarg_2 => method.Parameters[2].Name,
        _ => i.ToString(),
    };

    private static string Describe(Instruction i) => i.Operand is MemberReference m ? $"{i.OpCode} {m.Name}" : i.OpCode.ToString();
}
