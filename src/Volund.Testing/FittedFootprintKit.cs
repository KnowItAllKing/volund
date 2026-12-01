using System;
using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using R = Volund.Contracts.SurfaceRefusal;

namespace Volund.Testing
{
    /// <summary>A measured point and unit normal, or a refusal such as a missing ray or a foreign support group.</summary>
    public readonly struct DiscContactKit
    {
        /// <summary>Contact position in world metres.</summary>
        public readonly Vector3 Point;
        /// <summary>Outward contact normal in world space.</summary>
        public readonly Vector3 Normal;
        /// <summary>Reason the probe failed, or None for a valid contact.</summary>
        public readonly SurfaceRefusal Refusal;
        /// <summary>Record the contact point, normal and outcome of a disc probe.</summary>
        public DiscContactKit(Vector3 point, Vector3 normal, SurfaceRefusal refusal = SurfaceRefusal.None)
        { Point = point; Normal = normal; Refusal = refusal; }
    }

    /// <summary>Script support geometry, probe results and clearance for surface traversal.</summary>
    public sealed partial class SurfaceFootprintKit : IFittedFootprint, IFittedRayDiagnostics, IFittedWalkOnFootprint, IFittedRestTrail, ICommandedRestTrail, ICheckedCapsuleCenter
    {
        /// <summary>Ray index, world origin and outward casting axis. Called identically at a proposed and actual centre.</summary>
        public Func<int, Vector3, Vector3, DiscContactKit> DiscContact;
        /// <summary>Result of sweeping to this display orientation and checking its capsule at the measured foot.</summary>
        public Func<Vector3, SurfaceRefusal> DisplayClearance;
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
        public float WorstRayDegrees { get; private set; }
        /// <inheritdoc/>
        public float LargestResidual { get; private set; }
        /// <inheritdoc/>
        public Vector3 DisplayNormal { get; private set; }
        /// <summary>Actual upright capsule half-extents in metres. Changes count toward the rest proof's skin.</summary>
        public Vector3 CapsuleExtents = new(.4f, .9f, .4f);
        private DiscRest rest;
        private DiscTrail trail;
        /// <inheritdoc/>
        public Vector3 Retrace(Vector3 proposedTravel, in FittedFootprintSettings settings) =>
            checkedHere && trail != null ? trail.Retrace(rest, checkedFitCenter, CapsuleExtents, proposedTravel, settings) : proposedTravel;
        /// <inheritdoc/>
        public Vector3 CheckedCenter => checkedFitCenter;
        /// <inheritdoc/>
        public RestWalkCommand LastWalk => trail?.LastWalk ?? default;
        /// <inheritdoc/>
        public void RecordWalk(RestWalkCommand command) { if (trail != null) trail.Pending = command; }
        /// <inheritdoc/>
        public void CancelReturn() => trail?.CancelReturn();
        /// <inheritdoc/>
        public bool TryReturn(in FittedFootprintSettings settings, out Vector3 travel)
        {
            travel = default;
            return checkedHere && trail != null && trail.TryReturn(rest, checkedFitCenter, CapsuleExtents, settings, out travel);
        }
        /// <inheritdoc/>
        public void ClearTrail() => trail?.Clear();
        /// <summary>Derive separation from capsule half-height and the measured plane, as the game
        /// does. Otherwise use the test's explicit Separation value.</summary>
        public bool MeasureDiscSeparation;
        /// <inheritdoc/>
        public bool WalkableAhead { get; private set; }
        /// <inheritdoc/>
        public IStandingRoute FindWalkOnAhead(float skin) => WalkOn(WalkableAhead, skin);
        private Vector3 checkedFitCenter, checkedFitFoot, checkedFitNormal;
        private int restRevision;
        private readonly DiscHit[] witnesses = new DiscHit[9];

        private DiscContactKit ReadRay(int i, Vector3 origin, Vector3 axis) =>
            DiscContact?.Invoke(i, origin, axis) ??
                new DiscContactKit(origin - axis * (Vector3.Dot(origin - Feet, Normal) / Vector3.Dot(axis, Normal)), Normal);

        private bool ContactsUnchanged(in FittedFootprintSettings s)
        {
            if (restRevision != SupportRevision) return false;
            for (int i = 0; i < s.RayCount; i++)
            {
                var old = witnesses[i];
                var hit = ReadRay(i, rest.Center + old.Offset, rest.Axis);
                if (hit.Refusal != old.Reason || hit.Point != old.Point || hit.Normal != old.Normal) return false;
            }
            return true;
        }

