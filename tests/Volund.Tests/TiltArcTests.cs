using Volund.Scenarios.Framework;

namespace Volund.Tests;

/// <summary>The tilt comparison credit.outage-unchanged makes between its passes (tests/Volund.Scenarios/Framework/TiltArc.cs).</summary>
public sealed class TiltArcTests
{
    private const double Arc = 0.01, Step = 1.0;

    /// <summary>A rotation of <paramref name="degrees"/> about the unit axis (x, y, z), as x, y, z, w.</summary>
    private static double[] About(double x, double y, double z, double degrees)
    {
        double half = degrees * Math.PI / 360.0, s = Math.Sin(half);
        return new[] { x * s, y * s, z * s, Math.Cos(half) };
    }

    [Fact]
    public void OneAgainstNinetyAboutOneAxisFails()
    {
        var problems = TiltArc.Check(About(1, 0, 0, 1), About(1, 0, 0, 90), Arc, Step, out _);
        Assert.Single(problems);
        Assert.Contains("above 1", problems[0]);
    }

    [Fact]
    public void TheArcAloneDoesNotSeparateOneFromNinety()
    {
        // The comparison before the bound: these two lie on one arc, so the arc residual passes them.
        Assert.Empty(TiltArc.Check(About(1, 0, 0, 1), About(1, 0, 0, 90), Arc, double.PositiveInfinity, out _));
    }

    [Fact]
    public void EqualTiltsPass()
    {
        Assert.Empty(TiltArc.Check(About(0, 0, 1, 3), About(0, 0, 1, 3), Arc, Step, out _));
    }

    [Fact]
    public void TiltsOnOneArcWithinAStepPass()
    {
        Assert.Empty(TiltArc.Check(About(1, 0, 0, 2), About(1, 0, 0, 2.5), Arc, Step, out _));
    }

    [Fact]
    public void TiltsAboutTwoAxesFailTheArc()
    {
        var problems = TiltArc.Check(About(1, 0, 0, 0.5), About(0, 0, 1, 0.5), Arc, Step, out _);
        Assert.Single(problems);
        Assert.Contains("not on one arc", problems[0]);
    }
}
