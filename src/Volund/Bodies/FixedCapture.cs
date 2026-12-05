using System.Collections.Generic;

namespace Volund.Bodies
{
    internal struct FixedCapture
    {
        internal readonly struct Hit
        {
            internal Hit(float distance, bool rigidbody, bool ownBody)
            {
                Distance = distance;
                Rigidbody = rigidbody;
                OwnBody = ownBody;
            }
            internal float Distance { get; }
            internal bool Rigidbody { get; }
            internal bool OwnBody { get; }
        }

        private bool any;
        private float gap;

        internal float Gap => any ? gap : float.PositiveInfinity;

        internal static int First(IReadOnlyList<Hit> hits)
        {
            int first = -1;
            float nearest = float.PositiveInfinity;
            for (int i = 0; i < hits.Count; i++)
            {
                var hit = hits[i];
                if (hit.Rigidbody || hit.OwnBody || !(hit.Distance < nearest)) continue;
                nearest = hit.Distance;
                first = i;
            }
            return first;
        }

        internal bool Closer(float candidate, float limit)
        {
            if (!(candidate <= limit) || !(candidate < Gap)) return false;
            any = true;
            gap = candidate;
            return true;
        }
    }
}
