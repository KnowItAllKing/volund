using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using R = Volund.Contracts.SurfaceRefusal;

namespace Volund.Testing
{
    /// <summary>A measured terrain triangle and its tile's world X/Z bounds (metres).</summary>
    public sealed class TerrainFacetKit
    {
        /// <summary>Minimum world X/Z coordinates of the terrain tile.</summary>
        public Vector2 Min;
        /// <summary>Maximum world X/Z coordinates of the terrain tile.</summary>
        public Vector2 Max;
        /// <summary>Contact position in world metres.</summary>
        public Vector3 Point;
        /// <summary>Outward contact normal in world space.</summary>
        public Vector3 Normal;
        /// <summary>Whether the shared tile edge can be sampled.</summary>
        public bool EdgePresent = true;
        /// <summary>Optional sampled height at the common tile edge in metres.</summary>
        public float? EdgeHeight;
        private Volund.Bodies.TerrainFacet Facet => new(Min, Max, Point, Normal);
        internal bool Joins(TerrainFacetKit other, float skin) =>
            Min == other.Min && Max == other.Max || Facet.Joins(other.Facet, skin, out var edge) &&
            EdgePresent && other.EdgePresent &&
            Volund.Bodies.TerrainFacet.EdgeClear(EdgeHeight ?? edge.Y, other.EdgeHeight ?? edge.Y, edge.Y, skin);
    }

    public sealed partial class SurfaceFootprintKit : ISurfaceFootprint, IWalkableFootprint, ISurfaceDiagnostics, ISurfaceAngles
    {
        /// <summary>Script the footprint result for the current pose.</summary>
        public SurfaceResult Here = SurfaceResult.Clear;
        /// <summary>Script the footprint result for proposed travel.</summary>
        public SurfaceResult Ahead = SurfaceResult.Clear;
        /// <summary>World position of the feet in metres.</summary>
        public Vector3 Feet;
        /// <summary>Outward contact normal in world space.</summary>
        public Vector3 Normal = Vector3.UnitZ;
        /// <summary>Most recent proposed travel in world metres.</summary>
        public Vector3 Proposed;
        /// <summary>Actual capsule centre, including any solver displacement after a proposed step.</summary>
        public Vector3 Center;
        /// <summary>Availability of the recorded support. Increment the revision when a recorded
        /// contact is moved, replaced or reshaped, independently of what the new rays measure.</summary>
        public bool SupportPresent = true;
        /// <summary>Change this value to make contacts retained at an earlier revision unusable: a zero-travel sample near a
        /// saved rest then fails with SupportChanged, and a fitted sample will not fall back to them. A fresh fit and the
        /// fitted return trail do not check it; call ClearTrail to discard recorded rests.</summary>
        public int SupportRevision;
        private readonly FootingHistory<(Vector3 feet, Vector3 normal, int revision, TerrainFacetKit terrain)> footing = new();
        /// <summary>Signed correction returned by the footprint measurement in metres.</summary>
        public float Separation;
        /// <summary>Optional support normal for the forecast position.</summary>
        public Vector3? AheadNormal;
        /// <summary>Normal returned by a fresh centre ray at rest, measured against Normal.</summary>
        public Vector3? CurrentRayNormal;
        /// <summary>Optional result for motion along the support normal.</summary>
        public SurfaceResult? NormalStep;
        /// <summary>Route returned when planning a clear standing transition.</summary>
        public IStandingRoute StandingRoute;
        /// <summary>Route to use for an upright settle.</summary>
        public IStandingRoute WalkOnRoute;
        /// <inheritdoc/>
        public float WalkableNormalY { get; set; } = (float)System.Math.Cos(38 * System.Math.PI / 180);
        /// <summary>Scripted. While true, standing and walk-on planning fail with LandingOccupied. Reset it when the
        /// occupancy no longer applies.</summary>
        public bool LandingOccupied { get; set; }
        /// <summary>Terrain facet at the measured rest.</summary>
        public TerrainFacetKit CurrentTerrain;
        /// <summary>Terrain facet at the proposed position.</summary>
        public TerrainFacetKit AheadTerrain;
        /// <summary>Candidate ground facet below the player.</summary>
        public TerrainFacetKit GroundBelow;
        /// <summary>Terrain sampled beneath the left boot.</summary>
        public TerrainFacetKit LeftBoot;
        /// <summary>Terrain sampled beneath the right boot.</summary>
        public TerrainFacetKit RightBoot;
        /// <summary>Facet supporting the candidate landing.</summary>
        public TerrainFacetKit LandingFacet;
        /// <summary>Facets sampled around the candidate landing.</summary>
        public TerrainFacetKit[] Rim;
        /// <summary>Radius of the sampled rim in metres.</summary>
        public float RimRadius = .4f;
        /// <summary>Minimum accepted dot product between support normals.</summary>
        public float Alignment = System.MathF.Cos(20 * System.MathF.PI / 180);
        /// <summary>Optional capsule lever length used for turn clearance in metres.</summary>
        public float? TurnLever;
        /// <inheritdoc/>
        public float FaceDegrees { get; private set; }
        /// <inheritdoc/>
        public float LimitDegrees => SurfaceFit.Degrees(Alignment);
        /// <inheritdoc/>
        public float LeftOffset { get; private set; }
        /// <inheritdoc/>
        public float RightOffset { get; private set; }
        /// <inheritdoc/>
        public float BootDegrees { get; private set; }
        /// <inheritdoc/>
        public float SweepLimitDegrees { get; private set; }
        private TerrainFacetKit sampledTerrain;
        private bool sampledWalkable;
        /// <inheritdoc/>
        public R LastRefusal { get; private set; }
        /// <summary>Reason reported when the resting footprint fails.</summary>
        public R HereRefusal;
        /// <summary>Reason reported by a failed forecast.</summary>
        public R AheadRefusal;
        /// <summary>Reason to reject a standing-route plan.</summary>
        public R StandingRefusal;
        /// <summary>Reason to reject an upright settle onto a walkable face.</summary>
        public R WalkOnRefusal;
        /// <inheritdoc/>
        public IStandingRoute FindWalkOnRoute(float skin) => WalkOn(sampledWalkable, skin);
        private IStandingRoute WalkOn(bool nativeWalkable, float skin)
        {
            if (!checkedHere) return Refuse(R.UncheckedPose);
            if (skin <= 0) return Refuse(R.InvalidDimensions);
            if (!nativeWalkable) return Refuse(R.NotWalkable);
            if (GroundBelow != null && sampledTerrain != null && !sampledTerrain.Joins(GroundBelow, skin))
                return Refuse(R.DifferentSupportGroup);
            return Plan(WalkOnRoute, WalkOnRefusal);
        }

