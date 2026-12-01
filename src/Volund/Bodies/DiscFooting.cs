using System;
using System.Numerics;
using Volund.Contracts;
using R = Volund.Contracts.SurfaceRefusal;

namespace Volund.Bodies
{
    internal struct DiscHit
    {
        internal Vector3 Offset, Point, Normal;
        internal R Reason;
    }

    internal struct DiscMeasure
    {
        internal Vector3 Foot, Normal;
        internal float Residual, Degrees;
        internal int Hits;
    }

    internal static class DiscFooting
    {
        internal static bool Valid(in FittedFootprintSettings s) =>
            s.RayCount >= 5 && s.RayCount <= 9 && s.Radius > 0 && s.MaxResidual > 0 &&
            s.RayDegrees > 0 && s.RayDegrees < 90 && s.Skin > 0 && s.Reach > s.Skin &&
            s.DisplayDegreesPerSecond >= 0 && s.DisplayDegreesPerMetre >= 0 &&
            s.MaxDisplayLagDegrees >= 0 && s.MaxDisplayLagDegrees <= 90 &&
            float.IsFinite(s.Radius + s.MaxResidual + s.Reach + s.DisplayDegreesPerSecond + s.DisplayDegreesPerMetre);

        internal static bool SameDisc(in FittedFootprintSettings a, in FittedFootprintSettings b) =>
            a.RayCount == b.RayCount && a.Radius == b.Radius && a.Reach == b.Reach && a.Skin == b.Skin &&
            a.MaxResidual == b.MaxResidual && a.RayDegrees == b.RayDegrees &&
            a.AllowAdjacentGround == b.AllowAdjacentGround;

        // Fix the orientation to the world, not the camera or the direction of the proposed step.
        internal static Vector3 Offset(int i, Vector3 axis, in FittedFootprintSettings s)
        {
            if (i == 0) return default;
            var right = Vector3.Normalize(Vector3.Cross(Math.Abs(axis.Y) < .99f ? Vector3.UnitY : Vector3.UnitZ, axis));
            var up = Vector3.Cross(axis, right);
            float angle = 2 * MathF.PI * (i - 1) / (s.RayCount - 1);
            return s.Radius * (right * MathF.Cos(angle) + up * MathF.Sin(angle));
        }

        // With five or more rim rays the remaining polygon still surrounds the centre
        // after one lower ray meets fixed ground beside the boulder.
        private static int GroundBesideFace(ReadOnlySpan<DiscHit> rays, Vector3 axis, float walkableY, float radius)
        {
            if (rays.Length < 6 || rays[0].Reason != R.None) return -1;
            int index = -1;
            for (int i = 1; i < rays.Length; i++)
            {
                var ray = rays[i];
                if (ray.Reason == R.None) continue;
                if (index >= 0 || ray.Reason != R.DifferentSupportGroup || !(ray.Offset.Y < -.01f * radius &&
                    ray.Normal.Y >= walkableY && Vector3.Dot(ray.Normal, axis) >= 0)) return -1;
                index = i;
            }
            return index;
        }

        // The back half of a straddling disc measures the approach. Use the area normal
        // of that measured polygon. A single centre triangle can face across the crease.
        private static bool NativeLip(ReadOnlySpan<DiscHit> rays, ReadOnlySpan<DiscRayReading> readings,
            Vector3 axis, Vector3 tangent, float walkableY, float alignment, in FittedFootprintSettings s)
        {
            if (tangent.Y <= 0 || rays[0].Reason != R.None) return false;
            int back = 0, trailing = 0;
            bool walkableAhead = false;
            Vector3 origin = default, previous = default, area = default;
            for (int i = 1; i < rays.Length; ++i)
            {
                var ray = rays[i];
                if (ray.Reason != R.None) return false;
                if (readings[i].Leading)
                {
                    walkableAhead |= ray.Normal.Y >= walkableY && Vector3.Dot(ray.Normal, axis) >= 0;
                    continue;
                }
                if (back++ == 0) origin = ray.Point;
                var offset = ray.Point - origin;
                area += Vector3.Cross(previous, offset);
                previous = offset;
                if (Vector3.Dot(ray.Offset, tangent) < -.01f * s.Radius) trailing++;
            }
            if (!walkableAhead || back < 3 || trailing < 2 || area.LengthSquared() < 1e-10f) return false;
            var face = Vector3.Normalize(area);
            if (Vector3.Dot(face, axis) < 0) face = -face;
            if (face.Y >= walkableY) return false;
            bool lip = false;
            for (int i = 0; i < rays.Length; ++i)
            {
                var ray = rays[i];
                float dot = Vector3.Dot(ray.Normal, face);
                if (readings[i].Leading && ray.Normal.Y >= walkableY && dot < alignment &&
                    Vector3.Dot(ray.Normal, axis) >= 0 && ray.Point.Y >= rays[0].Point.Y - s.Skin)
                    lip = true;
                else if (Math.Abs(Vector3.Dot(ray.Point - origin, face)) > s.MaxResidual ||
                    SurfaceFit.Degrees(dot) > s.RayDegrees) return false;
            }
            return lip;
        }

