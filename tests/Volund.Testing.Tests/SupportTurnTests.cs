using System.Numerics;
using Volund.Contracts;
using Volund.Testing;

namespace Volund.Testing.Tests;

public class SupportTurnTests
{
    private const float Skin = .03f, BodyRadius = .46f;
    private static SurfaceFootprintKit Body() => new() { CapsuleExtents = new(.49f, .925f, .49f) };
    private static Vector3 Axis(float degrees) => Vector3.Transform(Vector3.UnitZ,
        Quaternion.CreateFromAxisAngle(Vector3.UnitY, degrees * MathF.PI / 180));

    // A cylindrical rock behind the foot. Its nearest point on every swept capsule in
    // this setup is on the path of the rounded sole (the remainder extends away from it).
    private static bool HitsRock(Vector3 sole, Vector3 travel, float radius, float z)
    {
        var center = Vector3.UnitZ * z;
        float t = travel == default ? 0 : Math.Clamp(Vector3.Dot(center - sole, travel) / travel.LengthSquared(), 0, 1);
        return Vector3.Distance(center, sole + t * travel) <= .8f + radius;
    }

    [Theory]
    [InlineData(15)]
    [InlineData(17.5f)]
    [InlineData(20)]
    public void DisplayTurnsPastItsConvexSupport(float faceDegrees)
    {
        var kit = Body();
        int paddedContacts = 0;
        kit.TurnContacts = (sole, head, travel, radius) =>
        {
            if (!HitsRock(sole, travel, radius, -.755f)) return TurnContactsKit.Clear;
            paddedContacts++;
            Assert.True(radius > BodyRadius + .01f);
            return TurnContactsKit.Support;
        };
        var end = Axis(faceDegrees - 5); // The displayed body trails the measured face by five degrees.
        Assert.Equal(SurfaceRefusal.None, kit.CheckDisplayTurn(default, Axis(-5), new(.012f, 0, 0), end, Skin));
        Assert.True(paddedContacts > 0);
    }

    [Fact]
    public void AnUnpaddedStartCanBeClearWhileTheHeadTurnsIntoTheSameRock()
    {
        var kit = Body();
        const float wall = BodyRadius + .012f;
        bool unpaddedClear = false, envelopeMetWall = false;
        kit.TurnContacts = (sole, head, travel, radius) =>
        {
            float furthest = Math.Max(sole.X, head.X) + Math.Max(0, travel.X) + radius;
            if (radius == BodyRadius && furthest < wall) unpaddedClear = true;
            if (radius > BodyRadius && radius < BodyRadius + .01f && furthest >= wall) envelopeMetWall = true;
            return furthest >= wall ? TurnContactsKit.Support : TurnContactsKit.Clear;
        };
        Assert.Equal(SurfaceRefusal.TurnBlocked, kit.CheckDisplayTurn(default, Axis(0), default, Axis(.9f), Skin));
        Assert.True(unpaddedClear && envelopeMetWall);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PaddingCannotHideANeighbourOrRealPenetration(bool neighbour)
    {
        var kit = Body();
        kit.TurnContacts = (sole, head, travel, radius) =>
        {
            if (!HitsRock(sole, travel, radius, neighbour ? -.755f : -.725f)) return TurnContactsKit.Clear;
            return neighbour ? TurnContactsKit.Support | TurnContactsKit.Other : TurnContactsKit.Support;
        };
        Assert.Equal(SurfaceRefusal.TurnBlocked, kit.CheckDisplayTurn(default, Axis(0), default, Axis(16), Skin));
    }

    [Fact]
    public void ClearSegmentsTakeOnlyTheOriginalProbe()
    {
        var kit = Body();
        int calls = 0;
        kit.TurnContacts = (_, _, _, _) => { calls++; return TurnContactsKit.Clear; };
        Assert.Equal(SurfaceRefusal.None, kit.CheckDisplayTurn(default, Axis(0), default, Axis(.9f), Skin));
        Assert.Equal(1, calls);
        kit.TurnContacts = (_, _, _, _) => TurnContactsKit.Support | TurnContactsKit.FullBuffer;
        Assert.Equal(SurfaceRefusal.QueryBufferFull, kit.CheckDisplayTurn(default, Axis(0), default, Axis(.9f), Skin));
    }
}
