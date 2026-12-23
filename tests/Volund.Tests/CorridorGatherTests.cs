using System.Numerics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Bodies;

namespace Volund.Tests;

public class CorridorGatherTests
{
    private static readonly Vector3 Start = new(10, 2, -4), End = new(13, 2.5f, -1);
    private static readonly Vector3 Item = new(100, 30, -200);

    private static Vector3 Toward(float metres) => Item + new Vector3(metres, 0, 0);

    [Fact]
    public void AColumnThatReachesPastTheGatheredCapsuleGathersAgain()
    {
        const float radius = .5f, floor = .7f;
        var first = CorridorGather.Alone(Item, Item, radius);
        Assert.False(first.Covers(Toward(floor), 0));
        Assert.True(first.MustGather(Toward(.4f), Toward(.4f), radius, out var next));
        Assert.True(next.Covers(Toward(floor), 0));
    }

    [Fact]
    public void AWidenedGatherCoversTheFirstColumnAndTheNewOne()
    {
        var gathered = new CorridorGather(Start, End, .5f, .8f);
        var beside = Start + new Vector3(0, 0, .4f);
        Assert.True(gathered.MustGather(beside, End, .5f, out var wider));
        Assert.Equal((Start, End, .8f), (wider.Start, wider.End, wider.Depth));
        foreach (var column in new[] { Start, End, beside })
        {
            Assert.True(wider.Covers(column, .5f));
            Assert.False(wider.MustGather(column, column, .5f, out _));
        }
        Assert.InRange(wider.Margin, .5f, .9f);
        Assert.False(new CorridorGather(Start, End, wider.Margin - .01f, .8f).Covers(beside, .5f));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(-9876.543f, 5012.345f, 10240.77f)]
    [InlineData(.1f, .3f, .7f)]
    public void TheSameColumnNeverGathersAgain(float x, float y, float z)
    {
        var at = new Vector3(x, y, z);
        var landing = at + new Vector3(1.1f, -.3f, .7f);
        foreach (float radius in new[] { .1f, .33f, 1.7f })
        {
            var alone = CorridorGather.Alone(at, landing, radius);
            Assert.False(alone.MustGather(at, landing, radius, out _));
            var prepared = new CorridorGather(at, landing, radius, .9f);
            Assert.False(prepared.MustGather(at, landing, radius, out _));
            var beside = at + new Vector3(radius / 2, 0, radius / 2);
            if (prepared.MustGather(beside, landing, radius, out var wider))
                Assert.False(wider.MustGather(beside, landing, radius, out _));
            else Assert.Fail("a column beside the corridor needs a wider one");
        }
    }

    [Fact]
    public void AClearanceWiderThanTheGatheredMarginGathersAgain()
    {
        var gathered = new CorridorGather(Start, Start, .1f, 0);
        Assert.True(gathered.MustGather(Start, Start, 1f, out var wider));
        Assert.Equal(1f, wider.Margin);
        Assert.Equal((Start, Start, 0f), (wider.Start, wider.End, wider.Depth));
    }

    [Theory]
    [InlineData(.5f)]
    [InlineData(.2f)]
    [InlineData(float.NaN)]
    public void AClearanceWithinTheGatheredMarginReusesIt(float radius)
    {
        Assert.False(new CorridorGather(Start, End, .5f, .3f).MustGather(Start, End, radius, out _));
    }

    [Fact]
    public void AColumnFarAwayGetsItsOwnGather()
    {
        var gathered = new CorridorGather(Start, End, .5f, .3f);
        foreach (var (at, landing) in new[] { (Item, Item), (Start, Item), (Item, End) })
        {
            Assert.True(gathered.MustGather(at, landing, .25f, out var own));
            Assert.True(own.Is(CorridorGather.Alone(at, landing, .25f)));
            Assert.Equal((at, landing, .25f, 0f), (own.Start, own.End, own.Margin, own.Depth));
        }
        Assert.False(gathered.Is(CorridorGather.Alone(Start, End, .5f)));
    }

    [Fact]
    public void ACorridorWithADepthCoversWhatItsCapsuleHolds()
    {
        const float margin = .3f, depth = 1f;
        var gathered = new CorridorGather(Start, End, margin, depth);
        Assert.Equal(margin + depth / 2, gathered.Radius);
        Assert.Equal(Start - new Vector3(0, depth / 2, 0), gathered.AxisStart);
        Assert.Equal(End - new Vector3(0, depth / 2, 0), gathered.AxisEnd);
        var side = Vector3.Normalize(Vector3.Cross(End - Start, Vector3.UnitY));
        foreach (var end in new[] { Start, End })
        {
            Assert.True(gathered.Covers(end, margin));
            Assert.True(gathered.Covers(end - Vector3.UnitY * depth, margin));
            Assert.True(gathered.Covers(end + side * margin, 0));
            Assert.False(gathered.Covers(end - Vector3.UnitY * (depth + margin + .01f), 0));
            Assert.False(gathered.Covers(end + Vector3.UnitY * (margin + .01f), 0));
        }
        var corner = new Vector3(Start.X - margin, Start.Y + margin, Start.Z - margin);
        Assert.False(gathered.Covers(corner, 0));
        Assert.False(gathered.Covers(new Vector3(float.NaN, 0, 0), 0));
        Assert.True(gathered.MustGather(corner, corner, .1f, out var wider));
        Assert.Equal((Start, End, depth), (wider.Start, wider.End, wider.Depth));
        Assert.True(wider.Covers(corner, .1f));
    }

