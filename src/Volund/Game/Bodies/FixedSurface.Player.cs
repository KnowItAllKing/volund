using System;
using UnityEngine;
using Volund.Contracts;
using Volund.Bodies;
using D = Volund.Registry.Dependencies.SurfaceDependencies;
using R = Volund.Contracts.SurfaceRefusal;
using N = System.Numerics.Vector3;

namespace Volund.Game
{
    public sealed partial class FixedSurface
    {
        private static readonly GameMethod<Func<Character, Vector3>> Eye = Bind.Method<Func<Character, Vector3>>(Registry.Dependencies.BodyDependencies.Eye);

        /// <summary>The first solid on the eye ray must itself be an accepted fixed support.</summary>
        public static Footprint Aim(Player player, Vector3 point, float reach, float skin, float alignment) =>
            Aim(player, point, reach, skin, alignment, out _);

        /// <summary>As Aim, with the first failed admission check when no footprint is returned.</summary>
        public static Footprint Aim(Player player, Vector3 point, float reach, float skin, float alignment, out R refusal)
            => AimFrom(player, null, point, reach, skin, alignment, out refusal, false, out _);

        /// <summary>Also names the collider, owning prefab and failed fixed-support check on a rejected eye hit.</summary>
        public static Footprint Aim(Player player, Vector3 point, float reach, float skin, float alignment, out R refusal, out string detail)
            => AimFrom(player, null, point, reach, skin, alignment, out refusal, true, out detail);

        /// <summary>Read-only survey of the owner's capsule at a proposed world centre. Uses the
        /// same eye offset, solids and standing-route queries as a live footprint. A survey and
        /// its routes report Unavailable while any motion lease holds this player.</summary>
        public static Footprint Survey(Player player, Vector3 center, Vector3 point, float reach, float skin, float alignment, out R refusal)
            => AimFrom(player, center, point, reach, skin, alignment, out refusal, false, out _);

        /// <summary>Survey with the same rejected-eye-hit diagnostics as Aim.</summary>
        public static Footprint Survey(Player player, Vector3 center, Vector3 point, float reach, float skin, float alignment, out R refusal, out string detail)
            => AimFrom(player, center, point, reach, skin, alignment, out refusal, true, out detail);

        private static Footprint AimFrom(Player player, Vector3? center, Vector3 point, float reach, float skin, float alignment, out R refusal, bool describe, out string detail)
        {
            detail = null;
            refusal = R.Unavailable;
            if (!player || player != TraversalFrame.Local.Get() || !CreatureBodies.OwnsView(player) ||
                !Api.IsUsable(ServiceNames.SurfaceFootprints)) return null;
            if (center.HasValue && PlayerMotion.Controls(player)) return null;
            var eye = Eye.Call(player);
            if (center.HasValue)
            {
                if (!float.IsFinite(center.Value.sqrMagnitude)) { refusal = R.InvalidDimensions; return null; }
                eye += center.Value - BodyWorld.Capsule.Call(player).bounds.center;
            }
            var direction = point - eye;
            if (direction.sqrMagnitude > reach * reach) { refusal = R.OutOfReach; return null; }
            if (!Footprint.First(player, eye, direction.normalized, reach, out var hit, out bool full)) { refusal = full ? R.QueryBufferFull : R.NoSupport; return null; }
            string rejection = FixedRejection(hit, out var view, out var id, out var group);
            if (rejection != null)
            {
                refusal = R.NotFixed;
                if (describe)
                {
                    var collider = hit.collider;
                    var root = collider.GetComponentInParent<ZNetView>();
                    var components = collider.GetComponentsInParent<Component>(true);
                    detail = $"eye hit {collider.name} [{LayerMask.LayerToName(collider.gameObject.layer)}] at {hit.point:F3}, " +
                        $"root={(root ? root.name : collider.transform.root.name)}, components=" +
                        string.Join(",", Array.ConvertAll(components, c => c ? c.GetType().Name : "missing")) + $"; refused: {rejection}";
                }
                return null;
            }
            refusal = R.None;
            var rb = player.GetComponent<Rigidbody>();
            return new Footprint(player, new FixedSurface(rb, hit, view, id, group, default, skin, alignment), center);
        }

