using Volund.Contracts;
using Volund.Testing;
using Xunit.Abstractions;
using N = System.Numerics.Vector3;

namespace Volund.Testing.Tests;

public class FittedRetreatTests(ITestOutputHelper output)
{
    private static readonly FittedFootprintSettings Settings = new() { Radius = .2f, RayCount = 9,
        MaxResidual = .06f, RayDegrees = 50, Reach = 2.5f, Skin = .03f,
        DisplayDegreesPerSecond = 10, DisplayDegreesPerMetre = 15 };

    // The motion owner's independent two-facet probe. Its capsule has a 0.92 m lever.
    // Both fixtures use the actual intersections of the cast rays with the two planes.
    private static SurfaceFootprintKit Bend(float degrees, float start)
    {
        var face = N.Normalize(new N(0, MathF.Tan(degrees * MathF.PI / 180), 1));
        var body = new SurfaceFootprintKit { Center = new N(0, start, .92f), Normal = N.UnitZ };
        body.DiscContact = (_, origin, axis) =>
        {
            float a = origin.Z / axis.Z, b = N.Dot(origin, face) / N.Dot(axis, face);
            var first = origin - a * axis;
            var second = origin - b * axis;
            if (first.Y < 0 && (second.Y < 0 || (degrees > 0 ? a <= b : a >= b)))
                return new(first, N.UnitZ);
            return second.Y >= 0 ? new(second, face) : new(first, N.UnitZ);
        };
        return body;
    }

    [Theory]
    [InlineData(1f, 0f)]
    [InlineData(.5f, 0f)]
    [InlineData(.75f, 0f)]
    [InlineData(2f, 0f)]
    [InlineData(1f, 20f)]
    [InlineData(1f, 44f)]
    [InlineData(1f, 45f)]
    [InlineData(.5f, 45f)]
    public void ExactReversesAndBackInputAtRefusedEdgesPassTheOwnersSweep(float scale, float degrees)
    {
        int steps = 0, refusedReverse = 0, refusedAfterStep = 0;
        int edges = 0, refusedAtEdge = 0, refusedBackInput = 0, defaultSharpEdges = 0;
        int held = 0, refusedHold = 0;
        N BackInput(N reverse, N normal) => N.Transform(reverse * scale,
            System.Numerics.Quaternion.CreateFromAxisAngle(normal, degrees * MathF.PI / 180));
        float maxHold = 0;
        foreach (float bend in new[] { 5f, 10f, 15f, 19f, 24f, 28f, 35f, -10f, -19f, -28f })
        foreach (float step in new[] { .02f, .04f, .06f, .1f })
        foreach (float start in new[] { -.3f, -.25f, -.21f })
        foreach (float correction in new[] { 0f, .008f, -.008f, .02f })
        foreach (bool hold in new[] { false, true })
        {
            var p = Bend(bend, start);
            var settings = Settings;
            settings.RetraceStride = step;
            N Tangent(N n) => step * N.Normalize(N.UnitY - n * N.Dot(N.UnitY, n));
            bool Forecast(N delta) => p.SampleFitted(delta, Settings, .02f, out _, out _, out _) == SurfaceResult.Clear;
            bool Land(out N foot, out N n) => p.SampleFitted(default, Settings, .02f, out foot, out n, out _) == SurfaceResult.Clear;
            Assert.True(Land(out _, out var normal));
            for (int k = 0; k < 40; k++)
            {
                var forward = Tangent(normal);
                if (!Forecast(forward))
                {
                    if (correction != 0)
                    {
                        var nudge = correction * normal;
                        if (!Forecast(nudge)) break;
                        p.Center += nudge;
                        Assert.True(Land(out _, out normal));
                    }
                    edges++;
                    var raw = -Tangent(normal);
                    if (!Forecast(raw)) refusedAtEdge++; // The unadjusted input at an edge.
                    if (bend == 35 && step == .06f) defaultSharpEdges++;
                    if (!Forecast(p.Retrace(BackInput(raw, normal), settings))) refusedBackInput++;
                    break;
                }
                p.Center += forward;
                Assert.True(Land(out var foot, out normal));
                if (hold)
                {
                    var nudge = (.92f - N.Dot(p.Center - foot, normal)) * normal;
                    maxHold = MathF.Max(maxHold, nudge.Length());
                    if (nudge.Length() > .001f)
                    {
                        if (Forecast(nudge))
                        {
                            held++;
                            p.Center += nudge;
                            Assert.True(Land(out _, out normal));
                        }
                        else refusedHold++;
                    }
                }
                steps++;
                if (!Forecast(p.Retrace(BackInput(-forward, normal), settings))) refusedAfterStep++;
                if (!Forecast(-forward)) refusedReverse++; // Exact, unsnapped reverse of every clear forward step.
            }
        }
        output.WriteLine($"Exact reverses refused {refusedReverse}/{steps}; edge retreats refused {refusedAtEdge}/{edges}; " +
            $"walker refusals {refusedAfterStep}/{steps} after a clear step, {refusedBackInput}/{edges} at an edge; " +
            $"{defaultSharpEdges} sharp edges at 0.06 m; separation holds {held}, refused holds {refusedHold}, largest {maxHold:F4} m.");
        Assert.True(steps >= 35000 && edges >= 80 && held >= 3300 && maxHold > .06f);
        Assert.Equal(0, refusedReverse);
        Assert.Equal(0, refusedAtEdge);
        Assert.Equal(24, defaultSharpEdges);
        Assert.Equal(0, refusedBackInput);
        Assert.Equal(0, refusedAfterStep);
    }