    [Theory]
    [InlineData(.5f, true)]
    [InlineData(.04f, true)]
    [InlineData(.02f, false)]
    public void ASupportRayIsCoveredFromAboveThePointToItsDepth(float margin, bool covered)
    {
        var gathered = new CorridorGather(Start, End, margin, 1);
        Assert.Equal(covered, gathered.CoversRay(Start, 1));
        Assert.Equal(covered, gathered.CoversRay(End, .5f));
        Assert.False(gathered.CoversRay(Start, 1.01f + margin));
        Assert.False(gathered.CoversRay(Start + new Vector3(-.6f - margin, 0, 0), .5f));
    }

    [Fact]
    public void AfterAClearanceTheGroundUnderAFloorIsNotCovered()
    {
        var clearance = CorridorGather.Alone(Item, Item, .5f);
        Assert.True(clearance.CoversRay(Item, .4f));
        Assert.False(clearance.CoversRay(Item, 1));
        Assert.False(clearance.CoversRay(Toward(1.5f), 1));
        Assert.False(clearance.CoversStrip(Toward(1.5f), Toward(1.5f), .1f, Item.Y - .3f));
    }

    [Fact]
    public void AStripIsCoveredFromItsTopToTheLowestGround()
    {
        const float depth = 1;
        var gathered = new CorridorGather(Start, End, .3f, depth);
        Assert.True(gathered.CoversStrip(Start, End, .3f, End.Y - depth));
        Assert.True(gathered.CoversStrip(Start, End, .3f, End.Y));
        Assert.False(gathered.CoversStrip(Start, End, .3f, Start.Y - depth - .1f));
        Assert.False(gathered.CoversStrip(Start, End, .4f, End.Y - .1f - depth));
        Assert.False(gathered.CoversStrip(Start, End + (End - Start), .3f, End.Y - .5f));
        Assert.False(gathered.CoversStrip(Start - (End - Start), End, .3f, Start.Y - .5f));
    }

    private static MethodDefinition Loose(ModuleDefinition dll, string name) =>
        dll.GetType("Volund.Game.LooseBodies/Loose").Methods.Single(m => m.Name == name && !m.Parameters.Any(p => p.Name == "margin"));

    [Theory]
    [InlineData("DrySupport", "CoversRay", "HasStaticAt")]
    [InlineData("TryLandingFloor", "CoversStrip", "_details")]
    [InlineData("LiquidLevel", "Covers", "_details")]
    public void EachAnswerFromTheListAsksForCoverageFirst(string query, string coverage, string list)
    {
        using var dll = CallbackDisciplineTests.Volund();
        var code = BranchWalk.WithoutNops(Loose(dll, query));
        int asked = code.IndexOf(Assert.Single(code, i => i.Operand is MethodReference m && m.Name == coverage && m.DeclaringType.Name == "CorridorGather"));
        int read = code.FindIndex(i => i.Operand is MemberReference m && m.Name == list);
        Assert.InRange(asked, 0, read);
        var uncovered = code.Skip(BranchWalk.Land(code, asked + 1, false)).TakeWhile(i => i.OpCode.Code != Code.Ret);
        Assert.DoesNotContain(uncovered, i => i.Operand is MemberReference m && m.Name == list);
    }

    [Fact]
    public void AClearanceGathersWhatItLacksBeforeItReadsTheList()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var code = dll.GetType("Volund.Game.LooseBodies/Loose").Methods.Single(m => m.Name == "Clearance" && m.IsPrivate).Body.Instructions.ToList();
        int asked = code.FindIndex(i => i.Operand is MethodReference { Name: "MustGather", DeclaringType.Name: "CorridorGather" });
        var gathers = code.Select((i, at) => (i, at)).Where(p => p.i.Operand is MethodReference { Name: "Gather" }).Select(p => p.at).ToList();
        int own = code.FindIndex(i => i.Operand is MethodReference { Name: "Is", DeclaringType.Name: "CorridorGather" });
        int read = code.FindIndex(i => i.Operand is FieldReference { Name: "_details" });
        Assert.Equal(3, gathers.Count);
        Assert.True(gathers[0] < asked && asked < gathers[1] && gathers[1] < own && own < gathers[2] && gathers[2] < read);
        Assert.Contains(code.Skip(gathers[1]).Take(own - gathers[1]), i => i.Operand is FieldReference { Name: "_count" });
    }

    [Fact]
    public void TheGatheredCapsuleIsTheOneGivenToTheQuery()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var used = Loose(dll, "Gather").Body.Instructions.SkipWhile(i => i.Operand is not FieldReference { Name: "Nearby" })
            .Select(i => i.Operand).OfType<MethodReference>().Where(m => m.DeclaringType.Name == "CorridorGather").Select(m => m.Name);
        Assert.Equal(new[] { "get_AxisStart", "get_AxisEnd", "get_Radius" }, used);
    }
}
