using System;
using UnityEngine;
using Volund.Bodies;
using Volund.Contracts;
using N = System.Numerics.Vector3;
using R = Volund.Contracts.SurfaceRefusal;

namespace Volund.Game
{
    public sealed partial class FixedSurface
    {
        /// <summary>Tracks the selected support and measures footing and capsule clearance on it.</summary>
        public sealed partial class Footprint : IFittedFootprint, IFittedRayDiagnostics, IFittedWalkOnFootprint, IFittedRestTrail, ICommandedRestTrail, ICheckedCapsuleCenter
        {
            private readonly RaycastHit[] discHits = new RaycastHit[9];
            private readonly Witness[] restContacts = new Witness[9];
            private DiscRest rest;
            private DiscTrail trail;
            private N fitExtents;
            /// <inheritdoc/>
            public N Retrace(N proposedTravel, in FittedFootprintSettings settings) =>
                checkedHere && trail != null ? trail.Retrace(rest, ToN(checkedCenter), fitExtents, proposedTravel, settings) : proposedTravel;
            /// <inheritdoc/>
            public N CheckedCenter => ToN(checkedCenter);
            /// <inheritdoc/>
            public RestWalkCommand LastWalk => trail?.LastWalk ?? default;
            /// <inheritdoc/>
            public void RecordWalk(RestWalkCommand command) { if (trail != null) trail.Pending = command; }
            /// <inheritdoc/>
            public void CancelReturn() => trail?.CancelReturn();
            /// <inheritdoc/>
            public bool TryReturn(in FittedFootprintSettings settings, out N travel)
            {
                travel = default;
                return checkedHere && trail != null && trail.TryReturn(rest, ToN(checkedCenter), fitExtents, settings, out travel);
            }
            /// <inheritdoc/>
            public void ClearTrail() => trail?.Clear();
            private RaycastHit leadingGround;
            /// <inheritdoc/>
            public bool WalkableAhead => leadingGround.collider;
            /// <inheritdoc/>
            public IStandingRoute FindWalkOnAhead(float skin) => WalkOn(leadingGround, skin);
            /// <inheritdoc/>
            public N DisplayNormal { get; private set; }
            private readonly DiscRayReading[] readings = new DiscRayReading[9];
            private int raysCast;
            /// <inheritdoc/>
            public ReadOnlySpan<DiscRayReading> Rays => readings.AsSpan(0, raysCast);
            /// <inheritdoc/>
            public bool HasMeasuredPlane { get; private set; }
            /// <inheritdoc/>
            public R FitRefusal { get; private set; }
            /// <inheritdoc/>
            public int RaysHit { get; private set; }
            /// <inheritdoc/>
            public float LargestResidual { get; private set; }
            /// <inheritdoc/>
            public float WorstRayDegrees { get; private set; }

            private bool SameRestContacts(in FittedFootprintSettings s)
            {
                for (int i = 0; i < s.RayCount; ++i)
                {
                    var offset = V(DiscFooting.Offset(i, rest.Axis, s));
                    if (!restContacts[i].StillThere(_player, V(rest.Center) + offset, V(rest.Axis), s.Reach)) return false;
                }
                return true;
            }

