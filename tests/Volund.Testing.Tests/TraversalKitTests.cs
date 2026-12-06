using System.Numerics;
using Volund.Contracts;
using Xunit;

namespace Volund.Testing.Tests
{
    public class TraversalKitTests
    {
        private static Vector3 NormalAt(float degrees)
        {
            float angle = degrees * System.MathF.PI / 180;
            return new Vector3(System.MathF.Sin(angle), System.MathF.Cos(angle), 0);
        }

        [Theory]
        [InlineData(10, 0, .04f, true)]
        [InlineData(0, 0, -.05f, false)]
        [InlineData(175, 0, 0f, false)]
        [InlineData(19, -19, .01f, false)]
        public void BootAndRimSamplesUseMeasuredFacetNormals(float leftAngle, float rightAngle, float offset, bool fits)
        {
            var left = new TerrainFacetKit { Normal = NormalAt(leftAngle), Point = new Vector3(-.16f, offset, 0) };
            var right = new TerrainFacetKit { Normal = NormalAt(rightAngle), Point = new Vector3(.16f, 0, 0) };
            var kit = new SurfaceFootprintKit { Normal = Vector3.UnitY, LeftBoot = left, RightBoot = right };
            SurfaceResult Sample() => kit.Sample(default, Vector3.UnitZ, 2.5f, .32f, .03f, out _, out _, out _);
            Assert.Equal(fits, Sample() == SurfaceResult.Clear);
            Assert.Equal(fits ? SurfaceRefusal.None : SurfaceRefusal.BootsNotCoplanar, kit.LastRefusal);
            Assert.Equal(offset, kit.LeftOffset);
            Assert.InRange(kit.BootDegrees, System.Math.Abs(leftAngle - rightAngle) - .01f, System.Math.Abs(leftAngle - rightAngle) + .01f);
            kit.LeftBoot = kit.RightBoot = null;
            Assert.Equal(SurfaceResult.Clear, Sample());
            kit.LandingFacet = new TerrainFacetKit { Normal = Vector3.UnitY };
            kit.Rim = new[] { left, right };
            kit.RimRadius = .19f;
            kit.StandingRoute = new StandingRouteKit();
            Assert.Equal(fits, kit.FindStandingRoute(2, .03f) != null);
            if (!fits) Assert.Equal(leftAngle > 90 ? SurfaceRefusal.RimNotWalkable : SurfaceRefusal.RimNotCoplanar, kit.LastRefusal);
        }

        [Theory]
        [InlineData(35f, SurfaceRefusal.None)]
        [InlineData(40f, SurfaceRefusal.TurnBudget)]
        [InlineData(47f, SurfaceRefusal.FaceAngle)]
        public void PermissionToTurnDoesNotExtendTheSweepBudget(float degrees, SurfaceRefusal expected)
        {
            var kit = new SurfaceFootprintKit { Normal = Vector3.UnitY, AheadNormal = NormalAt(degrees),
                TurnLever = 1.85f - .4f + .03f, Alignment = NormalAt(45).Y };
            kit.Sample(default, Vector3.UnitZ, 2, .32f, .03f, out _, out _, out _);
            kit.Sample(Vector3.UnitX * .06f, Vector3.UnitZ, 2, .32f, .03f, out _, out _, out _);
            Assert.Equal(expected, kit.LastRefusal);
        }
        [Theory]
        [InlineData(true, .01f, true)]
        [InlineData(true, .04f, false)]
        [InlineData(false, 0, false)]
        public void BelowTheLandingBothTerrainEdgesMustHaveGround(bool present, float drop, bool clear)
        {
            var upper = new TerrainFacetKit { Min = new(0, 64), Max = new(64, 128), Point = new(10, 5, 64.1f), Normal = Vector3.UnitY };
            var lower = new TerrainFacetKit { Min = Vector2.Zero, Max = new(64, 64), Point = new(10, 5, 63.9f), Normal = Vector3.UnitY,
                EdgePresent = present, EdgeHeight = 5 - drop };
            var kit = new SurfaceFootprintKit { CurrentTerrain = upper, GroundBelow = lower, WalkOnRoute = new StandingRouteKit() };
            Assert.Equal(SurfaceResult.Clear, kit.Sample(default, Vector3.UnitX, 2, .3f, .03f, out _, out _, out _));
            Assert.Equal(clear, kit.FindWalkOnRoute(.03f) != null);
            Assert.Equal(clear ? SurfaceRefusal.None : SurfaceRefusal.DifferentSupportGroup, kit.LastRefusal);
        }