        public sealed partial class Footprint : ISurfaceFootprint, IWalkableFootprint, ISurfaceDiagnostics, ISurfaceAngles
        {
            private readonly Player _player;
            private FixedSurface _patch;
            private readonly FixedSurface aimedPatch;
            private readonly Matrix4x4 aimedTransform;
            private static readonly GameStaticField<int> Solids = Bind.StaticField<int>(D.Solid);
            private static readonly RaycastHit[] Hits = new RaycastHit[64];
            private static readonly Collider[] Parts = new Collider[64];
            private static readonly GameMethod<Func<Vector3, Vector3, float, Vector3, RaycastHit[], float, int, QueryTriggerInteraction, int>> Sweep =
                Bind.Method<Func<Vector3, Vector3, float, Vector3, RaycastHit[], float, int, QueryTriggerInteraction, int>>(D.Sweep);
            private Vector3? surveyCenter;
            internal Footprint(Player player, FixedSurface patch) : this(player, patch, null) { }
            internal Footprint(Player player, FixedSurface patch, Vector3? center)
            {
                _player = player;
                aimedPatch = _patch = patch;
                aimedTransform = supportTransform = patch._surface.transform.localToWorldMatrix;
                surveyCenter = center;
            }

            /// <summary>Advance a read-only survey to another capsule centre, in metres. Live footprints
            /// always use the actual player's bounds. As in live play, moving within one skin can reuse
            /// the last proven contacts after they are verified. This operation never moves a body.</summary>
            public bool MoveSurvey(Vector3 center)
            {
                if (!surveyCenter.HasValue || !CanMeasure || !float.IsFinite(center.sqrMagnitude)) return false;
                surveyCenter = center;
                checkedHere = false;
                return true;
            }
            private Bounds CapsuleBounds()
            {
                var bounds = BodyWorld.Capsule.Call(_player).bounds;
                if (surveyCenter.HasValue) bounds.center = surveyCenter.Value;
                return bounds;
            }
            /// <inheritdoc/>
            public R LastRefusal { get; private set; }
            /// <inheritdoc/>
            public float FaceDegrees { get; private set; }
            /// <inheritdoc/>
            public float LimitDegrees => SurfaceFit.Degrees(_patch._alignment);
            /// <inheritdoc/>
            public float LeftOffset { get; private set; }
            /// <inheritdoc/>
            public float RightOffset { get; private set; }
            /// <inheritdoc/>
            public float BootDegrees { get; private set; }
            /// <inheritdoc/>
            public float SweepLimitDegrees { get; private set; }
            private SurfaceResult RefuseSample(R reason, SurfaceResult result = SurfaceResult.Missing)
            {
                LastRefusal = reason;
                return result;
            }
            /// <summary>The original eye-ray contact, in world metres, before any boot samples.</summary>
            public Vector3 AimPoint => aimedPatch.Point;
            /// <summary>Outward normal of the selected support in world coordinates.</summary>
            public Vector3 Up => _patch.Normal;
            // A rock's cells share a view. Terrain tiles have separate Heightmaps: only join
            // independent fixed hits when the two surface planes meet at their actual tile edge.
            private bool Connected(Component a, Collider ca, Vector3 pa, Vector3 na,
                Component b, Collider cb, Vector3 pb, Vector3 nb, float skin)
            {
                if (a == b) return true;
                if (!(a is Heightmap) || !(b is Heightmap)) return false;
                if (!Facet(ca, pa, na).Joins(Facet(cb, pb, nb), skin, out var edge)) return false;
                // The original hits may lie on triangles away from the tile edge. Verify both
                // actual lips within the skin, even if their extrapolated planes would meet.
                var seam = V(edge);
                bool EdgeHit(Collider tile, out RaycastHit hit)
                {
                    var inward = Vector3.ProjectOnPlane(tile.bounds.center - seam, Vector3.up).normalized;
                    return First(_player, seam + inward * .002f + Vector3.up * (2 * skin), Vector3.down,
                        4 * skin, out hit, out _, Solids.Get()) && hit.collider == tile;
                }
                return EdgeHit(ca, out var left) && EdgeHit(cb, out var right) &&
                    Volund.Bodies.TerrainFacet.EdgeClear(left.point.y, right.point.y, seam.y, skin);
            }