        // Regression along the ray axis. On the regular ring sum(x*y), sum(x) and sum(y)
        // are zero and sum(x*x) = sum(y*y) = (N-1)*radius²/2, so no matrix inversion is needed.
        internal static R Measure(ReadOnlySpan<DiscHit> rays, Vector3 axis, Vector3 travel,
            Vector3 previousNormal, Vector3 previousFoot, float alignment, float walkableY,
            in FittedFootprintSettings s, Span<DiscRayReading> readings, out DiscMeasure fit)
        {
            fit = default;
            var middle = rays[0];
            var tangent = travel - previousNormal * Vector3.Dot(travel, previousNormal);
            bool moving = tangent.LengthSquared() > 1e-10f;
            if (moving) tangent = Vector3.Normalize(tangent);
            bool ends = false, trailingFits = true;
            int trailing = 0;
            int baseRay = s.AllowAdjacentGround ? GroundBesideFace(rays, axis, walkableY, s.Radius) : -1;
            R openEdge = R.None, obstruction = R.None;
            bool baseBeyondLip = false;
            for (int i = 0; i < rays.Length; i++)
            {
                var ray = rays[i];
                bool hit = ray.Reason == R.None;
                if (hit || ray.Normal != default && ray.Reason is R.DifferentSupportGroup or R.NotFixed) fit.Hits++;
                bool leading = moving && Vector3.Dot(ray.Offset, tangent) > .01f * s.Radius;
                var position = i == 0 ? DiscRayPosition.Centre : Math.Abs(ray.Offset.Y) <= .01f * s.Radius ? DiscRayPosition.Side :
                    ray.Offset.Y > 0 ? DiscRayPosition.Above : DiscRayPosition.Below;
                readings[i] = new DiscRayReading(position, leading, ray.Reason);
                float depth = Vector3.Dot(ray.Point - previousFoot, previousNormal);
                bool onOldPlane = hit && Math.Abs(depth) <= s.MaxResidual;
                bool facing = Vector3.Dot(ray.Normal, axis) >= 0;
                bool rim = facing && ray.Normal.Y >= walkableY && Vector3.Dot(ray.Normal, previousNormal) < alignment;
                // A ray seeing a fixed group behind the leading edge has lost the original face.
                // This can only ask for a separate standing route, never support a step between groups.
                bool foreignEdge = leading && ray.Reason == R.DifferentSupportGroup && ray.Normal != default && facing &&
                    (depth < -s.MaxResidual || rim && depth <= s.Skin);
                if (i == baseRay) { baseBeyondLip = foreignEdge; continue; }
                if (!hit)
                {
                    if (ray.Reason == R.NoSupport || foreignEdge)
                    {
                        if (openEdge == R.None || foreignEdge) openEdge = ray.Reason;
                    }
                    else if (obstruction == R.None) obstruction = ray.Reason;
                }
                if (leading && (ray.Reason == R.NoSupport || foreignEdge || hit && rim)) ends = true;
                else if (!leading)
                {
                    trailing++;
                    trailingFits &= onOldPlane && Vector3.Dot(ray.Normal, previousNormal) >= alignment;
                }
                else if (!onOldPlane || SurfaceFit.Degrees(Vector3.Dot(ray.Normal, previousNormal)) > s.RayDegrees) trailingFits = false; // A deeper parallel ledge is not a rim.
            }
            bool lip = ends && trailing >= 2 && trailingFits;
            if (obstruction != R.None) return obstruction;
            if (openEdge != R.None) return lip ? R.SupportEndsAhead : openEdge;
            if (!lip && moving) lip = NativeLip(rays, readings, axis, tangent, walkableY, alignment, s);

            float sum = 0;
            Vector3 slope = default;
            for (int i = 0; i < rays.Length; i++)
            {
                if (i == baseRay) continue;
                var ray = rays[i];
                float depth = Vector3.Dot(ray.Point - middle.Point, axis);
                sum += depth;
                slope += ray.Offset * depth;
            }
            float gradientScale = 2 / ((rays.Length - 1) * s.Radius * s.Radius);
            if (baseRay >= 0)
            {
                // Least-squares fit to the remaining contacts. Solve for the missing
                // slot's prediction so it contributes zero residual to the regular ring.
                var offset = rays[baseRay].Offset;
                float leverage = 1f / rays.Length + 2f / (rays.Length - 1);
                float predicted = (sum / rays.Length + Vector3.Dot(slope, offset) * gradientScale) / (1 - leverage);
                sum += predicted;
                slope += offset * predicted;
            }
            fit.Normal = Vector3.Normalize(axis - slope * gradientScale);
            fit.Foot = middle.Point + axis * (sum / rays.Length);
            for (int i = 0; i < rays.Length; i++)
            {
                if (i == baseRay) continue;
                var ray = rays[i];
                float offset = Vector3.Dot(ray.Point - fit.Foot, fit.Normal);
                float degrees = SurfaceFit.Degrees(Vector3.Dot(ray.Normal, fit.Normal));
                readings[i] = new DiscRayReading(readings[i].Position, readings[i].Leading, ray.Reason, offset, degrees);
                fit.Residual = Math.Max(fit.Residual, Math.Abs(offset));
                fit.Degrees = Math.Max(fit.Degrees, degrees);
            }
            if (baseRay >= 0 && !(Math.Abs(Vector3.Dot(rays[baseRay].Point - fit.Foot, fit.Normal)) <= s.Skin))
                return baseBeyondLip && trailing >= 2 && trailingFits ? R.SupportEndsAhead : R.DifferentSupportGroup;
            if (lip) return R.SupportEndsAhead;
            if (!(fit.Residual <= s.MaxResidual)) return R.FitResidual;
            if (!(fit.Degrees <= s.RayDegrees)) return R.FitRayAngle;
            // Two opposed facets bounding a slot are not one face, even when each narrowly
            // passes a generous per-ray angle to the mean.
            for (int i = 1; i < rays.Length; ++i)
                for (int j = 0; j < i; ++j)
                    if (i != baseRay && j != baseRay && Vector3.Dot(rays[i].Normal, rays[j].Normal) <= 0) return R.FitRayAngle;
            return Vector3.Dot(previousNormal, fit.Normal) >= alignment ? R.None : R.FaceAngle;
        }