        [Fact]
        public void FootprintRequiresAClearSampleAtRestBeforePredictingAStep()
        {
            var kit = new SurfaceFootprintKit();
            SurfaceResult Sample(Vector3 move) => kit.Sample(move, Vector3.UnitY, 2, .3f, .02f, out _, out _, out _);
            Assert.Equal(SurfaceResult.Missing, Sample(Vector3.UnitX));
            Assert.Equal(SurfaceResult.Clear, Sample(default));
            kit.Ahead = SurfaceResult.Obstructed;
            Assert.Equal(SurfaceResult.Obstructed, Sample(Vector3.UnitX));
            kit.Here = SurfaceResult.Missing;
            Assert.Equal(SurfaceResult.Missing, Sample(default));
            Assert.Equal(SurfaceResult.Missing, Sample(Vector3.UnitX));
        }

        [Fact]
        public void WalkOnUsesTheLastClearWalkableSample()
        {
            var route = new StandingRouteKit();
            var kit = new SurfaceFootprintKit { WalkOnRoute = route, WalkableNormalY = .8f, Normal = Vector3.UnitZ };
            SurfaceResult Sample(Vector3 travel) => kit.Sample(travel, Vector3.UnitY, 2, .3f, .02f, out _, out _, out _);
            Assert.Null(kit.FindWalkOnRoute(.02f));
            Assert.Equal(SurfaceResult.Clear, Sample(default));
            Assert.Null(kit.FindWalkOnRoute(.02f));
            kit.AheadNormal = new Vector3(.6f, .8f, 0);
            Assert.Equal(SurfaceResult.Clear, Sample(Vector3.UnitX));
            Assert.Same(route, kit.FindWalkOnRoute(.02f));
            kit.Ahead = SurfaceResult.Obstructed;
            Assert.Equal(SurfaceResult.Obstructed, Sample(Vector3.UnitX));
            Assert.Null(kit.FindWalkOnRoute(.02f));
            kit.Normal = Vector3.UnitY;
            Assert.Equal(SurfaceResult.Clear, Sample(default));
            Assert.Same(route, kit.FindWalkOnRoute(.02f));
            kit.Here = SurfaceResult.Missing;
            Assert.Equal(SurfaceResult.Missing, Sample(default));
            Assert.Null(kit.FindWalkOnRoute(.02f));
        }

        [Fact]
        public void OccupiedLandingClosesBothRoutesUntilTheBlockerLeaves()
        {
            var top = new StandingRouteKit();
            var direct = new StandingRouteKit();
            var kit = new SurfaceFootprintKit { StandingRoute = top, WalkOnRoute = direct, Normal = Vector3.UnitY };
            Assert.Equal(SurfaceResult.Clear, kit.Sample(default, Vector3.UnitX, 2, .3f, .02f, out _, out _, out _));
            kit.LandingOccupied = true;
            Assert.Null(kit.FindStandingRoute(2, .02f));
            Assert.Null(kit.FindWalkOnRoute(.02f));
            kit.LandingOccupied = false;
            Assert.Same(top, kit.FindStandingRoute(2, .02f));
            Assert.Same(direct, kit.FindWalkOnRoute(.02f));
        }

        [Fact]
        public void ASubsequentSolidOrClearStepClearsTheCharacterRefusal()
        {
            var top = new StandingRouteKit { DestinationOccupied = true };
            var kit = new SurfaceFootprintKit { StandingRoute = top };
            kit.Sample(default, Vector3.UnitY, 2, .3f, .02f, out _, out _, out _);
            var route = kit.FindStandingRoute(2, .02f);
            Assert.False(route.Measure(out _, out _));
            Assert.True(kit.LandingOccupied);
            top.Clear = false;
            Assert.False(route.ClearStep(Vector3.UnitY));
            Assert.False(kit.LandingOccupied);
            top.Clear = true;
            Assert.True(route.ClearStep(Vector3.UnitY));
            Assert.False(kit.LandingOccupied);
        }

        [Fact]
        public void ClearDropsThePoseAndAllowsAnotherPlaceBeforeDisposal()
        {
            var kit = new OrientedPresentationKit();
            kit.Place(Vector3.One, Vector3.UnitX, Vector3.UnitY, 25);
            kit.Clear();
            Assert.Equal(0, kit.Expiry);
            Assert.True(kit.IsActive);
            kit.Place(Vector3.One, Vector3.UnitX, Vector3.UnitY, 26);
            Assert.Equal(26, kit.Expiry);
            kit.Dispose();
            kit.Place(Vector3.One, Vector3.UnitX, Vector3.UnitY, 27);
            Assert.Equal(0, kit.Expiry);
            Assert.False(kit.IsActive);
        }

