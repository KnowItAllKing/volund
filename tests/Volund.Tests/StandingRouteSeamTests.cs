using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Volund.Tests;

public class StandingRouteSeamTests
{
    [Fact]
    public void MeasureChecksTheSeamBetweenTwoTerrainTiles()
    {
        using var dll = CallbackDisciplineTests.Volund();
        var footprint = dll.GetType("Volund.Game.FixedSurface/Footprint");
        var route = footprint.NestedTypes.Single(t => t.Name == "StandingRoute");
        var code = route.Methods.Single(m => m.Name == "Measure").Body.Instructions.ToList();
        int seam = code.FindIndex(i => i.OpCode.FlowControl == FlowControl.Call && i.Operand is MethodReference m &&
            m.DeclaringType.FullName == footprint.FullName && m.Name == "Connected");
        Assert.True(seam >= 0, "Measure never calls Connected, so two terrain tiles count as one support without a seam test.");
        var tests = code.Take(seam).Where(i => i.OpCode == OpCodes.Isinst && ((TypeReference)i.Operand).FullName == "Heightmap").ToList();
        Assert.True(tests.Count >= 2, $"Measure reaches Connected after {tests.Count} terrain type tests, not on the two-terrain branch.");
    }
}