            /// <inheritdoc/>
            public SurfaceResult SampleFitted(N travel, in FittedFootprintSettings s, float seconds,
                out N feet, out N normal, out float separation)
            {
                feet = normal = default;
                separation = 0;
                LastRefusal = R.None;
                raysCast = 0;
                HasMeasuredPlane = false;
                FitRefusal = R.None;
                LargestResidual = WorstRayDegrees = FaceDegrees = 0;
                RaysHit = 0;
                bool actual = travel == default;
                leadingGround = default;
                if (actual) checkedHere = false;
                if (!CanMeasure) return RefuseSample(R.Unavailable);
                if (!DiscFooting.Valid(s) || !float.IsFinite(travel.LengthSquared()) || !(seconds >= 0 && float.IsFinite(seconds)))
                    return RefuseSample(R.InvalidDimensions, SurfaceResult.Obstructed);
                if (!StillFixed(_patch, supportTransform)) return RefuseSample(R.SupportChanged);
                var bounds = CapsuleBounds();
                float h = bounds.extents.y, r = Mathf.Max(bounds.extents.x, bounds.extents.z);
                if (r <= s.Skin || h < r) return RefuseSample(R.InvalidDimensions, SurfaceResult.Obstructed);
                if (!actual && (!checkedHere || !rest.Proven)) return RefuseSample(R.UncheckedPose);
                if (!actual && Vector3.Distance(checkedCenter, bounds.center) > s.Skin) return RefuseSample(R.PoseMoved);
                SweepLimitDegrees = SurfaceFit.SweepLimit(2 * h - r + s.Skin, s.Skin);
                var step = V(travel);
                var pose = rest.At(ToN(bounds.center), ToN(bounds.extents), travel, ToN(Up), s, trail ??= new DiscTrail());
                var to = V(pose.Target);
                var axis = V(pose.Axis);
                Span<DiscHit> rays = stackalloc DiscHit[s.RayCount];
                for (int i = 0; i < rays.Length; ++i)
                {
                    var offset = DiscFooting.Offset(i, pose.Axis, s);
                    var reason = SupportAt(to + V(offset), axis, s.Reach, R.NoSupport, out var hit);
                    discHits[i] = hit;
                    rays[i] = new DiscHit { Offset = offset, Point = ToN(hit.point), Normal = ToN(hit.normal), Reason = reason };
                }
                var refusal = DiscFooting.Measure(rays, pose.Axis, travel, pose.Reference, rest.Foot,
                    rest.Proven ? _patch._alignment : -1f, WalkableNormalY, s, readings, out var fit);
                RaysHit = fit.Hits;
                raysCast = rays.Length;
                FitRefusal = refusal;
                HasMeasuredPlane = fit.Normal != default;
                LargestResidual = fit.Residual;
                WorstRayDegrees = fit.Degrees;
                var n = V(fit.Normal);
                var foot = V(fit.Foot);
                if (n != default) FaceDegrees = Vector3.Angle(V(pose.Reference), n);
                bool retained = false;
                var middle = discHits[0];
                if (refusal != R.None)
                {
                    // History can add a stationary hold only. A changed witness gets a fresh measurement
                    // above, and a failed proposed step never draws on (or supplies) a remembered pose.
                    if (!pose.MayRetain(refusal) || !SameRestContacts(s)) return RefuseSample(refusal);
                    retained = true;
                    foot = V(rest.Foot);
                    n = V(rest.Normal);
                    middle = restContacts[0].Hit;
                }
                if (!actual && FaceDegrees > SweepLimitDegrees) return RefuseSample(R.TurnBudget, SurfaceResult.Obstructed);
                if (!actual && !DiscPose.FeetContinuous(ToN(checkedFoot), ToN(checkedNormal), fit.Foot, fit.Normal, s))
                    return RefuseSample(R.FootDiscontinuity);
                var upright = Vector3.up * (h - r);
                var blocked = Clearance(bounds.center - upright, bounds.center + upright, r - s.Skin, step, R.UprightBlocked);
                var display = DiscFooting.Display(DisplayNormal, ToN(n), seconds,
                    rest.Proven ? Vector3.Distance(checkedCenter, to) : 0, s);
                if (blocked != R.None) return RefuseSample(blocked, SurfaceResult.Obstructed);
                blocked = DisplayClearance(foot, V(display), h, r, s.Skin);
                if (DiscFooting.MayKeepDisplay(actual, blocked, DisplayNormal, display, ToN(n), s))
                {
                    display = DisplayNormal;
                    blocked = DisplayClearance(foot, V(display), h, r, s.Skin);
                }
                if (blocked != R.None) return RefuseSample(blocked, SurfaceResult.Obstructed);
                if (actual)
                {
                    if (!CheckHere(middle, bounds.center, axis, s.Skin)) return RefuseSample(R.NotFixed);
                    checkedFoot = foot;
                    checkedNormal = n;
                    DisplayNormal = display;
                    if (!retained)
                    {
                        var nextRest = new DiscRest(pose.Target, ToN(bounds.extents), pose.Axis, fit.Foot, fit.Normal, s);
                        fitExtents = ToN(bounds.extents);
                        trail.Save(rest, nextRest, fitExtents, s);
                        rest = nextRest;
                        for (int i = 0; i < rays.Length; ++i) restContacts[i] = new Witness(discHits[i]);
                    }
                    trail.ConsumeReached(ToN(checkedCenter), ToN(bounds.extents), s);
                }
                else
                {
                    int ahead = DiscFooting.WalkableContactAhead(rays, readings, travel, pose.Reference, fit.Normal,
                        _patch._alignment, WalkableNormalY, s.Skin);
                    if (ahead >= 0) leadingGround = discHits[ahead];
                }
                sampled = middle;
                normal = ToN(n);
                feet = ToN(foot);
                separation = retained ? 0 : h - Vector3.Dot(to - foot, n);
                return SurfaceResult.Clear;
            }

            private R DisplayClearance(Vector3 foot, Vector3 display, float h, float r, float skin)
            {
                if (rest.Proven)
                {
                    var result = SweepTurn(checkedFoot, V(DisplayNormal), foot, display, h, r, skin, fitted: true);
                    if (result != R.None) return result;
                }
                var sole = foot + display * (r + skin);
                return Clearance(sole, sole + display * (2 * (h - r)), r - skin, default, R.DisplayBlocked);
            }
        }
    }
}
