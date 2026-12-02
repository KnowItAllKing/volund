using System;
using System.Collections.Generic;

namespace Volund.Net
{
    // Work is proportional to candidates for this peer. The set of private IDs is never enumerated.
    internal sealed class VehicleVisibility<TId, TObject>
    {
        internal readonly HashSet<TId> Ids = new HashSet<TId>();
        private readonly Predicate<TId> hidden;
        private readonly Predicate<TObject> hiddenObject;
        internal VehicleVisibility(Func<TObject, TId> identity)
        {
            hidden = Ids.Contains;
            hiddenObject = candidate => Ids.Contains(identity(candidate));
        }
        internal void ConsumePrivateDestroys(List<TId> pending, Action<TId> destroyLocally)
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                TId id = pending[i];
                if (!Ids.Contains(id)) continue;
                pending.RemoveAt(i);
                destroyLocally(id);
            }
        }

        internal void Filter(List<TObject> candidates, HashSet<TId> invalid, HashSet<TId> forced)
        {
            if (Ids.Count == 0) return;
            candidates.RemoveAll(hiddenObject);
            if (invalid.Count != 0) invalid.RemoveWhere(hidden);
            if (forced.Count != 0) forced.RemoveWhere(hidden);
        }
    }
}
