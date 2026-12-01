using System;
using System.Numerics;
using Volund.Contracts;
using R = Volund.Contracts.SurfaceRefusal;

namespace Volund.Bodies
{
    // Only a fresh, successful actual measurement replaces this proof. Forecasts and holds
    // leave it in place, including when a read-only survey advances its capsule.
    internal readonly struct DiscRest
    {
        internal readonly Vector3 Center, Axis, Foot, Normal;
        private readonly Vector3 extents;
        private readonly FittedFootprintSettings settings;
        internal bool Proven => Normal != default;

        internal DiscRest(Vector3 center, Vector3 extents, Vector3 axis, Vector3 foot, Vector3 normal, in FittedFootprintSettings settings)
        {
            Center = center;
            this.extents = extents;
            Axis = axis;
            Foot = foot;
            Normal = normal;
            this.settings = settings;
        }

        internal float DistanceTo(Vector3 center, Vector3 size, in FittedFootprintSettings s) =>
            Proven && DiscFooting.SameDisc(settings, s) ? Vector3.Distance(Center, center) + Vector3.Distance(extents, size) : float.PositiveInfinity;

        internal DiscPose At(Vector3 center, Vector3 capsuleExtents, Vector3 travel, Vector3 initialNormal, in FittedFootprintSettings s, DiscTrail trail)
        {
            var target = center + travel;
            float distance = DistanceTo(target, capsuleExtents, s);
            var reference = Proven ? Normal : initialNormal;
            if (trail.Closest(target, capsuleExtents, s, distance, out var previous) ||
                distance > s.Skin && trail.ReturnAxis(this, target, capsuleExtents, s, out previous))
                return new DiscPose(target, previous.Axis, reference, false);
            bool near = distance <= s.Skin;
            return new DiscPose(target, near ? Axis : reference, reference, near && travel == default);
        }
    }

    // Earlier rests supply a casting axis, never a verdict. The same function selects
    // the axis at the forecast and at the actual landing, before that landing is saved.
    internal sealed class DiscTrail
    {
        // Cover the last half metre, including intervening separation corrections.
        private const float TrailLength = .6f, Coincident = .001f;
        private readonly DiscRest[] rests = new DiscRest[24];
        private int next, count;
        private readonly RestWalkCommand[] commands = new RestWalkCommand[24];
        internal RestWalkCommand Pending;
        internal RestWalkCommand LastWalk => count == 0 ? default : commands[Index(1)];

        // Normal trail recording continues while the walker approaches a distant rest.
        private DiscRest destination;
        private Vector3 approachHeading, expectedCenter;

        internal void Clear() { next = count = 0; destination = default; Pending = default; }
        internal void CancelReturn() => destination = default;
        private int Index(int age) => (next - age + rests.Length) % rests.Length;

        internal bool Closest(Vector3 target, Vector3 extents, in FittedFootprintSettings s,
            float currentDistance, out DiscRest result)
        {
            result = default;
            float best = Math.Min(s.Skin, currentDistance);
            for (int i = 1; i <= count; ++i)
            {
                var rest = rests[Index(i)];
                float d = rest.DistanceTo(target, extents, s);
                if (d >= currentDistance || d > best || result.Proven && d == best) continue;
                best = d;
                result = rest;
            }
            if (destination.Proven)
            {
                float d = destination.DistanceTo(target, extents, s);
                if (d <= best && d < currentDistance) result = destination;
            }
            return result.Proven;
        }

