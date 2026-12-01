using System.Numerics;
using Volund.Contracts;
using Volund.Testing;
using R = Volund.Contracts.SurfaceRefusal;
using N = System.Numerics.Vector3;

namespace Volund.Testing.Tests;

public class FittedFootprintTests
{
    private static FittedFootprintSettings Settings => new() { Radius = .2f, RayCount = 9,
        MaxResidual = .06f, RayDegrees = 50, Reach = 2.5f, Skin = .03f,
        DisplayDegreesPerSecond = 10, DisplayDegreesPerMetre = 15 };
    private static N Tilt(float degrees) => Vector3.Transform(N.UnitZ,
        Quaternion.CreateFromAxisAngle(-N.UnitX, degrees * MathF.PI / 180));
    private static DiscContactKit Flat(N origin, N axis, N normal) =>
        new(origin - axis * (Vector3.Dot(origin, normal) / Vector3.Dot(axis, normal)), normal);
    private static SurfaceResult Sample(SurfaceFootprintKit p, N travel = default, float dt = .02f) =>
        p.SampleFitted(travel, Settings, dt, out _, out _, out _);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LeadingDiscRaysIdentifyAnOpenLipOrAWalkableRim(bool rim)
    {
        var p = new SurfaceFootprintKit();
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        p.DiscContact = (_, origin, axis) => origin.Y > .18f
            ? new DiscContactKit(origin, Tilt(55), rim ? R.None : R.NoSupport) : Flat(origin, axis, N.UnitZ);
        Assert.Equal(SurfaceResult.Missing, Sample(p, .05f * N.UnitY));
        Assert.Equal(R.SupportEndsAhead, p.LastRefusal);
    }

    [Fact]
    public void ALeadingNonWalkableCreaseRefusesTheFitWithoutOfferingALift()
    {
        var hinge = N.UnitY * .205f;
        var p = new SurfaceFootprintKit { DiscContact = (_, origin, axis) =>
        {
            var facet = origin.Y > hinge.Y ? Tilt(-68) : N.UnitZ;
            return new(hinge + Flat(origin - hinge, axis, facet).Point, facet);
        }};
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        Assert.Equal(SurfaceResult.Missing, Sample(p, .05f * N.UnitY));
        Assert.Equal(R.FitResidual, p.LastRefusal);
        Assert.True(p.LargestResidual > Settings.MaxResidual);
    }

    // The rightmost ray starts at x=0.200. A few millimetres to its right it sees
    // the steep adjacent facet. All nine original witnesses still lie on the first face.
    private static SurfaceFootprintKit AtFacetBoundary()
    {
        var hinge = N.UnitX * .201f;
        var side = N.Normalize(new N(2.5f, 0, 1));
        return new SurfaceFootprintKit { DiscContact = (_, origin, axis) =>
        {
            var facet = origin.X > hinge.X ? side : N.UnitZ;
            return new(hinge + Flat(origin - hinge, axis, facet).Point, facet);
        }};
    }

    [Fact]
    public void FailedForecastWithinTheSkinCannotBorrowTheRestWitnesses()
    {
        var p = AtFacetBoundary();
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        Assert.Equal(SurfaceResult.Missing, Sample(p, N.UnitX * .004f));
        Assert.Equal(R.FitRayAngle, p.LastRefusal);
    }

