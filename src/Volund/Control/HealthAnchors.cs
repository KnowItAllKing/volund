using System;

namespace Volund.Control
{
    internal static class HealthAnchors
    {
        // A display mod may recompute the total anywhere. Only the store to the scaled-loss local identifies this call.
        internal static int ScaledTotal(int count, Func<int,bool> callsTotal, Func<int,bool> storesLoss)
        {
            int match = -1;
            for (int i = 0; i + 1 < count; i++)
            {
                if (!callsTotal(i) || !storesLoss(i + 1)) continue;
                if (match >= 0) return -1;
                match = i;
            }
            return match;
        }
    }
}
