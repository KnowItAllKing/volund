using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Volund.Control
{
    internal sealed class HealthFloors
    {
        private sealed class Floor : IDisposable
        {
            internal HealthFloors Owner;
            internal ConsumerFunc<object, float, bool> Applies;
            internal float Minimum;
            internal long Registration;
            public void Dispose() => Owner.guard.Defer(() =>
            {
                if (Owner.entries.Remove(this)) Owner.generation++;
            });
        }

        private sealed class Selection
        {
            internal long Generation;
            internal HashSet<long> Matching;
            internal float Minimum;
        }

        private readonly RankedSet<Floor> entries = new RankedSet<Floor>();
        private readonly CallbackGuard guard;
        private readonly Action<string> warn;
        private ConditionalWeakTable<object,Selection> selections = new ConditionalWeakTable<object,Selection>();
        private long generation;
        private long nextRegistration;
        internal HealthFloors(CallbackGuard guard, Action<string> warn) { this.guard = guard; this.warn = warn; }
        internal IDisposable Add(Source owner, Predicate<object> applies, float minimum)
        {
            if (!owner.IsValid) throw new ArgumentException("A floor needs a source.", nameof(owner));
            if (!(minimum > 0) || float.IsInfinity(minimum)) throw new ArgumentOutOfRangeException(nameof(minimum));
            var floor = new Floor { Owner = this, Applies = ConsumerFunc<object,float,bool>.ForFloor(applies),
                Minimum = minimum, Registration = ++nextRegistration };
            guard.DeferRegistration(() =>
            {
                if (entries.Add(owner, floor)) generation++;
                else warn("Duplicate health floor " + owner);
            });
            return floor;
        }

        internal float Minimum(object victim, Func<object,bool> owned)
        {
            if (!Any || guard.ShutdownPending) return 0;
            selections.TryGetValue(victim, out var remembered);
            if (remembered != null && remembered.Generation == generation) return remembered.Minimum;
            var snapshot = entries.Snapshot;
            if (guard.InCallback)
            {
                // Keep the previous selection until the next ordinary contact. Ignore removed registrations.
                // Only a subject with no completed evaluation needs protection from every registered floor.
                float known = 0;
                foreach (var entry in snapshot)
                    if (remembered == null || remembered.Matching.Contains(entry.Value.Registration))
                        known = Math.Max(known, entry.Value.Minimum);
                return known;
            }

            var selection = new Selection { Generation = generation, Matching = new HashSet<long>() };
            foreach (var entry in snapshot)
            {
                var floor = entry.Value;
                if (!floor.Applies.Call(guard, victim, 0, owned, victim, out bool selected, out string error)) return 0;
                if (error != null) warn(entry.Source + ": " + error);
                else if (selected)
                {
                    selection.Matching.Add(floor.Registration);
                    selection.Minimum = Math.Max(selection.Minimum, floor.Minimum);
                }
            }
            selections.Remove(victim);
            selections.Add(victim, selection);
            if (selection.Generation == generation) return selection.Minimum;
            // Registration changes deferred by the callback apply to the next contact. Disposal takes effect now.
            float active = 0;
            foreach (var entry in entries.Snapshot)
                if (selection.Matching.Contains(entry.Value.Registration)) active = Math.Max(active, entry.Value.Minimum);
            return active;
        }

        internal bool Any => entries.Count > 0;
        internal void Clear()
        {
            entries.Clear();
            selections = new ConditionalWeakTable<object,Selection>();
            generation++;
        }
    }
}