    [Fact]
    public void RestHoldsFor120JitterTicksOnTheOriginalWitnessesOnly()
    {
        var p = AtFacetBoundary();
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, Settings, .02f, out var foot, out var up, out _));
        for (int tick = 0; tick < 120; tick++)
        {
            p.Center = N.UnitX * (.003f + .001f * (tick % 4));
            Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, Settings, .02f, out var held, out var normal, out float separation));
            Assert.True(p.WorstRayDegrees > Settings.RayDegrees);
            Assert.Equal(foot, held);
            Assert.Equal(up, normal);
            Assert.Equal(0, separation);
        }
        p.CapsuleExtents += N.UnitY * .028f; // Six millimetres of displacement plus 28 mm of growth exceeds the skin.
        Assert.Equal(SurfaceResult.Missing, Sample(p));
        Assert.Equal(R.FitRayAngle, p.LastRefusal);
    }

    [Theory]
    [InlineData(-.20f, 0, R.SupportEndsAhead)] // Fixed terrain visible behind the rock.
    [InlineData(0, 60, R.SupportEndsAhead)]    // Adjoining walkable rim.
    [InlineData(0, 0, R.DifferentSupportGroup)]
    [InlineData(.15f, 60, R.DifferentSupportGroup)]
    public void AForeignLeadingHitCanOnlyRequestALandingCheck(float depth, float slope, R reason)
    {
        var p = new SurfaceFootprintKit { DiscContact = (_, origin, axis) => origin.Y > .205f
            ? new DiscContactKit(new N(origin.X, origin.Y, depth), Tilt(slope), R.DifferentSupportGroup)
            : Flat(origin, axis, N.UnitZ) };
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        Assert.Equal(SurfaceResult.Missing, Sample(p, N.UnitY * .05f));
        Assert.Equal(reason, p.LastRefusal);
        p.Center += N.UnitY * .05f;
        Assert.Equal(SurfaceResult.Missing, Sample(p));
        Assert.Equal(R.DifferentSupportGroup, p.LastRefusal);
    }

    [Theory]
    [InlineData("middle gap", R.NoSupport)]
    [InlineData("other group", R.DifferentSupportGroup)]
    [InlineData("recess", R.FitResidual)]
    [InlineData("back", R.FitRayAngle)]
    [InlineData("opposed", R.FitRayAngle)]
    [InlineData("steep side facet", R.FitRayAngle)]
    public void InteriorFailuresNeverOfferALift(string shape, R reason)
    {
        var p = new SurfaceFootprintKit();
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        p.DiscContact = (i, pt, axis) =>
        {
            var hit = Flat(pt, axis, N.UnitZ);
            if (shape == "opposed" && i == 2) return new(hit.Point, Tilt(48));
            if (i != 0) return hit;
            return shape switch {
                "middle gap" => new(default, default, R.NoSupport),
                "other group" => new(pt, N.UnitZ, R.DifferentSupportGroup),
                "recess" => new(hit.Point - N.UnitZ * .15f, N.UnitZ),
                "opposed" => new(hit.Point, Tilt(-48)),
                "back" => new(pt, -N.UnitZ),
                _ => new(hit.Point, Tilt(-68))
            };
        };
        Assert.Equal(SurfaceResult.Missing, Sample(p, N.UnitY * .06f));
        Assert.Equal(reason, p.LastRefusal);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public void ADiscSpanningTwoFacetsThirtySixDegreesApartHasARealFit(int count)
    {
        var settings = Settings;
        settings.RayCount = count;
        var p = new SurfaceFootprintKit { DiscContact = (_, origin, axis) =>
            Flat(origin, axis, Tilt(origin.Y >= 0 ? 18 : -18)) };
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, settings, 0, out _, out var proof, out _));
        Assert.True(N.Dot(proof, N.UnitZ) > .98f);
        Assert.Equal(count, p.RaysHit);
        Assert.InRange(p.LargestResidual, .005f, settings.MaxResidual);
    }

    [Fact]
    public void DisplayLagCannotBypassTheCapsuleTurnBudget()
    {
        var p = new SurfaceFootprintKit { TurnLever = 2 };
        var settings = Settings;
        settings.Skin = .005f;
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, settings, 0, out _, out _, out _));
        p.DiscContact = (_, pt, axis) => Flat(pt, axis, Tilt(15));
        Assert.Equal(SurfaceResult.Obstructed, p.SampleFitted(N.UnitX * .06f, settings, 0, out _, out _, out _));
        Assert.Equal(R.TurnBudget, p.LastRefusal);
    }

    [Fact]
    public void ProposedPoseAcrossAParallelLedgeFailsContinuity()
    {
        var p = new SurfaceFootprintKit();
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        p.DiscContact = (_, pt, _) => new(new N(pt.X, pt.Y, .1f), N.UnitZ);
        Assert.Equal(SurfaceResult.Missing, Sample(p, N.UnitX * .1f));
        Assert.Equal(R.FootDiscontinuity, p.LastRefusal);
    }

    [Fact]
    public void RetreatFromARefusedEdgeAfterASeparationCorrection()
    {
        // Three joined facets of one rock, z = slope*x + intercept. The capsule is
        // 0.92 m out from the rock, so changing the cast axis moves the measured foot.
        var p = new SurfaceFootprintKit { Center = new N(.442f, 0, .92f), Normal = N.Normalize(new N(.64f, 0, 1)) };
        p.DiscContact = (_, origin, axis) =>
        {
            float nearest = float.PositiveInfinity;
            DiscContactKit hit = new(default, default, R.NoSupport);
            void Facet(float left, float right, float slope, float intercept)
            {
                float t = (origin.Z - slope * origin.X - intercept) / (axis.Z - slope * axis.X);
                var point = origin - t * axis;
                if (t >= 0 && t < nearest && point.X >= left && point.X < right)
                {
                    nearest = t;
                    hit = new(point, N.Normalize(new N(-slope, 0, 1)));
                }
            }
            Facet(-10, 0, -.64f, 0);
            Facet(0, .49f, .08f, 0);
            Facet(.49f, 10, .5f, (.08f - .5f) * .49f);
            return hit;
        };
        var across = .06f * N.UnitX;
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        Assert.Equal(SurfaceResult.Clear, Sample(p, across));
        p.Center += across;
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, Settings, .02f, out _, out var n, out _));
        Assert.Equal(SurfaceResult.Missing, Sample(p, across));
        Assert.Equal(R.FaceAngle, p.LastRefusal);
        var correction = .008f * n;
        Assert.Equal(SurfaceResult.Clear, Sample(p, correction));
        p.Center += correction;
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, Settings, .02f, out var before, out n, out _));
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(-across, Settings, .02f, out var back, out var backNormal, out _));
        // Reusing the old axis changes this foot; the reverse still lands on its fresh forecast.
        Assert.True(N.Dot(n, backNormal) >= p.Alignment);
        Assert.True(MathF.Abs(N.Dot(back - before, backNormal)) < Settings.Skin);
        p.Center -= across;
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, Settings, .02f, out var landed, out var landedNormal, out _));
        Assert.Equal(back, landed);
        Assert.Equal(backNormal, landedNormal);
    }

    [Fact]
    public void ForecastAndRestCastIdenticalRaysOnATurnAndRejectInvalidLandings()
    {
        var p = new SurfaceFootprintKit();
        N normal = Tilt(12);
        var calls = new List<(N origin, N axis)>();
        bool bad = false;
        p.DiscContact = (i, origin, axis) =>
        {
            calls.Add((origin, axis));
            var hit = Flat(origin, axis, normal);
            return bad && i == 0 ? new(hit.Point, -normal) : hit;
        };
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        N step = N.UnitX * .06f;
        calls.Clear();
        Assert.Equal(SurfaceResult.Clear, Sample(p, step));
        var forecast = calls.ToArray();
        calls.Clear();
        p.Center += step;
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        Assert.Equal(forecast, calls);
        bad = true;
        Assert.Equal(SurfaceResult.Missing, Sample(p, step));
        var refused = p.LastRefusal;
        p.Center += step;
        Assert.Equal(SurfaceResult.Missing, Sample(p));
        Assert.Equal(refused, p.LastRefusal);
    }

    [Fact]
    public void TheSavedRayAxisAppliesOnlyWithinTheCombinedPositionAndSizeSkin()
    {
        var axes = new List<N>();
        N tilt = Tilt(12);
        var p = new SurfaceFootprintKit { DiscContact = (_, pt, axis) =>
        {
            axes.Add(axis);
            return Flat(pt, axis, tilt);
        }};
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        var step = N.UnitX * .004f;
        axes.Clear();
        Assert.Equal(SurfaceResult.Clear, Sample(p, step));
        Assert.All(axes, axis => Assert.Equal(N.UnitZ, axis));
        p.CapsuleExtents += N.UnitY * .028f;
        axes.Clear();
        Assert.Equal(SurfaceResult.Clear, Sample(p, step));
        Assert.All(axes, axis => Assert.True(N.Distance(tilt, axis) < .0001f));
        var forecast = axes.ToArray();
        p.Center += step;
        axes.Clear();
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        Assert.Equal(forecast, axes);
    }

    [Fact]
    public void ChangedWitnessesAllowAFreshFitButCannotHoldOverAHole()
    {
        var p = new SurfaceFootprintKit();
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        p.SupportRevision++;
        p.DiscContact = (_, pt, axis) => Flat(pt, axis, Tilt(6));
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        p.DiscContact = (_, _, _) => new(default, default, R.NoSupport);
        Assert.Equal(SurfaceResult.Missing, Sample(p));
    }

    [Fact]
    public void OnlyTheDisplayLagsAndItConvergesAtRestWithinItsRayBound()
    {
        var p = new SurfaceFootprintKit { Alignment = .15f };
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        N face = Tilt(62);
        p.DiscContact = (_, pt, axis) => Flat(pt, axis, face);
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, Settings, .02f, out _, out var proof, out _));
        Assert.True(N.Distance(proof, face) < .0001f);
        Assert.InRange(N.Dot(proof, p.DisplayNormal), MathF.Cos(50.01f * MathF.PI / 180), .99f);
        var before = p.DisplayNormal;
        p.Center += N.UnitX * .2f;
        Assert.Equal(SurfaceResult.Clear, Sample(p, dt: 0));
        Assert.InRange(MathF.Acos(N.Dot(p.DisplayNormal, before)) * 180 / MathF.PI, 2.99f, 3.01f);
        for (int i = 0; i < 60; i++) Assert.Equal(SurfaceResult.Clear, Sample(p, dt: .1f));
        Assert.True(N.Distance(p.DisplayNormal, proof) < .001f);
    }

    [Theory]
    [InlineData(true, false, 12, SurfaceResult.Clear)]
    [InlineData(true, true, 12, SurfaceResult.Obstructed)]
    [InlineData(false, false, 12, SurfaceResult.Obstructed)]
    [InlineData(true, false, 28, SurfaceResult.Obstructed)]
    public void OnlyRestCanKeepAClearPreviousDisplayWithinItsLag(bool actual, bool oldBlocked, int degrees, SurfaceResult expected)
    {
        var s = Settings;
        s.MaxDisplayLagDegrees = 22;
        var p = new SurfaceFootprintKit { Alignment = .8f };
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, s, 0, out _, out _, out _));
        var old = p.DisplayNormal;
        var face = Tilt(degrees);
        p.DiscContact = (_, origin, axis) => Flat(origin, axis, face);
        var checkedPoses = new List<N>();
        p.DisplayClearance = display =>
        {
            checkedPoses.Add(display);
            return display != old || oldBlocked ? R.DisplayBlocked : R.None;
        };
        var result = p.SampleFitted(actual ? default : .04f * N.UnitX, s, .1f, out _, out var proof, out _);
        Assert.Equal(expected, result);
        Assert.NotEqual(old, checkedPoses[0]);
        Assert.Equal(actual && degrees <= 22 ? 2 : 1, checkedPoses.Count);
        if (checkedPoses.Count == 2) Assert.Equal(old, checkedPoses[1]);
        if (result == SurfaceResult.Clear) Assert.True(N.Distance(proof, face) < .0001f);
        Assert.Equal(old, p.DisplayNormal);
    }

    [Theory]
    [InlineData(22, 50, 22)]
    [InlineData(35, 15, 15)]
    [InlineData(0, 50, 50)]
    public void DisplayLagIsClampedIndependentlyOfFacetAdmission(int lag, int ray, int expected)
    {
        var s = Settings;
        s.MaxDisplayLagDegrees = lag;
        s.RayDegrees = ray;
        var p = new SurfaceFootprintKit { Alignment = .1f };
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, s, 0, out _, out _, out _));
        p.DiscContact = (_, pt, axis) => Flat(pt, axis, Tilt(65));
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, s, 0, out _, out var proof, out _));
        Assert.InRange(MathF.Acos(N.Dot(proof, p.DisplayNormal)) * 180 / MathF.PI, expected - .01f, expected + .01f);
    }

    [Theory]
    [InlineData(9, 7, .02f, false, SurfaceResult.Clear)]
    [InlineData(6, 5, .02f, false, SurfaceResult.Clear)]
    [InlineData(9, 7, .04f, false, SurfaceResult.Missing)]
    [InlineData(9, 7, .02f, true, SurfaceResult.Missing)]
    [InlineData(9, 0, .02f, false, SurfaceResult.Missing)]
    [InlineData(5, 4, .02f, false, SurfaceResult.Missing)]
    public void TouchingGroundAtTheBaseCannotSupplyTheRockPlane(int count, int foreign, float depth, bool second, SurfaceResult expected)
    {
        var s = Settings;
        s.AllowAdjacentGround = true;
        s.RayCount = count;
        var face = Tilt(13);
        var p = new SurfaceFootprintKit { DiscContact = (i, origin, axis) =>
        {
            var rock = Flat(origin, axis, face);
            return i == foreign || second && i == 6
                ? new DiscContactKit(rock.Point + depth * axis, N.UnitY, R.DifferentSupportGroup) : rock;
        }};
        var result = p.SampleFitted(default, s, 0, out var foot, out var proof, out _);
        Assert.Equal(expected, result);
        Assert.Equal(R.DifferentSupportGroup, p.Rays[foreign].Contact);
        if (expected == SurfaceResult.Missing) { Assert.Equal(R.DifferentSupportGroup, p.LastRefusal); return; }
        Assert.True(N.Distance(face, proof) < .0001f && foot.Length() < .0001f);
        Assert.True(p.LargestResidual < .0001f && float.IsNaN(p.Rays[foreign].PlaneOffset));
        foreach (var travel in new[] { N.UnitY * .04f, -N.UnitY * .04f })
        {
            Assert.Equal(SurfaceResult.Clear, p.SampleFitted(travel, s, 0, out _, out var forecast, out _));
            p.Center += travel;
            Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, s, 0, out _, out var landed, out _));
            Assert.Equal(forecast, landed);
        }
    }

    [Theory]
    [InlineData(R.NotFixed, false, R.NotFixed)]
    [InlineData(R.DifferentSupportGroup, true, R.FitRayAngle)]
    public void GroundBesideARockMustBeFixedAndTheRemainingContactsMustProveTheFace(R ground, bool backFace, R expected)
    {
        var s = Settings;
        s.AllowAdjacentGround = true;
        var p = new SurfaceFootprintKit { DiscContact = (i, origin, axis) =>
        {
            var rock = Flat(origin, axis, N.UnitZ);
            if (i == 7) return new DiscContactKit(rock.Point, N.UnitY, ground);
            return i == 1 && backFace ? new DiscContactKit(rock.Point, -N.UnitZ) : rock;
        }};
        Assert.Equal(SurfaceResult.Missing, p.SampleFitted(default, s, 0, out _, out _, out _));
        Assert.Equal(expected, p.LastRefusal);
    }

    [Theory]
    [InlineData(.5f, .8660254f)] // Forward-facing 60-degree slope, too steep to stand on.
    [InlineData(.8660254f, -.5f)] // Walkable 30-degree slope facing away from the cast axis.
    public void CoplanarForeignGroundMustBeWalkableAndFaceTheRayAxis(float y, float z)
    {
        var s = Settings;
        s.AllowAdjacentGround = true;
        var foreignNormal = new N(0, y, z);
        var p = new SurfaceFootprintKit { DiscContact = (i, origin, axis) => i == 7
            ? new DiscContactKit(origin, foreignNormal, R.DifferentSupportGroup) : Flat(origin, axis, N.UnitZ) };
        Assert.Equal(SurfaceResult.Missing, p.SampleFitted(default, s, 0, out _, out _, out _));
        Assert.Equal(R.DifferentSupportGroup, p.FitRefusal);
        Assert.Equal(DiscRayPosition.Below, p.Rays[7].Position);
    }

    [Fact]
    public void ChangingBaseContactBetweenRestAndForecastRecastsAlongTheProvedPlane()
    {
        var settings = Settings;
        var slope = Tilt(12);
        var axisUsed = N.Zero;
        var p = new SurfaceFootprintKit { DiscContact = (index, origin, axis) =>
        {
            if (index == 0) axisUsed = axis;
            return Flat(origin, axis, slope);
        }};
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, settings, 0, out _, out var normal, out _));
        Assert.Equal(N.UnitZ, axisUsed);
        settings.AllowAdjacentGround = true;
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(.002f * N.UnitX, settings, 0, out _, out _, out _));
        Assert.True(N.Distance(axisUsed, normal) < 1e-5f);
    }

    [Fact]
    public void TheSameBaseContactRequiresExplicitOptInEvenAfterAnEarlierProof()
    {
        var s = Settings;
        Assert.False(s.AllowAdjacentGround);
        var p = new SurfaceFootprintKit { DiscContact = (i, origin, axis) => i == 7
            ? new DiscContactKit(origin, N.UnitY, R.DifferentSupportGroup) : Flat(origin, axis, N.UnitZ) };
        Assert.Equal(SurfaceResult.Missing, p.SampleFitted(default, s, 0, out _, out _, out _));
        Assert.Equal(R.DifferentSupportGroup, p.LastRefusal);
        s.AllowAdjacentGround = true;
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, s, 0, out _, out var proof, out _));
        Assert.Equal(N.UnitZ, proof);
        s.AllowAdjacentGround = false;
        Assert.Equal(SurfaceResult.Missing, p.SampleFitted(default, s, 0, out _, out _, out _));
        Assert.Equal(R.DifferentSupportGroup, p.LastRefusal);
    }

    [Fact]
    public void DiscDiagnosticsSeparateCastRefusalsFromFitAndClearance()
    {
        var p = new SurfaceFootprintKit();
        Assert.Equal(SurfaceResult.Clear, Sample(p));
        Assert.Equal(DiscRayPosition.Centre, p.Rays[0].Position);
        Assert.Equal(DiscRayPosition.Side, p.Rays[1].Position);
        Assert.Equal(DiscRayPosition.Below, p.Rays[7].Position);
        p.DiscContact = (i, origin, axis) => i == 3 ? new(default, default, R.NoSupport) : Flat(origin, axis, N.UnitZ);
        Assert.Equal(SurfaceResult.Missing, Sample(p, .03f * N.UnitY));
        Assert.Equal(R.SupportEndsAhead, p.FitRefusal);
        Assert.False(p.HasMeasuredPlane);
        Assert.Equal(8, p.RaysHit);
        Assert.Equal(9, p.Rays.Length);
        Assert.True(p.Rays[3].Leading && p.Rays[3].Position == DiscRayPosition.Above && p.Rays[3].Contact == R.NoSupport);
        Assert.False(p.Rays[7].Leading);
        p.DiscContact = null;
        p.DisplayClearance = _ => R.DisplayBlocked;
        Assert.Equal(SurfaceResult.Obstructed, Sample(p));
        Assert.True(p.HasMeasuredPlane);
        Assert.Equal(R.None, p.FitRefusal);
        Assert.Equal(0, p.Rays[1].NormalDegrees);
        p.SupportPresent = false;
        Assert.Equal(SurfaceResult.Missing, Sample(p));
        Assert.True(p.Rays.IsEmpty);
        Assert.False(p.HasMeasuredPlane);
        Assert.Equal(0, p.RaysHit);
    }
}
