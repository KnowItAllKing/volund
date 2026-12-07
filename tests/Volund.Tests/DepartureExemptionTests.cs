using System.Numerics;
using Volund.Bodies;

namespace Volund.Tests;

public class DepartureExemptionTests
{
    private const long Departing = 7, Bystander = 9;
    private const float Footprint = .25f, Radius = .6f;
    private static readonly Vector3 Current = new(0, 1, 0), Landing = new(-1, .5f, 0), Away = new(-1, 0, 0);

    private static BodyDeparture Departure(float? initialRadius, Vector3 direction) =>
        new(Departing, Vector3.Zero, Vector3.Zero, Current, direction, initialRadius);

    private static Vector3 AtX(float x) => new(x, Current.Y, 0);

    private static bool Exempts(BodyDeparture departure, long player, Vector3 closestNow, Vector3 closestOnColumn) =>
        DepartureExemption.Exempts(departure, player, Vector3.Zero, Vector3.Zero, closestNow, closestOnColumn,
            Current, Landing, Radius, Footprint);

    [Fact]
    public void ABystanderAtPointFourInAPointSixColumnBlocks()
    {
        var departure = Departure(.3f, Away);
        Assert.False(Exempts(departure, Bystander, AtX(.4f), Current));
        Assert.Equal(Exempts(default, Bystander, AtX(.4f), Current), Exempts(departure, Bystander, AtX(.4f), Current));
    }

    [Theory]
    [InlineData(.4f, 0f)]
    [InlineData(0f, .3f)]
    public void ABystanderTheDepartureProvesClearStillBlocks(float now, float column)
    {
        var departure = Departure(.05f, Away);
        Assert.True(departure.ClearsPlayer(AtX(now), Current, Landing) || departure.ClearsPlayer(AtX(column), Current, Landing));
        Assert.False(Exempts(departure, Bystander, AtX(now), AtX(column)));
    }

    [Theory]
    [InlineData(.3f, .4f, 0f, -1f, true)]
    [InlineData(.05f, 0f, .3f, -1f, true)]
    [InlineData(null, .4f, 0f, -1f, true)]
    [InlineData(null, .4f, 0f, 1f, false)]
    public void TheDepartingPlayersAnswersAreUnchanged(float? initialRadius, float now, float column, float direction, bool exempt)
    {
        var departure = Departure(initialRadius, new Vector3(direction, 0, 0));
        Assert.Equal(exempt, Exempts(departure, Departing, AtX(now), AtX(column)));
    }
}