            private static Volund.Bodies.TerrainFacet Facet(Collider c, Vector3 point, Vector3 normal)
            {
                var box = c.bounds;
                return new Volund.Bodies.TerrainFacet(new System.Numerics.Vector2(box.min.x, box.min.z),
                    new System.Numerics.Vector2(box.max.x, box.max.z), ToN(point), ToN(normal));
            }

            private bool ConnectedToPatch(Component group, RaycastHit hit) =>
                Connected(_patch._supportGroup, _patch._surface, checkedNormal == default ? _patch.Point : checkedFoot,
                    checkedNormal == default ? _patch.Normal : checkedNormal, group, hit.collider, hit.point, hit.normal, _patch._tolerance);

            /// <summary>Whether the other footprint passes the same-face check.</summary>
            public bool SameFace(Footprint other) => CompareFace(other) == R.None;
            /// <summary>Compare the original eye hits, even after sampling moved the measured
            /// footprint to its boot contact. A moved or removed original support fails.</summary>
            public R CompareHeldAim(Footprint other)
            {
                if (!CanMeasure || (other != null && !other.CanMeasure)) return R.Unavailable;
                if (!StillFixed(aimedPatch, aimedTransform)) return R.SupportChanged;
                return CompareFace(aimedPatch, other?.aimedPatch);
            }
            /// <summary>Return the first mismatch between the two measured faces, or None when they match.</summary>
            public R CompareFace(Footprint other)
            {
                if (other == null) return R.NoSupport;
                if ((surveyCenter.HasValue && !CanMeasure) || (other.surveyCenter.HasValue && !other.CanMeasure)) return R.Unavailable;
                return CompareFace(_patch, other._patch);
            }
            private R CompareFace(FixedSurface first, FixedSurface other)
            {
                if (other == null) return R.NoSupport;
                if (!Connected(first._supportGroup, first._surface, first.Point, first.Normal, other._supportGroup,
                    other._surface, other.Point, other.Normal, first._tolerance)) return R.DifferentSupportGroup;
                float dot = Vector3.Dot(other.Normal, first.Normal);
                FaceDegrees = SurfaceFit.Degrees(dot);
                return dot >= first._alignment ? R.None : R.FaceAngle;
            }

            internal static bool First(Player p, Vector3 from, Vector3 direction, float length, out RaycastHit hit, out bool full, int mask = Physics.DefaultRaycastLayers)
            {
                int count = LooseBindings.Ground.Call(from, direction, Hits, length, mask, QueryTriggerInteraction.Ignore);
                hit = default;
                full = count == Hits.Length;
                if (full) return false;
                for (int i = 0; i < count; ++i)
                {
                    var h = Hits[i];
                    if (!h.collider.transform.IsChildOf(p.transform) && (!hit.collider || h.distance < hit.distance)) hit = h;
                }
                return hit.collider;
            }

            internal static bool PivotClear(Player p, Vector3 head)
            {
                const float pivotRadius = .10f;
                if (Solids.Get() == 0) return false;
                int count = LooseBindings.Nearby.Call(head, head, pivotRadius, Parts, Solids.Get(), QueryTriggerInteraction.Ignore);
                if (count == Parts.Length) return false;
                for (int i = 0; i < count; ++i)
                    if (!Parts[i].transform.IsChildOf(p.transform)) return false;
                return true;
            }

