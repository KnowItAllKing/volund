using System.Collections.Generic;

namespace Volund.Bodies
{
    // Which hit a fixed-surface capture checks. On each part's ray, the nearest hit without a rigidbody: the subject's
    // own body and any other body (a corpse, a dropped item, a limb) are looked past, never chosen. A hit without a
    // rigidbody is chosen even when the fixed-surface check then refuses it, so a built piece in front of the ground
    // still refuses the capture. Across parts, the candidate with the smallest gap within the limit wins; a tie keeps
    // the earlier part.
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

        // The smallest gap taken so far, infinite before the first.
        internal float Gap => any ? gap : float.PositiveInfinity;

        // The index of one ray's candidate, or -1 when every hit has a rigidbody.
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

        // Take a part's candidate if its gap is within the limit and smaller than every earlier one. Before the first,
        // Gap is infinite, so an infinite or NaN gap never wins, even under an infinite limit.
        internal bool Closer(float candidate, float limit)
        {
            if (!(candidate <= limit) || !(candidate < Gap)) return false;
            any = true;
            gap = candidate;
            return true;
        }
    }
}