    [Fact]
    public void BackAndStrafeFollowOneRestOnEitherDiagonalWhileFurtherTurnsKeepTheirHeading()
    {
        var p = Bend(0, -.2f);
        var step = N.UnitY * .08f;
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, Settings, .02f, out _, out _, out _));
        var start = p.Center;
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(step, Settings, .02f, out _, out _, out _));
        p.Center += step;
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, Settings, .02f, out _, out _, out _));
        foreach (float side in new[] { -1f, 1f })
        {
            foreach (float scale in new[] { .5f, .75f, 1f, 2f })
            {
                var diagonal = scale * .08f * N.Normalize(new N(side, -1, 0));
                Assert.Equal(start, p.Center + p.Retrace(diagonal, Settings));
            }
            var outside = .08f * N.Normalize(new N(side * 1.01f, -1, 0));
            Assert.Equal(outside, p.Retrace(outside, Settings));
        }
        Assert.Equal(step, p.Retrace(step, Settings));
        Assert.Equal(N.Zero, p.Retrace(N.Zero, Settings));
        Assert.Equal(N.UnitZ, p.Retrace(N.UnitZ, Settings));
    }

    [Fact]
    public void CorrectionsKeepTheIncomingCommandAndUnwindingACornerRestoresItsApproach()
    {
        var p = Bend(0, -.2f);
        bool Clear(N move) => p.SampleFitted(move, Settings, .02f, out _, out _, out _) == SurfaceResult.Clear;
        var right = new RestWalkCommand(System.Numerics.Vector2.UnitX, N.UnitY, N.UnitY);
        var up = new RestWalkCommand(System.Numerics.Vector2.UnitY, N.UnitY, N.UnitY);
        void Land(N move, RestWalkCommand command)
        {
            Assert.True(Clear(move));
            p.RecordWalk(command);
            p.Center += move;
            Assert.True(Clear(default));
        }
        Assert.True(Clear(default));
        Land(.06f * N.UnitX, right);
        Land(.06f * N.UnitY, up);
        var corner = p.Center;
        Land(.003f * N.UnitX, default);
        Assert.Equal(up.Axes, p.LastWalk.Axes);
        Assert.True(p.TryReturn(Settings, out var back));
        Assert.Equal(corner, p.Center + back);
        p.Ahead = SurfaceResult.Obstructed;
        Assert.False(Clear(back));
        p.Ahead = SurfaceResult.Clear;
        Land(back, default);
        Assert.Equal(up.Axes, p.LastWalk.Axes);
        Assert.True(p.TryReturn(Settings, out back));
        Land(back, default);
        Assert.Equal(right.Axes, p.LastWalk.Axes);
        p.ClearTrail();
        Assert.Equal(default, p.LastWalk.Axes);
        Assert.False(p.TryReturn(Settings, out _));
    }

    [Theory]
    [InlineData(0f, 1f)]
    [InlineData(1f, .5f)]
    public void TrailNeverSuppliesSupportOrClearance(float side, float scale)
    {
        var p = Bend(28, -.2f);
        bool Clear(N move) => p.SampleFitted(move, Settings, .02f, out _, out _, out _) == SurfaceResult.Clear;
        Assert.True(Clear(default));
        var from = p.Center;
        var step = N.UnitY * .06f;
        Assert.True(Clear(step));
        p.Center += step;
        Assert.Equal(SurfaceResult.Clear, p.SampleFitted(default, Settings, .02f, out _, out var normal, out _));
        var heading = N.Normalize(step - normal * N.Dot(step, normal));
        var input = N.Normalize(side * N.Cross(normal, heading) - heading);
        var back = p.Retrace(scale * step.Length() * input, Settings);
        Assert.Equal(from, p.Center + back);
        Assert.Equal(N.UnitX * .06f, p.Retrace(N.UnitX * .06f, Settings));
        var original = p.DiscContact;
        p.DiscContact = (i, origin, axis) => i == 0 ? new(default, default, SurfaceRefusal.NoSupport) : original(i, origin, axis);
        Assert.False(Clear(back));
        Assert.Equal(SurfaceRefusal.NoSupport, p.LastRefusal);
        p.DiscContact = original;
        p.DisplayClearance = _ => SurfaceRefusal.TurnBlocked;
        Assert.False(Clear(back));
        Assert.Equal(SurfaceRefusal.TurnBlocked, p.LastRefusal);
    }
}