        /// <summary>Distance in metres to the proposed standing surface.</summary>
        public float DistanceToTop;
        /// <inheritdoc/>
        public IStandingRoute FindStandingRoute(float reach, float skin)
        {
            if (!checkedHere) return Refuse(R.UncheckedPose);
            if (skin <= 0 || reach <= skin) return Refuse(R.InvalidDimensions);
            if (DistanceToTop > reach) return Refuse(R.TopBeyondReach);
            if (LandingFacet != null && Rim != null)
            {
                var others = new Vector3[Rim.Length];
                for (int i = 0; i < Rim.Length; i++)
                {
                    var edge = Rim[i];
                    if (edge == null) return Refuse(R.RimMissing);
                    if (edge.Normal.Y < WalkableNormalY) return Refuse(R.RimNotWalkable);
                    if (!SurfaceFit.Fits(Vector3.Dot(edge.Point - LandingFacet.Point, LandingFacet.Normal),
                            Vector3.Dot(edge.Normal, LandingFacet.Normal), RimRadius - skin, Alignment, skin) ||
                        !SurfaceFit.Neighbours(edge.Normal, new System.ReadOnlySpan<Vector3>(others, 0, i), Alignment))
                        return Refuse(R.RimNotCoplanar);
                    others[i] = edge.Normal;
                }
            }
            return Plan(StandingRoute, StandingRefusal);
        }

