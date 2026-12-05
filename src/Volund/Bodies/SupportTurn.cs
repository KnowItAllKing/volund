using System.Numerics;
using R = Volund.Contracts.SurfaceRefusal;

namespace Volund.Bodies
{
    internal enum TurnPass { Original, OtherRoots, Unpadded, FirstHalf, SecondHalf }

    internal interface ITurnProbe
    {
        R Probe(Vector3 sole, Vector3 head, Vector3 travel, float radius, TurnPass pass);
    }

    internal static class SupportTurn
    {
        internal static R Check<T>(ref T query, Vector3 foot, Vector3 nextFoot, Vector3 axis, Vector3 nextAxis,
            float soleHeight, float headHeight, float radius, float paddedRadius, float segmentAngle) where T : struct, ITurnProbe
        {
            var sole = foot + axis * soleHeight;
            var head = foot + axis * headHeight;
            var travel = nextFoot - foot;
            var verdict = query.Probe(sole, head, travel, paddedRadius, TurnPass.OtherRoots);
            if (verdict != R.None) return verdict;
            verdict = query.Probe(sole, head, travel, radius, TurnPass.Unpadded);
            if (verdict != R.None) return verdict;

            var middleFoot = foot + travel * .5f;
            var middleAxis = Vector3.Normalize(axis + nextAxis);
            float midHeight = (headHeight + soleHeight) * .5f;
            float halfLength = (headHeight - soleHeight) * .5f;
            float angle = segmentAngle * .5f;
            // The capsule midpoint strays from its chord by at most max |position''| / 8, and each end rotates at most angle/2 about it.
            float envelope = radius + midHeight * angle * angle / 8 + halfLength * angle / 2;
            R Half(ref T probe, Vector3 start, Vector3 end, Vector3 first, Vector3 last, TurnPass pass)
            {
                var center = start + first * midHeight;
                var delta = end - start + (last - first) * midHeight;
                var span = Vector3.Normalize(first + last) * halfLength;
                return probe.Probe(center - span, center + span, delta, envelope, pass);
            }
            verdict = Half(ref query, foot, middleFoot, axis, middleAxis, TurnPass.FirstHalf);
            return verdict == R.None ? Half(ref query, middleFoot, nextFoot, middleAxis, nextAxis, TurnPass.SecondHalf) : verdict;
        }
    }
}