        // A separation hold can move the raw back input farther than a skin along
        // the old rays. Moving their origins along their own axis leaves their lines
        // unchanged. Use that axis only on a return to the same footprint on the
        // wall, and always cast from the real target with the ordinary reach.
        internal bool ReturnAxis(in DiscRest current, Vector3 target, Vector3 extents,
            in FittedFootprintSettings s, out DiscRest previous)
        {
            previous = default;
            float best = s.Skin;
            float maxDepth = Math.Min(s.Radius, Vector3.Distance(current.Center, target));
            for (int i = 1; i <= count; ++i)
            {
                var rest = rests[Index(i)];
                if (rest.DistanceTo(rest.Center, extents, s) > s.Skin) continue;
                var offset = target - rest.Center;
                float depth = Vector3.Dot(offset, rest.Axis);
                if (Math.Abs(depth) > maxDepth) continue;
                float lateral = (offset - depth * rest.Axis).Length();
                var from = current.Center - rest.Center;
                // On a convex turn the old rays diverge from the new rays.
                // On a concave turn their lines cross inside the approach.
                if (Vector3.Dot(current.Normal - rest.Normal, current.Foot - rest.Foot) < 0) continue;
                var fromLateral = from - Vector3.Dot(from, rest.Axis) * rest.Axis;
                if (fromLateral.LengthSquared() <= s.Skin * s.Skin || lateral >= best) continue;
                best = lateral;
                previous = rest;
            }
            return previous.Proven;
        }

        internal void Save(in DiscRest previous, in DiscRest current, Vector3 extents, in FittedFootprintSettings s)
        {
            var accepted = Pending;
            Pending = default;
            float moved = Vector3.Distance(previous.Center, current.Center);
            if (!previous.Proven || moved <= Coincident) return;
            if (destination.Proven && (Vector3.Distance(current.Center, expectedCenter) > s.Skin ||
                Vector3.Distance(current.Center, destination.Center) <= Coincident))
                destination = default;
            if (moved > TrailLength) { Clear(); return; }
            // Unwind the path on arrival. The next backward input then sees the next
            // earlier step, even when the last move only undid a normal correction.
            for (int i = 1; i <= count; i++)
            {
                int index = Index(i);
                if (rests[index].DistanceTo(current.Center, extents, s) > Coincident) continue;
                next = index;
                count -= i;
                return;
            }
            if (count > 0 && rests[Index(1)].DistanceTo(previous.Center, extents, s) < Coincident) return;
            // A solver correction is still a measured rest. Its incoming direction is
            // inherited from the walk, even if the correction itself looks tangential.
            commands[next] = accepted.Axes == default ? LastWalk : accepted;
            rests[next] = previous;
            next = (next + 1) % rests.Length;
            count = Math.Min(count + 1, rests.Length);
            float length = 0;
            var last = current.Center;
            for (int i = 1; i <= count; i++)
            {
                var center = rests[Index(i)].Center;
                length += Vector3.Distance(center, last);
                if (length > TrailLength) { count = i - 1; break; }
                last = center;
            }
        }

        private static bool BackInput(Vector3 wanted, Vector3 heading, Vector3 normal)
        {
            var reverse = heading - normal * Vector3.Dot(heading, normal);
            float along = Vector3.Dot(wanted, reverse);
            float across = Vector3.Dot(Vector3.Cross(wanted, reverse), normal);
            // Include the rounding at equal back and strafe components.
            return along > 0 && Math.Abs(across) <= along * 1.00001f;
        }

        private Vector3 Approach(Vector3 from, float stride)
        {
            var remaining = destination.Center - from;
            float length = remaining.Length();
            var step = length > stride ? remaining * (stride / length) : remaining;
            expectedCenter = from + step;
            return step;
        }

        // A return can finish less than a millimetre from where it began. Save
        // deliberately ignores such movement; the arrival must still consume its
        // target before the walker reads the next incoming command.
        internal void ConsumeReached(Vector3 from, Vector3 extents, in FittedFootprintSettings s)
        {
            if (destination.Proven && destination.DistanceTo(from, extents, s) <= Coincident)
                destination = default;
            if (destination.Proven) return;
            while (count > 0 && rests[Index(1)].DistanceTo(from, extents, s) <= Coincident)
            {
                next = Index(1);
                count--;
            }
        }