        private IStandingRoute Refuse(R reason) { LastRefusal = reason; return null; }
        private IStandingRoute Plan(IStandingRoute route, R reason)
        {
            if (LandingOccupied) return Refuse(R.LandingOccupied);
            if (reason != R.None) return Refuse(reason);
            if (route == null) return Refuse(R.NoRoute);
            LastRefusal = R.None;
            return Attach(route);
        }
        internal IStandingRoute Attach(IStandingRoute route)
        {
            if (route is StandingRouteKit kit) kit.Footprint = this;
            return route;
        }
        private bool checkedPose;
        private Vector3 checkedCenter;
        private bool checkedHere
        {
            get => checkedPose;
            set
            {
                checkedPose = value;
                if (value) checkedCenter = Center;
            }
        }
        /// <inheritdoc/>
        public SurfaceResult Sample(Vector3 travel, Vector3 heading, float reach, float width, float skin,
            out Vector3 feet, out Vector3 normal, out float separation)
        {
            Proposed = travel;
            WalkableAhead = false;
            FootingHistory<(Vector3 feet, Vector3 normal, int revision, TerrainFacetKit terrain)>.Proof proof = default;
            bool nearProof = travel == default && footing.TryAt(Center, heading, default, reach, width, skin, out proof);
            if (travel != default) footing.ForgetProposal();
            if (!SupportPresent || nearProof && proof.Contacts.revision != SupportRevision)
            {
                checkedHere = sampledWalkable = false;
                feet = normal = default;
                separation = 0;
                LastRefusal = R.SupportChanged;
                return SurfaceResult.Missing;
            }
            var result = Measure(travel, width, skin, out feet, out normal, out separation);
            if (result == SurfaceResult.Clear)
                footing.Save(travel == default, new() { Center = Center + travel, Heading = heading, Reach = reach,
                    Width = width, Skin = skin, Contacts = (feet, normal, SupportRevision, sampledTerrain) });
            else if (nearProof && result == SurfaceResult.Missing && SurfaceFit.Borderline(LastRefusal) &&
                (Here != SurfaceResult.Missing || HereRefusal != R.None))
            {
                if (Here == SurfaceResult.Obstructed)
                { LastRefusal = SampleReason(HereRefusal, Here); return Here; }
                footing.Save(true, proof);
                checkedHere = true;
                feet = proof.Contacts.feet;
                normal = proof.Contacts.normal;
                sampledTerrain = proof.Contacts.terrain;
                sampledWalkable = normal.Y >= WalkableNormalY;
                separation = 0;
                LastRefusal = R.None;
                return SurfaceResult.Clear;
            }
            return result;
        }