        [Fact]
        public void ProvenBootsSurviveJitterButCannotExtendTheirOwnSkinOrHideAnObstruction()
        {
            var kit = new SurfaceFootprintKit { Normal = NormalAt(0), LeftBoot = new() { Normal = NormalAt(10) } };
            SurfaceResult Sample(Vector3 travel = default) =>
                kit.Sample(travel, Vector3.UnitZ, 2.5f, .32f, .03f, out _, out _, out _);
            Assert.Equal(SurfaceResult.Clear, Sample());
            kit.LeftBoot.Normal = NormalAt(27.9f);
            kit.LeftBoot.Point = -.036f * Vector3.UnitY;
            for (int i = 0; i < 120; ++i)
            {
                kit.Center.X = i % 2 == 0 ? .004f : -.004f;
                Assert.Equal(SurfaceResult.Clear, Sample());
                Assert.Equal(SurfaceResult.Missing, Sample(.001f * Vector3.UnitX));
                Assert.Equal(SurfaceRefusal.BootsNotCoplanar, kit.LastRefusal);
            }
            kit.Center.X = .0299f;
            Assert.Equal(SurfaceResult.Clear, Sample());
            kit.Center.X = .0301f;
            Assert.Equal(SurfaceResult.Missing, Sample());
            Assert.Equal(SurfaceRefusal.BootsNotCoplanar, kit.LastRefusal);
            kit.LeftBoot = null;
            Assert.Equal(SurfaceResult.Clear, Sample());
            kit.Here = SurfaceResult.Obstructed;
            Assert.Equal(SurfaceResult.Obstructed, Sample());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RemovalOrChangeOfARecordedSupportImmediatelyInvalidatesTheFooting(bool removed)
        {
            var kit = new SurfaceFootprintKit();
            SurfaceResult Sample() => kit.Sample(default, Vector3.UnitY, 2, .32f, .03f, out _, out _, out _);
            Assert.Equal(SurfaceResult.Clear, Sample());
            if (removed) kit.SupportPresent = false; else ++kit.SupportRevision;
            Assert.Equal(SurfaceResult.Missing, Sample());
            Assert.Equal(SurfaceRefusal.SupportChanged, kit.LastRefusal);
        }

        [Fact]
        public void InputHoldsReportTheMaximumPushAndOnlyLiveRefusals()
        {
            var kit = new TraversalInputKit { Blocked = TraversalActions.Tool };
            Assert.True(kit.Deny(TraversalActions.Tool));
            Assert.True(kit.TakeRefusal());
            kit.Push(7); kit.Push(3);
            Assert.Equal(7, kit.TakePushSpeed());
            Assert.Equal(0, kit.TakePushSpeed());
            kit.PressJump();
            Assert.True(kit.TakeJump());
            kit.Dispose();
            Assert.False(kit.IsActive);
            Assert.False(kit.Deny(TraversalActions.Tool));
        }

        [Fact]
        public void AForecastAfterThePoseMovedBeyondTheSkinIsRefused()
        {
            var kit = new SurfaceFootprintKit { Normal = Vector3.UnitY };
            Assert.Equal(SurfaceResult.Clear, kit.Sample(default, Vector3.UnitZ, 2, .32f, .03f, out _, out _, out _));
            kit.Center += Vector3.UnitX * .02f;
            Assert.Equal(SurfaceResult.Clear, kit.Sample(Vector3.UnitZ * .06f, Vector3.UnitZ, 2, .32f, .03f, out _, out _, out _));
            kit.Center += Vector3.UnitX * .02f;
            var result = kit.Sample(Vector3.UnitZ * .06f, Vector3.UnitZ, 2, .32f, .03f, out _, out _, out _);
            Assert.Equal((SurfaceResult.Missing, SurfaceRefusal.PoseMoved), (result, kit.LastRefusal));
            Assert.Equal(SurfaceResult.Missing, kit.Sample(Vector3.UnitZ * .06f, Vector3.UnitZ, 2, .32f, .03f, out _, out _, out _));
            Assert.Equal(SurfaceRefusal.UncheckedPose, kit.LastRefusal);
        }

        [Fact]
        public void ABlockedBuildIsDeniedWithoutARefusal()
        {
            var kit = new TraversalInputKit { Blocked = TraversalActions.Build | TraversalActions.Tool };
            Assert.True(kit.Deny(TraversalActions.Build));
            Assert.False(kit.TakeRefusal(), "A blocked Build was reported as a refusal.");
            Assert.True(kit.Deny(TraversalActions.Tool));
            Assert.True(kit.TakeRefusal());
        }
    }
}
