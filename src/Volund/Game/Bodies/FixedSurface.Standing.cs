using System;
using UnityEngine;
using Volund.Contracts;
using Volund.Control;
using Volund.Bodies;
using D = Volund.Registry.Dependencies.SurfaceDependencies;
using R = Volund.Contracts.SurfaceRefusal;
using N = System.Numerics.Vector3;

namespace Volund.Game
{
    public sealed partial class FixedSurface
    {
        public sealed partial class Footprint
        {
            private static readonly GameMethod<Func<Character, float>> SlideAngle = Bind.Method<Func<Character, float>>(D.SlideAngle);
            private static readonly GameField<Character, float> GroundAge =
                Bind.Field<Character, float>(Registry.Dependencies.MotionDependencies.LastGroundTouch);
            // Check on every use, including routes retained before the lease began.
            private bool CanMeasure => !Callbacks.Guard.ShutdownPending && Api.IsUsable(ServiceNames.SurfaceFootprints) &&
                _player && _player == TraversalFrame.Local.Get() && CreatureBodies.OwnsView(_player) &&
                (!surveyCenter.HasValue || !PlayerMotion.Controls(_player));

            private static readonly int CharacterLayers = LocalCharacters | RemoteCharacters |
                LayerMask.GetMask("character_noenv", "character_ghost");
            /// <inheritdoc/>
            public float WalkableNormalY => Mathf.Cos(SlideAngle.Call(_player) * Mathf.Deg2Rad);
            /// <inheritdoc/>
            public bool LandingOccupied { get; private set; }

            private bool UprightClear(Bounds bounds, Vector3 center, Vector3 step, float skin, R obstruction)
            {
                float radius = Mathf.Max(bounds.extents.x, bounds.extents.z);
                var axis = Vector3.up * (bounds.extents.y - radius);
                LastRefusal = Clearance(center - axis, center + axis, radius - skin, step, obstruction);
                if (LastRefusal != R.None) return false;
                LastRefusal = Clearance(center - axis, center + axis, radius, step, R.LandingOccupied, CharacterLayers);
                LandingOccupied = LastRefusal != R.None;
                return !LandingOccupied;
            }

            private IStandingRoute RefuseRoute(R reason) { LastRefusal = reason; return null; }

            private R RouteStart(float skin)
            {
                LastRefusal = R.None;
                LandingOccupied = false;
                if (!CanMeasure) return R.Unavailable;
                if (!checkedHere) return R.UncheckedPose;
                if (!(skin > 0)) return R.InvalidDimensions;
                return StillFixed(_patch, supportTransform) ? R.None : R.SupportChanged;
            }

            /// <inheritdoc/>
            public IStandingRoute FindWalkOnRoute(float skin) => WalkOn(sampled, skin);

            private IStandingRoute WalkOn(RaycastHit contact, float skin)
            {
                var reason = RouteStart(skin);
                if (reason != R.None) return RefuseRoute(reason);
                if (!contact.collider) return RefuseRoute(R.NoSupport);
                if (contact.normal.y < WalkableNormalY) return RefuseRoute(R.NotWalkable);
                if (!Dry(contact.point)) return RefuseRoute(R.Wet);
                if (FixedRejection(contact, out var view, out var id, out var group) != null) return RefuseRoute(R.NotFixed);
                if (!ConnectedToPatch(group, contact)) return RefuseRoute(R.DifferentSupportGroup);
                var bounds = CapsuleBounds();
                float radius = Mathf.Max(bounds.extents.x, bounds.extents.z);
                if (radius <= skin) return RefuseRoute(R.InvalidDimensions);
                if ((bounds.center - checkedCenter).sqrMagnitude > skin * skin) return RefuseRoute(R.PoseMoved);
                // Place the rounded sole tangent to the measured face at the point the boots reached.
                // The upright approach may be slightly diagonal on a slope.
                var dest = contact.point + contact.normal * radius + Vector3.up * (bounds.extents.y - radius);
                // At a rounded transition the downhill part under the capsule can still be steep.
                // Require continuous fixed ground beneath its centre even there.
                if (!First(_player, dest, Vector3.down, bounds.extents.y + radius, out var below, out bool full, Solids.Get()))
                    return RefuseRoute(full ? R.QueryBufferFull : R.NoGroundBelow);
                if (FixedRejection(below, out _, out _, out var belowGroup) != null) return RefuseRoute(R.NotFixed);
                if (!Connected(group, contact.collider, contact.point, contact.normal, belowGroup, below.collider,
                    below.point, below.normal, skin)) return RefuseRoute(R.DifferentSupportGroup);
                if (!Dry(below.point)) return RefuseRoute(R.Wet);
                if (!UprightClear(bounds, bounds.center, dest - bounds.center, skin, R.WalkOnBlocked)) return null;
                var support = new FixedSurface(_patch._body, contact, view, id, group, default, skin, _patch._alignment);
                return new StandingRoute(this, support, dest, bounds.center.y, skin);
            }

