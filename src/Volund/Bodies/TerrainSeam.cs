using System;
using System.Numerics;

namespace Volund.Bodies
{
    // Two independently fixed heightmap facets, on different tiles. Project their measured planes
    // to the shared tile edge. A missing strip, a drop, or tiles meeting only at a corner refuse.
    internal readonly struct TerrainFacet
    {
        internal readonly Vector2 Min, Max;
        internal readonly Vector3 Point, Normal;
        internal TerrainFacet(Vector2 min, Vector2 max, Vector3 point, Vector3 normal)
        { Min = min; Max = max; Point = point; Normal = normal; }

        private float Height(Vector3 at) => Point.Y -
            ((at.X - Point.X) * Normal.X + (at.Z - Point.Z) * Normal.Z) / Normal.Y;

        internal static bool EdgeClear(float leftHeight, float rightHeight, float expected, float skin) =>
            Math.Abs(leftHeight - expected) <= 2 * skin && Math.Abs(rightHeight - expected) <= 2 * skin &&
            Math.Abs(leftHeight - rightHeight) <= skin;

        internal bool Joins(TerrainFacet other, float skin, out Vector3 edgePoint)
        {
            edgePoint = default;
            if (!(Normal.Y > 0 && other.Normal.Y > 0 && skin > 0)) return false;
            bool alongX = Min.Y == other.Min.Y && Max.Y == other.Max.Y;
            bool alongZ = Min.X == other.Min.X && Max.X == other.Max.X;
            if (alongX == alongZ) return false;
            float firstMin = alongX ? Min.X : Min.Y, firstMax = alongX ? Max.X : Max.Y;
            float nextMin = alongX ? other.Min.X : other.Min.Y, nextMax = alongX ? other.Max.X : other.Max.Y;
            float lower = Math.Max(firstMin, nextMin), upper = Math.Min(firstMax, nextMax);
            if (upper < lower || upper - lower > skin) return false;
            float edge = (upper + lower) * .5f;
            float start = alongX ? Point.X : Point.Z, end = alongX ? other.Point.X : other.Point.Z;
            if (edge < Math.Min(start, end) || edge > Math.Max(start, end)) return false;
            var at = Vector3.Lerp(Point, other.Point, end == start ? .5f : (edge - start) / (end - start));
            float firstHeight = Height(at), nextHeight = other.Height(at);
            edgePoint = new Vector3(at.X, (firstHeight + nextHeight) * .5f, at.Z);
            return Math.Abs(firstHeight - nextHeight) <= skin;
        }
    }
}