        /// <inheritdoc/>
        public SurfaceResult SampleFitted(Vector3 travel, in FittedFootprintSettings s, float seconds,
            out Vector3 feet, out Vector3 normal, out float separation)
        {
            Proposed = travel;
            bool actual = travel == default;
            WalkableAhead = false;
            feet = normal = default;
            separation = Separation;
            LastRefusal = R.None;
            LargestResidual = WorstRayDegrees = FaceDegrees = 0;
            RaysHit = 0;
            raysCast = 0;
            HasMeasuredPlane = false;
            FitRefusal = R.None;
            if (actual) checkedHere = false;
            SurfaceResult Fail(R why, SurfaceResult result = SurfaceResult.Missing)
            { LastRefusal = why; return result; }
            if (!DiscFooting.Valid(s) || !float.IsFinite(travel.LengthSquared()) || !(seconds >= 0 && float.IsFinite(seconds)))
                return Fail(R.InvalidDimensions, SurfaceResult.Obstructed);
            if (!SupportPresent) return Fail(R.SupportChanged);
            if (!actual && (!checkedHere || !rest.Proven)) return Fail(R.UncheckedPose);
            if (!actual && Vector3.Distance(checkedFitCenter, Center) > s.Skin) return Fail(R.PoseMoved);
            var status = actual ? Here : Ahead;
            if (status != SurfaceResult.Clear) return Fail(SampleReason(actual ? HereRefusal : AheadRefusal, status), status);
            var pose = rest.At(Center, CapsuleExtents, travel, Normal, s, trail ??= new DiscTrail());
            var axis = pose.Axis;
            Span<DiscHit> rays = stackalloc DiscHit[s.RayCount];
            for (int i = 0; i < rays.Length; i++)
            {
                var offset = DiscFooting.Offset(i, axis, s);
                var origin = pose.Target + offset;
                var hit = ReadRay(i, origin, axis);
                rays[i] = new DiscHit { Offset = offset, Point = hit.Point, Normal = hit.Normal, Reason = hit.Refusal };
            }
            var why = DiscFooting.Measure(rays, axis, travel, pose.Reference, rest.Foot, rest.Proven ? Alignment : -1f, WalkableNormalY, s, readings, out var fit);
            LargestResidual = fit.Residual;
            WorstRayDegrees = fit.Degrees;
            RaysHit = fit.Hits;
            raysCast = rays.Length;
            FitRefusal = why;
            HasMeasuredPlane = fit.Normal != default;
            FaceDegrees = fit.Normal == default ? 0 : SurfaceFit.Degrees(Vector3.Dot(pose.Reference, fit.Normal));
            bool retained = why != R.None;
            if (retained && (!pose.MayRetain(why) || !ContactsUnchanged(s))) return Fail(why);
            feet = retained ? rest.Foot : fit.Foot;
            normal = retained ? rest.Normal : fit.Normal;
            if (!actual && TurnLever.HasValue)
            {
                SweepLimitDegrees = SurfaceFit.SweepLimit(TurnLever.Value, s.Skin);
                if (FaceDegrees > SweepLimitDegrees) return Fail(R.TurnBudget, SurfaceResult.Obstructed);
            }
            if (!actual && !DiscPose.FeetContinuous(checkedFitFoot, checkedFitNormal, feet, normal, s)) return Fail(R.FootDiscontinuity);
            var display = DiscFooting.Display(DisplayNormal, normal, seconds, rest.Proven ? Vector3.Distance(checkedFitCenter, pose.Target) : 0, s);
            var blocked = MeasureDisplay(feet, display, s.Skin);
            if (DiscFooting.MayKeepDisplay(actual, blocked, DisplayNormal, display, normal, s))
            {
                display = DisplayNormal;
                blocked = MeasureDisplay(feet, display, s.Skin);
            }
            if (blocked != R.None) return Fail(blocked, SurfaceResult.Obstructed);
            if (actual)
            {
                DisplayNormal = display;
                checkedFitCenter = Center;
                checkedFitFoot = feet;
                checkedFitNormal = normal;
                if (retained) separation = 0;
                checkedHere = true;
                if (!retained)
                {
                    var nextRest = new DiscRest(pose.Target, CapsuleExtents, axis, feet, normal, s);
                    trail.Save(rest, nextRest, CapsuleExtents, s);
                    rest = nextRest;
                    restRevision = SupportRevision;
                    rays.CopyTo(witnesses);
                }
                trail.ConsumeReached(checkedFitCenter, CapsuleExtents, s);
            }
            else WalkableAhead = DiscFooting.WalkableContactAhead(rays, readings, travel, pose.Reference, normal,
                Alignment, WalkableNormalY, s.Skin) >= 0;
            if (MeasureDiscSeparation && !retained)
                separation = CapsuleExtents.Y - Vector3.Dot(pose.Target - feet, normal);
            sampledWalkable = (retained ? witnesses[0] : rays[0]).Normal.Y >= WalkableNormalY;
            sampledTerrain = CurrentTerrain;
            return SurfaceResult.Clear;
        }

        private R MeasureDisplay(Vector3 feet, Vector3 display, float skin)
        {
            if (rest.Proven && TurnContacts != null)
            {
                var turn = CheckDisplayTurn(checkedFitFoot, DisplayNormal, feet, display, skin);
                if (turn != R.None) return turn;
            }
            return DisplayClearance?.Invoke(display) ?? R.None;
        }
    }
}