        internal bool TryReturn(in DiscRest current, Vector3 from, Vector3 extents, in FittedFootprintSettings s, out Vector3 travel)
        {
            travel = default;
            if (count == 0 || current.DistanceTo(from, extents, s) > s.Skin) return false;
            var target = destination.Proven ? destination : rests[Index(1)];
            if (target.DistanceTo(target.Center, extents, s) > s.Skin) return false;
            travel = target.Center - from;
            if (s.RetraceStride > 0 && (destination.Proven || travel.Length() > 2 * s.RetraceStride))
            {
                destination = target;
                travel = Approach(from, s.RetraceStride);
            }
            return travel != default;
        }

        internal Vector3 Retrace(in DiscRest current, Vector3 from, Vector3 extents, Vector3 proposed, in FittedFootprintSettings s)
        {
            if (proposed == default || count == 0 || current.DistanceTo(from, extents, s) > s.Skin) return proposed;
            var wanted = proposed - current.Normal * Vector3.Dot(proposed, current.Normal);
            if (wanted.LengthSquared() <= 1e-12f * proposed.LengthSquared()) return proposed;
            if (destination.Proven)
            {
                if (s.RetraceStride > 0 && destination.DistanceTo(destination.Center, extents, s) <= s.Skin &&
                    BackInput(wanted, approachHeading, current.Normal))
                    return Approach(from, s.RetraceStride);
                destination = default;
            }

            var end = current.Center;
            for (int i = 1; i <= count; i++)
            {
                var start = rests[Index(i)];
                if (start.DistanceTo(start.Center, extents, s) > s.Skin) break;
                var backward = start.Center - end;
                var tangent = backward - start.Normal * Vector3.Dot(backward, start.Normal);
                // Separation-only moves have no heading. Match input to the last walking
                // step, undoing any later corrections one proved centre at a time.
                if (tangent.LengthSquared() > .01f * backward.LengthSquared())
                {
                    if (BackInput(wanted, tangent, current.Normal))
                    {
                        var nextRest = rests[Index(1)];
                        var back = nextRest.Center - from;
                        if (!(s.RetraceStride > 0) || back.Length() <= 2 * s.RetraceStride) return back;
                        destination = nextRest;
                        approachHeading = tangent;
                        return Approach(from, s.RetraceStride);
                    }
                    break;
                }
                end = start.Center;
            }
            return proposed;
        }
    }

    internal readonly struct DiscPose
    {
        internal readonly Vector3 Target, Axis, Reference;
        private readonly bool mayHold;

        internal DiscPose(Vector3 target, Vector3 axis, Vector3 reference, bool mayHold)
        { Target = target; Axis = axis; Reference = reference; this.mayHold = mayHold; }

        // Even when this says yes, the caller must verify every original witness.
        internal bool MayRetain(R reason) => mayHold &&
            reason is R.FaceAngle or R.FitResidual or R.FitRayAngle or R.NoSupport;

        internal static bool FeetContinuous(Vector3 fromFoot, Vector3 fromNormal, Vector3 toFoot, Vector3 toNormal,
            in FittedFootprintSettings settings)
        {
            var chord = toFoot - fromFoot;
            float from = Math.Abs(Vector3.Dot(chord, fromNormal));
            float to = Math.Abs(Vector3.Dot(chord, toNormal));
            if (Math.Max(from, to) <= settings.Skin) return true;
            if (Math.Min(from, to) > settings.Skin || chord.LengthSquared() > 4 * settings.Radius * settings.Radius)
                return false;
            // At a bend the same chord can leave one end's tangent plane while lying
            // within the other's skin. Compare the heights of the two planes at its
            // midpoint along their common bisector. Swapping the ends gives the same gap.
            var bisector = fromNormal + toNormal;
            return Math.Abs(Vector3.Dot(chord, bisector)) <= settings.Skin * bisector.Length();
        }
    }
}
