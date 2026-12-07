using System.Numerics;
using Volund.Bodies;

namespace Volund.Tests;

public class CorridorGatherTests
{
    private static readonly Vector3 Start = new(10, 2, -4), End = new(13, 2.5f, -1);

    [Fact]
    public void AClearanceWiderThanTheGatheredMarginGathersAgain()
    {
        var gathered = new CorridorGather(Start, Start, .1f, 0);
        Assert.True(gathered.TryWiden(1f, out var wider));
        Assert.Equal(1f, wider.Margin);
    }

    [Theory]
    [InlineData(.5f)]
    [InlineData(.2f)]
    [InlineData(float.NaN)]
    public void AClearanceWithinTheGatheredMarginReusesIt(float radius)
    {
        Assert.False(new CorridorGather(Start, End, .5f, .3f).TryWiden(radius, out _));
    }

    [Fact]
    public void GatheringAgainKeepsTheCorridorEndsAndDepth()
    {
        var gathered = new CorridorGather(Start, End, .25f, .8f);
        Assert.True(gathered.TryWiden(.9f, out var wider));
        Assert.Equal(Start, wider.Start);
        Assert.Equal(End, wider.End);
        Assert.Equal(.8f, wider.Depth);
        Assert.Equal(.9f, wider.Margin);
    }
}