        internal static int WalkableContactAhead(ReadOnlySpan<DiscHit> rays, ReadOnlySpan<DiscRayReading> readings,
            Vector3 travel, Vector3 fromNormal, Vector3 proof, float alignment, float walkableY, float skin)
        {
            var tangent = travel - fromNormal * Vector3.Dot(travel, fromNormal);
            if (tangent.Y <= 0 || Vector3.Dot(proof, fromNormal) < alignment) return -1;
            // The leading native triangle must be walkable and near the measured plane.
            // NativeLip already classified a sharp turn from the trailing footprint.
            float farthest = 0;
            int best = -1;
            for (int i = 1; i < rays.Length; i++)
            {
                var ray = rays[i];
                if (!readings[i].Leading || ray.Reason != R.None || ray.Normal.Y < walkableY ||
                    Math.Abs(readings[i].PlaneOffset) > skin ||
                    Vector3.Dot(ray.Normal, fromNormal) < alignment) continue;
                float ahead = Vector3.Dot(ray.Offset, tangent);
                if (ahead > farthest) { best = i; farthest = ahead; }
            }
            return best;
        }

        private static float DisplayLimit(in FittedFootprintSettings s) =>
            s.MaxDisplayLagDegrees > 0 ? Math.Min(s.MaxDisplayLagDegrees, s.RayDegrees) : s.RayDegrees;

        internal static bool MayKeepDisplay(bool actual, R blocked, Vector3 previous, Vector3 advanced,
            Vector3 proof, in FittedFootprintSettings s) =>
            actual && previous != default && previous != advanced && blocked is (R.DisplayBlocked or R.TurnBlocked or R.TurnBudget) &&
            SurfaceFit.Degrees(Vector3.Dot(previous, proof)) <= DisplayLimit(s);

        internal static Vector3 Display(Vector3 from, Vector3 proof, float seconds, float metres, in FittedFootprintSettings s)
        {
            if (from == default) return proof;
            float angle = SurfaceFit.Degrees(Vector3.Dot(from, proof));
            float advance = Math.Max(angle - DisplayLimit(s), seconds * s.DisplayDegreesPerSecond + metres * s.DisplayDegreesPerMetre);
            if (advance >= angle || angle < .001f) return proof;
            var toward = Vector3.Normalize(proof - from * Vector3.Dot(from, proof));
            float rad = advance * (MathF.PI / 180);
            return Vector3.Normalize(from * MathF.Cos(rad) + toward * MathF.Sin(rad));
        }
    }
}