            private R SupportAt(Vector3 from, Vector3 axis, float reach, R missing, out RaycastHit hit)
            {
                if (!First(_player, from, -axis, reach, out hit, out bool full, Solids.Get())) return full ? R.QueryBufferFull : missing;
                if (hit.rigidbody) return R.NotFixed;
                if (hit.collider == _patch._surface) return R.None;
                if (FixedRejection(hit, out _, out _, out var group) != null) return R.NotFixed;
                return ConnectedToPatch(group, hit) ? R.None : R.DifferentSupportGroup;
            }

            private R Clearance(Vector3 a, Vector3 b, float r, Vector3 travel, R blocked, int? layers = null)
                => Clearance(a, b, r, travel, blocked, layers ?? Solids.Get(), out _);

            private R Clearance(Vector3 a, Vector3 b, float r, Vector3 travel, R blocked, int layers,
                out (Collider Collider, float Distance) hit, bool skipSupport = false)
            {
                var end = Overlap(a + travel, b + travel, r, layers, blocked, skipSupport, out hit);
                if (end != R.None) return end;
                if (travel.sqrMagnitude == 0) return R.None;
                var count = Sweep.Call(a, b, r, travel.normalized, Hits, travel.magnitude, layers, QueryTriggerInteraction.Ignore);
                if (count == Hits.Length) return R.QueryBufferFull;
                for (int i = 0; i < count; ++i)
                    if (!Hits[i].collider.transform.IsChildOf(_player.transform) && !(skipSupport && SameTurnSupport(Hits[i].collider)))
                    {
                        hit = (Hits[i].collider, Hits[i].distance);
                        return blocked;
                    }
                return R.None;
            }

            private R Overlap(Vector3 a, Vector3 b, float radius, int layers, R blocked, bool skipSupport,
                out (Collider Collider, float Distance) hit)
            {
                hit = default;
                int count = LooseBindings.Nearby.Call(a, b, radius, Parts, layers, QueryTriggerInteraction.Ignore);
                if (count == Parts.Length) return R.QueryBufferFull;
                for (int i = 0; i < count; ++i)
                    if (!Parts[i].transform.IsChildOf(_player.transform) && !(skipSupport && SameTurnSupport(Parts[i])))
                    {
                        hit = (Parts[i], float.NaN);
                        return blocked;
                    }
                return R.None;
            }

            private bool SameTurnSupport(Collider c) => c == _patch._surface ||
                FixedRejection(c, out var view, out _, out var group) == null &&
                group == _patch._supportGroup && view == _patch._view;

            private struct TurnProbe : ITurnProbe
            {
                internal Footprint Face;
                internal int Mask;
                internal Vector3 Sole, Head, Travel;
                internal float Radius;
                internal TurnPass Pass;
                internal (Collider Collider, float Distance) Hit;

                public R Probe(N sole, N head, N travel, float radius, TurnPass pass)
                {
                    Sole = V(sole); Head = V(head); Travel = V(travel); Radius = radius;
                    Pass = pass;
                    bool skipSupport = pass == TurnPass.OtherRoots;
                    // Unity's capsule cast skips colliders already overlapping its origin.
                    if (travel != default)
                    {
                        var start = Face.Overlap(Sole, Head, radius, Mask, R.TurnBlocked, skipSupport, out Hit);
                        if (start != R.None) { Travel = default; return start; }
                    }
                    return Face.Clearance(Sole, Head, radius, Travel, R.TurnBlocked, Mask, out Hit, skipSupport);
                }
            }

            // A single inflated sweep for a facet turn can intersect the floor under the toes.
            // Split the rotation so even the furthest point on the capsule turns by at most the skin per segment.
            private R CheckTurn(Vector3 foot, Vector3 normal, float h, float r, float skin)
            {
                return SweepTurn(checkedFoot, checkedNormal, foot, normal, h, r, skin);
            }

