using System;
using System.Numerics;

namespace Volund.Bodies
{
    internal static class SurfaceFit
    {
        private const int MaxTurnSegments = 32;
        internal static bool Borderline(Contracts.SurfaceRefusal reason) => reason is
            Contracts.SurfaceRefusal.FaceAngle or Contracts.SurfaceRefusal.BootsNotCoplanar or
            Contracts.SurfaceRefusal.LeftBootMissing or Contracts.SurfaceRefusal.RightBootMissing or
            Contracts.SurfaceRefusal.NoSupport or Contracts.SurfaceRefusal.DifferentSupportGroup;
        internal static float Degrees(float dot) => MathF.Acos(Math.Clamp(dot, -1f, 1f)) * (180f / MathF.PI);
        internal static float SweepLimit(float lever, float skin) => MaxTurnSegments * skin / lever * (180f / MathF.PI);
        internal static int TurnSegments(float radians, float lever, float skin)
        {
            float count = radians * lever / skin;
            return count >= 0 && count <= MaxTurnSegments ? Math.Max(1, (int)MathF.Ceiling(count)) : 0;
        }

        // The neighbouring facet can rise across the measured span. A parallel step or the
        // back of a recess gets no extra tolerance. Normals supplied by the query are unit vectors.
        internal static bool Fits(float offset, float dot, float span, float alignment, float skin)
        {
            if (!(dot >= alignment && dot > 0)) return false;
            float cosine = Math.Clamp(Math.Max(dot, alignment), 0, 1);
            return Math.Abs(offset) <= skin + span * MathF.Sqrt(1f - cosine * cosine) / cosine;
        }

        internal static bool Neighbours(Vector3 normal, ReadOnlySpan<Vector3> others, float alignment)
        {
            foreach (var other in others)
                if (!(Vector3.Dot(normal, other) >= alignment)) return false;
            return true;
        }

        internal static bool BothFeet(float leftOffset, float leftDot, float rightOffset, float rightDot,
            float between, float span, float alignment, float skin) =>
            between >= alignment && Fits(leftOffset, leftDot, span, alignment, skin) &&
            Fits(rightOffset, rightDot, span, alignment, skin);
    }
}