        private SurfaceResult Measure(Vector3 travel, float width, float skin, out Vector3 feet, out Vector3 normal, out float separation)
        {
            feet = Feet;
            normal = travel == default ? Normal : AheadNormal ?? Normal;
            sampledTerrain = travel == default ? CurrentTerrain : AheadTerrain ?? CurrentTerrain;
            if (sampledTerrain != null) { feet = sampledTerrain.Point; normal = sampledTerrain.Normal; }
            if (travel == default && CurrentRayNormal.HasValue) normal = CurrentRayNormal.Value;
            separation = Separation;
            sampledWalkable = normal.Y >= WalkableNormalY;
            LastRefusal = R.None;
            if (travel == default) checkedHere = false;
            else if (!checkedHere) { LastRefusal = R.UncheckedPose; return SurfaceResult.Missing; }
            else if (Vector3.DistanceSquared(checkedCenter, Center) > skin * skin)
            { checkedHere = false; LastRefusal = R.PoseMoved; return SurfaceResult.Missing; }
            float dot = Vector3.Dot(CurrentTerrain?.Normal ?? Normal, normal);
            FaceDegrees = SurfaceFit.Degrees(dot);
            if (travel == default && CurrentRayNormal.HasValue && dot < Alignment)
            { sampledWalkable = false; LastRefusal = R.FaceAngle; return SurfaceResult.Missing; }
            if (travel != default && TurnLever.HasValue)
            {
                SweepLimitDegrees = SurfaceFit.SweepLimit(TurnLever.Value, skin);
                if (dot < Alignment) { sampledWalkable = false; LastRefusal = R.FaceAngle; return SurfaceResult.Missing; }
                if (SurfaceFit.TurnSegments(FaceDegrees * (System.MathF.PI / 180), TurnLever.Value, skin) == 0)
                { sampledWalkable = false; LastRefusal = R.TurnBudget; return SurfaceResult.Obstructed; }
            }
            if (LeftBoot != null || RightBoot != null)
            {
                var left = LeftBoot?.Normal ?? normal;
                var right = RightBoot?.Normal ?? normal;
                LeftOffset = Vector3.Dot((LeftBoot?.Point ?? feet) - feet, normal);
                RightOffset = Vector3.Dot((RightBoot?.Point ?? feet) - feet, normal);
                float between = Vector3.Dot(left, right);
                BootDegrees = SurfaceFit.Degrees(between);
                if (!SurfaceFit.BothFeet(LeftOffset, Vector3.Dot(left, normal), RightOffset, Vector3.Dot(right, normal),
                    between, width * .5f, Alignment, skin))
                {
                    sampledWalkable = false;
                    LastRefusal = R.BootsNotCoplanar;
                    return SurfaceResult.Missing;
                }
            }
            if (travel != default)
            {
                var result = NormalStep.HasValue && Vector3.Cross(travel, Normal) == default ? NormalStep.Value : Ahead;
                if (result == SurfaceResult.Clear && CurrentTerrain != null && sampledTerrain != null &&
                    !CurrentTerrain.Joins(sampledTerrain, skin))
                {
                    sampledWalkable = false;
                    LastRefusal = R.DifferentSupportGroup;
                    return SurfaceResult.Missing;
                }
                sampledWalkable &= result == SurfaceResult.Clear;
                if (result != SurfaceResult.Clear) LastRefusal = SampleReason(AheadRefusal, result);
                return result;
            }
            checkedHere = Here == SurfaceResult.Clear;
            if (!checkedHere) LastRefusal = SampleReason(HereRefusal, Here);
            return Here;
        }
        private static R SampleReason(R supplied, SurfaceResult result) => supplied != R.None ? supplied :
            result == SurfaceResult.Missing ? R.NoSupport : R.UprightBlocked;
    }

    /// <summary>Script standing-route checks and record requested sweep displacements.</summary>
    public sealed class StandingRouteKit : IStandingRoute, ISurfaceDiagnostics
    {
        /// <inheritdoc/>
        public Vector3 Destination { get; set; }
        /// <inheritdoc/>
        public float CrossingHeight { get; set; }
        /// <inheritdoc/>
        public R LastRefusal { get; private set; }
        /// <summary>Whether the landing support remains valid.</summary>
        public bool Valid = true;
        /// <summary>Whether the simulated character has ground contact.</summary>
        public bool Grounded;
        /// <summary>Set whether the proposed step has room.</summary>
        public bool Clear = true;
        /// <summary>Optional override for occupancy at the planned destination.</summary>
        public bool? DestinationOccupied;
        /// <summary>Optional override for occupancy along the proposed route step.</summary>
        public bool? StepOccupied;
        internal SurfaceFootprintKit Footprint;
        /// <summary>Measured capsule centre in world metres.</summary>
        public Vector3 Center;
        /// <summary>Displacement supplied to the most recent route-step check.</summary>
        public Vector3 LastSweep;

        /// <inheritdoc/>
        public bool Measure(out Vector3 center, out bool grounded)
        {
            center = Center;
            grounded = Grounded;
            return Room(Valid, DestinationOccupied, R.SupportChanged);
        }

        /// <inheritdoc/>
        public bool ClearStep(Vector3 step)
        {
            LastSweep = step;
            return Room(Clear, StepOccupied, R.RouteStepBlocked);
        }

        private bool Room(bool valid, bool? occupied, R refusal)
        {
            if ((DestinationOccupied.HasValue || StepOccupied.HasValue) && Footprint != null)
                Footprint.LandingOccupied = valid && occupied == true;
            LastRefusal = !valid ? refusal : occupied == true ? R.LandingOccupied : R.None;
            return LastRefusal == R.None;
        }
    }
}