            private R SweepTurn(Vector3 fromFoot, Vector3 fromNormal, Vector3 foot, Vector3 normal, float h, float r, float skin,
                bool fitted = false)
            {
                float angle = Vector3.Angle(fromNormal, normal) * Mathf.Deg2Rad;
                float lever = 2 * h - r + skin;
                // Refuse before any cast if full coverage would exceed the per-turn budget.
                int count = SurfaceFit.TurnSegments(angle, lever, skin);
                if (count == 0) return R.TurnBudget;
                var axis = fromNormal;
                var basePoint = fromFoot;
                for (int i = 1; i <= count; ++i)
                {
                    float fraction = (float)i / count;
                    var next = Vector3.Lerp(fromFoot, foot, fraction);
                    var sole = basePoint + axis * (r + skin);
                    var head = basePoint + axis * lever;
                    float radius = r - skin + lever * angle / count;
                    int mask = Solids.Get();
                    var travel = next - basePoint;
                    var nextAxis = Vector3.Slerp(fromNormal, normal, fraction);
                    var pass = TurnPass.Original;
                    var clearance = Clearance(sole, head, radius, travel, R.TurnBlocked, mask, out var hit);
                    if (fitted && clearance == R.TurnBlocked && radius > r - skin && SameTurnSupport(hit.Collider))
                    {
                        var probe = new TurnProbe { Face = this, Mask = mask };
                        clearance = SupportTurn.Check(ref probe, ToN(basePoint), ToN(next), ToN(axis), ToN(nextAxis),
                            r + skin, lever, r - skin, radius, angle / count);
                        sole = probe.Sole; head = probe.Head; travel = probe.Travel; radius = probe.Radius; hit = probe.Hit;
                        pass = probe.Pass;
                    }
                    if (clearance != R.None)
                    {
                        if (traceSurveyTurns && clearance == R.TurnBlocked)
                            turnHit = new SurveyTurnHit(hit.Collider, _patch._surface, i, count, mask, sole, head,
                                travel, nextAxis, r - skin, radius, hit.Distance, pass);
                        return clearance;
                    }
                    axis = nextAxis;
                    basePoint = next;
                }
                return R.None;
            }

            private static Vector3 V(N v) => new Vector3(v.X, v.Y, v.Z);
            private Vector3 checkedCenter, checkedFoot, checkedNormal, checkedAxis;
            private RaycastHit sampled;
            private bool checkedHere;

            /// <inheritdoc/>
            public SurfaceResult Sample(N travel, N heading, float reach, float width, float skin, out N feet, out N normal, out float separation)
            {
                LastRefusal = R.None;
                sampled = default;
                leadingGround = default;
                feet = normal = default;
                separation = 0;
                if (!CanMeasure) { checkedHere = false; return RefuseSample(R.Unavailable); }
                if (travel == default) checkedHere = false;
                else if (!checkedHere) return RefuseSample(R.UncheckedPose);
                var bounds = CapsuleBounds();
                FootingHistory<Contacts>.Proof proof = default;
                bool nearProof = travel == default && footing.TryAt(ToN(bounds.center), heading, ToN(bounds.extents), reach, width, skin, out proof);
                if (travel != default) footing.ForgetProposal();
                if (!StillFixed(_patch, supportTransform)) return RefuseSample(R.SupportChanged);
                if (nearProof && !proof.Contacts.Unchanged(_player, V(proof.Center), reach)) return RefuseSample(R.SupportChanged);
                var result = Measure(bounds, travel, heading, reach, width, skin, out feet, out normal, out separation);
                if (nearProof && result == SurfaceResult.Missing && SurfaceFit.Borderline(LastRefusal))
                    return AtFooting(bounds, proof, out feet, out normal, out separation);
                return result;
            }

