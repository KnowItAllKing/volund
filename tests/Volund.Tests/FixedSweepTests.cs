using Volund.Bodies;

namespace Volund.Tests
{
    public class FixedSweepTests
    {
        [Theory]
        [InlineData(.120000251f, true, true, false, "Endpoint")]
        [InlineData(.00375333242f, false, true, false, "SameSupport")]
        [InlineData(0, false, false, true, "StandingGround")]
        [InlineData(0, false, false, false, "Obstacle")]
        [InlineData(.00375333242f, false, false, false, "Obstacle")]
        [InlineData(.120000251f, false, false, false, "Obstacle")]
        public void SweepClassifiesEndpointSupportAndObstacleHits(float distance, bool selected, bool sameSupport, bool standing, string expected)
        {
            Assert.Equal(expected, new FixedSweep().Check(.120000355f, distance, selected, sameSupport, standing, 0).ToString());
        }

        [Theory]
        [InlineData(2.694807E-05f, true, "StandingGround")]
        [InlineData(9.987778E-05f, true, "StandingGround")]
        [InlineData(2.694807E-05f, false, "Obstacle")]
        [InlineData(9.987778E-05f, false, "Obstacle")]
        public void ShallowTerrainHitRequiresRecordedGroundContact(float hitDistance, bool onRecordedFloor, string expected)
        {
            var direction = new System.Numerics.Vector3(0, 0, -1);
            var normal = new System.Numerics.Vector3(.09974f, .99496f, .01016f);
            var dot = System.Numerics.Vector3.Dot(direction, normal);
            var hit = new FixedSweep().Check(.120003223f, hitDistance, false, false, onRecordedFloor, dot);
            Assert.Equal(expected, hit.ToString());
        }

        [Theory]
        [InlineData(.12001992f, .09442383f, -.05924f, true, true)]
        [InlineData(.120036624f, .0944567546f, -.05944f, true, true)]
        [InlineData(.12001992f, .09442383f, -.5f, true, false)]
        [InlineData(.12001992f, .09442383f, -.05924f, false, false)]
        [InlineData(.125f, .0625f, -.15999f, true, true)]
        [InlineData(.125f, .0625f, -.16f, true, true)]
        [InlineData(.125f, .0625f, -.16001f, true, false)]
        [InlineData(.125f, 0, -.08f, true, true)]
        [InlineData(.125f, 0, -.08001f, true, false)]
        [InlineData(.125f, .01f, .5f, true, true)]
        [InlineData(.125f, .125f, -1, true, true)]
        [InlineData(.125f, .125f, float.NaN, true, false)]
        public void OnlyDepthIntoTheRecordedFloorAfterContactUsesTheSkin(
            float travel, float hitDistance, float normalDot, bool onRecordedFloor, bool clear)
        {
            var sweep = new FixedSweep();
            sweep.Check(travel, hitDistance, false, false, onRecordedFloor, normalDot);
            Assert.Equal(!clear, sweep.Blocked);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EndpointAndNeighbourCannotHideAForeignShape(bool foreign)
        {
            var sweep = new FixedSweep();
            const float travel = .120000355f;
            sweep.Check(travel, .120000251f, true, true, false, 0);
            sweep.Check(travel, 2.694807E-05f, false, false, true, -.01016f);
            sweep.Check(travel, .00375333242f, false, !foreign, false, 0);
            sweep.Check(travel, .120000251f, true, true, false, 0);
            Assert.Equal(foreign, sweep.Blocked);
        }
    }
}
