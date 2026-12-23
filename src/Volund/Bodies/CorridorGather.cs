using System;
using System.Numerics;

namespace Volund.Bodies
{
    internal readonly struct CorridorGather
    {
        internal const float RayLift = .04f;
        private const float Rounding = .001f;

        internal readonly Vector3 Start, End;
        internal readonly float Margin, Depth;
        internal CorridorGather(Vector3 start, Vector3 end, float margin, float depth)
        { Start = start; End = end; Margin = margin; Depth = depth; }

        internal static CorridorGather Alone(Vector3 position, Vector3 landing, float radius) =>
            new CorridorGather(position, landing, radius, 0);

        internal Vector3 AxisStart => Start - Vector3.UnitY * (Depth / 2);
        internal Vector3 AxisEnd => End - Vector3.UnitY * (Depth / 2);
        internal float Radius => Margin + Depth / 2;

        internal bool Is(CorridorGather other) =>
            Start == other.Start && End == other.End && Margin == other.Margin && Depth == other.Depth;

        internal bool Covers(Vector3 center, float radius) => FromAxis(center) + radius <= Radius + Rounding;

        internal bool CoversRay(Vector3 point, float depth) =>
            Covers(point + Vector3.UnitY * RayLift, 0) && Covers(point - Vector3.UnitY * depth, 0);

        internal bool CoversStrip(Vector3 start, Vector3 end, float radius, float floor) =>
            Covers(start, radius) && Covers(end, radius) &&
            Covers(new Vector3(start.X, Math.Min(start.Y, floor), start.Z), radius) &&
            Covers(new Vector3(end.X, Math.Min(end.Y, floor), end.Z), radius);

        internal bool MustGather(Vector3 position, Vector3 landing, float radius, out CorridorGather next)
        {
            next = this;
            if (Covers(position, radius) && Covers(landing, radius)) return false;
            if (!InBox(position) || !InBox(landing))
            {
                next = Alone(position, landing, radius);
                return true;
            }
            float margin = Math.Max(FromAxis(position), FromAxis(landing)) + radius - Depth / 2;
            if (!(margin > Margin)) return false;
            next = new CorridorGather(Start, End, margin, Depth);
            return true;
        }

        private bool InBox(Vector3 point)
        {
            var low = Vector3.Min(Start, End) - new Vector3(Margin, Margin + Depth, Margin);
            var high = Vector3.Max(Start, End) + new Vector3(Margin);
            return point.X >= low.X && point.Y >= low.Y && point.Z >= low.Z &&
                point.X <= high.X && point.Y <= high.Y && point.Z <= high.Z;
        }

        private float FromAxis(Vector3 point)
        {
            var from = AxisStart;
            var axis = AxisEnd - from;
            float squared = axis.LengthSquared();
            float along = squared > 0 ? Math.Clamp(Vector3.Dot(point - from, axis) / squared, 0, 1) : 0;
            return Vector3.Distance(point, from + axis * along);
        }
    }
}