            private SurfaceResult Measure(Bounds bounds, N travel, N heading, float reach, float width, float skin,
                out N feet, out N normal, out float separation)
            {
                feet = normal = default;
                separation = 0;
                if (travel != default && (checkedCenter - bounds.center).sqrMagnitude > skin * skin)
                {
                    checkedHere = false;
                    return RefuseSample(R.PoseMoved);
                }
                float r = Mathf.Max(bounds.extents.x, bounds.extents.z), h = bounds.extents.y;
                if (skin <= 0 || r <= skin || h < r || width <= 0) return RefuseSample(R.InvalidDimensions, SurfaceResult.Obstructed);
                SweepLimitDegrees = SurfaceFit.SweepLimit(2 * h - r + skin, skin);
                var step = V(travel);
                var to = bounds.center + step;
                // The actual and proposed feet for one step must be projected along the same ray,
                // including at a seam where the new contact has a different normal.
                var axis = travel == default ? (checkedNormal == default ? Up : checkedNormal) : checkedAxis;
                var across = Vector3.Cross(axis, V(heading)).normalized * (width * .5f);
                var reason = SupportAt(to, axis, reach, R.NoSupport, out var middle);
                if (reason != R.None) return RefuseSample(reason);
                var dot = Vector3.Dot(middle.normal, axis);
                FaceDegrees = SurfaceFit.Degrees(dot);
                if (dot < _patch._alignment) return RefuseSample(R.FaceAngle);
                if (travel != default)
                {
                    dot = Vector3.Dot(middle.normal, checkedNormal);
                    FaceDegrees = SurfaceFit.Degrees(dot);
                    if (dot < _patch._alignment) return RefuseSample(R.FaceAngle);
                    if (SurfaceFit.TurnSegments(FaceDegrees * Mathf.Deg2Rad, 2 * h - r + skin, skin) == 0)
                        return RefuseSample(R.TurnBudget, SurfaceResult.Obstructed);
                }
                reason = SupportAt(to + across, axis, reach, R.LeftBootMissing, out var left);
                if (reason != R.None) return RefuseSample(reason);
                reason = SupportAt(to - across, axis, reach, R.RightBootMissing, out var right);
                if (reason != R.None) return RefuseSample(reason);
                Vector3 foot = middle.point, n = middle.normal;
                LeftOffset = Vector3.Dot(left.point - foot, n);
                RightOffset = Vector3.Dot(right.point - foot, n);
                float between = Vector3.Dot(left.normal, right.normal);
                BootDegrees = SurfaceFit.Degrees(between);
                if (!SurfaceFit.BothFeet(LeftOffset, Vector3.Dot(left.normal, n), RightOffset, Vector3.Dot(right.normal, n),
                    between, width * .5f, _patch._alignment, skin))
                    return RefuseSample(R.BootsNotCoplanar);
                float margin = r - skin;
                var bodyAxis = Vector3.up * (h - r);
                reason = Clearance(bounds.center - bodyAxis, bounds.center + bodyAxis, margin, step, R.UprightBlocked);
                if (reason != R.None) return RefuseSample(reason, SurfaceResult.Obstructed);
                var sole = foot + n * (r + skin);
                var head = sole + n * (2 * (h - r));
                if (step.sqrMagnitude > 0)
                {
                    // Sweep from the actual checked pose. A parallel ledge across a gap can have
                    // exactly the same normal. It cannot advance the displayed feet across the gap.
                    if (Mathf.Abs(Vector3.Dot(foot - checkedFoot, checkedNormal)) > skin) return RefuseSample(R.FootDiscontinuity);
                    reason = CheckTurn(foot, n, h, r, skin);
                    if (reason != R.None) return RefuseSample(reason, SurfaceResult.Obstructed);
                }
                reason = Clearance(sole, head, margin, default, R.DisplayBlocked);
                if (reason != R.None) return RefuseSample(reason, SurfaceResult.Obstructed);
                if (travel == default && !CheckHere(middle, bounds.center, axis, skin)) return RefuseSample(R.NotFixed);
                footing.Save(travel == default, new FootingHistory<Contacts>.Proof
                {
                    Center = ToN(to), Extents = ToN(bounds.extents), Heading = heading, Reach = reach, Width = width, Skin = skin,
                    Contacts = new Contacts { Middle = new Witness(middle), Left = new Witness(left), Right = new Witness(right), Axis = axis, Across = across }
                });
                sampled = middle;
                feet = ToN(foot);
                normal = ToN(n);
                separation = h - middle.distance;
                return SurfaceResult.Clear;
            }
        }
    }
}