            /// <inheritdoc/>
            public IStandingRoute FindStandingRoute(float reach, float skin)
            {
                var reason = RouteStart(skin);
                if (reason != R.None) return RefuseRoute(reason);
                if (!(reach > skin) || !float.IsFinite(reach)) return RefuseRoute(R.InvalidDimensions);
                var bounds = CapsuleBounds();
                float radius = Mathf.Max(bounds.extents.x, bounds.extents.z);
                if (skin >= radius) return RefuseRoute(R.InvalidDimensions);
                if ((bounds.center - checkedCenter).sqrMagnitude > skin * skin) return RefuseRoute(R.PoseMoved);
                var inward = -Vector3.ProjectOnPlane(checkedNormal, Vector3.up).normalized;
                if (inward == default) return RefuseRoute(R.NoInwardDirection);
                var above = checkedFoot + inward * (radius + 2 * skin) + Vector3.up * reach;
                if (!First(_player, above, Vector3.down, reach + skin, out var top, out bool full, Solids.Get()))
                    return RefuseRoute(full ? R.QueryBufferFull : R.NoTop);
                if (Vector3.Distance(checkedFoot, top.point) > reach) return RefuseRoute(R.TopBeyondReach);
                if (FixedRejection(top, out var view, out var id, out var group) != null) return RefuseRoute(R.NotFixed);
                float minUp = WalkableNormalY;
                if (top.normal.y <= 0 || top.normal.y < minUp) return RefuseRoute(R.NotWalkable);
                if (!Dry(top.point)) return RefuseRoute(R.Wet);
                var side = Vector3.Cross(Vector3.up, inward);
                Span<N> rimNormals = stackalloc N[4];
                for (int i = 0; i < 4; ++i)
                {
                    var offset = (i < 2 ? inward : side) * ((i % 2 == 0 ? 1 : -1) * (radius - skin));
                    if (!First(_player, above + offset, Vector3.down, reach + radius, out var edge, out full, Solids.Get()))
                        return RefuseRoute(full ? R.QueryBufferFull : R.RimMissing);
                    if (edge.normal.y < minUp) return RefuseRoute(R.RimNotWalkable);
                    if (FixedRejection(edge, out _, out _, out var edgeGroup) != null) return RefuseRoute(R.NotFixed);
                    if (!Connected(group, top.collider, top.point, top.normal, edgeGroup, edge.collider, edge.point, edge.normal, skin))
                        return RefuseRoute(R.DifferentSupportGroup);
                    if (!SurfaceFit.Fits(Vector3.Dot(edge.point - top.point, top.normal), Vector3.Dot(edge.normal, top.normal),
                        radius - skin, _patch._alignment, skin) ||
                        !SurfaceFit.Neighbours(ToN(edge.normal), rimNormals.Slice(0, i), _patch._alignment))
                        return RefuseRoute(R.RimNotCoplanar);
                    rimNormals[i] = ToN(edge.normal);
                }

                // On a slope the spherical sole touches before its lowest point reaches the ground.
                var destination = top.point + Vector3.up * (bounds.extents.y + radius * (1 / top.normal.y - 1));
                float height = Mathf.Max(bounds.center.y, destination.y) + radius + skin;
                var lift = new Vector3(bounds.center.x, height, bounds.center.z);
                var over = new Vector3(destination.x, height, destination.z);
                if (!UprightClear(bounds, bounds.center, lift - bounds.center, skin, R.LiftBlocked) ||
                    !UprightClear(bounds, lift, over - lift, skin, R.CrossingBlocked) ||
                    !UprightClear(bounds, over, destination - over, skin, R.DescentBlocked)) return null;
                var support = new FixedSurface(_patch._body, top, view, id, group, default, skin, _patch._alignment);
                return new StandingRoute(this, support, destination, height, skin);
            }

            private static bool Dry(Vector3 point) => LooseBindings.Liquid.Call(point, 1f, LiquidType.All) < point.y;

            private sealed class StandingRoute : IStandingRoute, ISurfaceDiagnostics
            {
                private readonly Footprint footprint;
                private readonly FixedSurface support;
                private readonly Matrix4x4 landingTransform;
                private readonly float skin;
                public R LastRefusal => footprint.LastRefusal;
                public N Destination { get; }
                public float CrossingHeight { get; }
                internal StandingRoute(Footprint footprint, FixedSurface support, Vector3 destination, float height, float skin)
                {
                    this.footprint = footprint;
                    this.support = support;
                    landingTransform = support._surface.transform.localToWorldMatrix;
                    this.skin = skin;
                    Destination = ToN(destination);
                    CrossingHeight = height;
                }

                public bool Measure(out N center, out bool grounded)
                {
                    center = default;
                    grounded = false;
                    footprint.LandingOccupied = false;
                    footprint.LastRefusal = R.None;
                    if (!footprint.CanMeasure) return Refuse(R.Unavailable);
                    if (!StillFixed(footprint._patch, footprint.supportTransform) || !StillFixed(support, landingTransform)) return Refuse(R.SupportChanged);
                    if (!Dry(support.Point)) return Refuse(R.Wet);
                    var bounds = footprint.CapsuleBounds();
                    center = ToN(bounds.center);
                    var player = footprint._player;
                    var ground = !footprint.surveyCenter.HasValue && CreatureBodies.Ground.Call(player) ? GroundCollider.Call(player) : null;
                    // On a seam Valheim can select the contact beside the one hit by the centre ray.
                    grounded = ground && GroundAge.Get(player) <= Time.fixedDeltaTime && CreatureBodies.Normal.Get(player).y >= footprint.WalkableNormalY &&
                        (ground == support._surface || FixedRejection(ground, out _, out _, out var group) == null &&
                            (group == support._supportGroup || group is Heightmap && support._supportGroup is Heightmap));
                    return footprint.UprightClear(bounds, V(Destination), default, skin, R.LandingBlocked);
                }
                private bool Refuse(R reason) { footprint.LastRefusal = reason; return false; }

                public bool ClearStep(N displacement)
                {
                    footprint.LandingOccupied = false;
                    footprint.LastRefusal = R.None;
                    if (!footprint.CanMeasure) return Refuse(R.Unavailable);
                    if (!float.IsFinite(displacement.LengthSquared())) return Refuse(R.InvalidDimensions);
                    var bounds = footprint.CapsuleBounds();
                    return footprint.UprightClear(bounds, bounds.center, V(displacement), skin, R.RouteStepBlocked);
                }
            }
        }
    }
}
