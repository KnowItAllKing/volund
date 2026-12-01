using System;

namespace Volund.Control
{
    /// <summary>What <see cref="ClaimGates.Veto{TState}"/> found.</summary>
    internal enum GateVerdict
    {
        /// <summary>Every applicable gate allowed, and the decision after each one held.</summary>
        Allowed = 0,

        /// <summary>A gate refused (the reason is given); later gates were not asked.</summary>
        Vetoed,

        /// <summary>The decision after a gate failed (the caller's check, or a pending shutdown); later gates were not asked.</summary>
        Stopped,
    }

    /// <summary>
    /// Third-party gates on motion claims: a registration says, for one player, whether claims from some sources (or
    /// all) may hold that player right now. Vetoes combine by logical OR; gates are asked in rank order and the first
    /// (best-ranked) refusal gives the explanation, so later gates are not asked. Each gate is a consumer callback run
    /// through its wrapper, followed by the caller's decision. Copy-on-write like <see cref="RankedSet{T}"/>: checking
    /// never allocates, and with no gates registered it is one length test. Game-free.
    /// </summary>
    internal sealed class ClaimGates
    {
        internal sealed class Gate
        {
            internal Source Owner;
            internal object Subject;
            /// <summary>Claimants the gate applies to (by GUID and name); empty means every claimant.</summary>
            internal Source[] AppliesTo;
            /// <summary>Returns null to allow, otherwise the reason for refusing.</summary>
            internal ConsumerFunc<object, Source, string> Check;
            internal bool Removed;
        }

        private Gate[] _gates = Array.Empty<Gate>();
        private readonly Action<string> _warn;
        private readonly CallbackGuard _guard;

        internal ClaimGates(Action<string> warn, CallbackGuard guard = null)
        {
            _warn = warn ?? (_ => { });
            _guard = guard ?? new CallbackGuard(_warn);
        }

        internal int Count => _gates.Length;

        internal Gate Add(Source owner, object subject, Source[] appliesTo, Func<object, Source, string> check)
        {
            Gate gate = Create(owner, subject, appliesTo, check == null ? null : new ConsumerFunc<object, Source, string>(check));
            Insert(gate);
            return gate;
        }

        /// <summary>A gate not yet in the set (so registration can be deferred while a callback runs).</summary>
        internal static Gate Create(Source owner, object subject, Source[] appliesTo, ConsumerFunc<object, Source, string> check)
        {
            if (!owner.IsValid) throw new ArgumentException("invalid source", nameof(owner));
            if (subject == null) throw new ArgumentNullException(nameof(subject));
            if (check == null) throw new ArgumentNullException(nameof(check));
            return new Gate { Owner = owner, Subject = subject, AppliesTo = appliesTo ?? Array.Empty<Source>(), Check = check };
        }

        /// <summary>Adds a gate made by <see cref="Create"/> (no effect if it was removed meanwhile).</summary>
        internal void Insert(Gate gate)
        {
            if (gate.Removed) return;
            Source owner = gate.Owner;
            Gate[] old = _gates;
            var next = new Gate[old.Length + 1];
            int at = 0;
            while (at < old.Length && Source.CompareRank(old[at].Owner, owner) <= 0) at++;
            Array.Copy(old, 0, next, 0, at);
            next[at] = gate;
            Array.Copy(old, at, next, at + 1, old.Length - at);
            _gates = next;
        }

        internal bool Remove(Gate gate)
        {
            if (gate == null) return false;
            gate.Removed = true;
            Gate[] old = _gates;
            int at = Array.IndexOf(old, gate);
            if (at < 0) return false;
            var next = new Gate[old.Length - 1];
            Array.Copy(old, 0, next, 0, at);
            Array.Copy(old, at + 1, next, at, old.Length - at - 1);
            _gates = next;
            return true;
        }

        /// <summary>Removes every gate whose player matches <paramref name="gone"/>; returns how many.</summary>
        internal int RemoveWhere(Func<object, bool> gone)
        {
            int n = 0;
            foreach (Gate g in _gates)
                if (!g.Removed && gone(g.Subject) && Remove(g)) n++;
            return n;
        }

        /// <summary>Removes every gate.</summary>
        internal void Clear()
        {
            foreach (Gate g in _gates) g.Removed = true;
            _gates = Array.Empty<Gate>();
        }

        /// <summary>
        /// Asks the gates that apply to <paramref name="claimant"/> on <paramref name="subject"/>, best-ranked first,
        /// each through its wrapper and followed by the single decision (<paramref name="decide"/> on
        /// <paramref name="state"/>, and no pending shutdown), including after the last one. Stops at the first refusal
        /// (<see cref="GateVerdict.Vetoed"/>, <paramref name="reason"/> set) or the first failed decision
        /// (<see cref="GateVerdict.Stopped"/>). A gate that throws refuses (fails closed) with that as its reason, is
        /// reported, and is removed so it cannot hold the player forever.
        /// </summary>
        internal GateVerdict Veto<TState>(object subject, Source claimant, Func<TState, bool> decide, TState state, out string reason)
        {
            reason = null;
            Gate[] gates = _gates;
            for (int i = 0; i < gates.Length; i++)
            {
                Gate g = gates[i];
                if (g.Removed || !ReferenceEquals(g.Subject, subject) || !Applies(g, claimant)) continue;
                bool go = g.Check.Call(_guard, subject, claimant, decide, state, out string r, out string error);
                if (error != null)
                {
                    r = $"{g.Owner} gate failed ({error})";
                    _warn($"Volund motion: the gate of {g.Owner} threw {error}; refused this time and removed.");
                    Remove(g);
                }
                if (r != null) reason = r;
                if (!go) return GateVerdict.Stopped;
                if (r != null) return GateVerdict.Vetoed;
            }
            return GateVerdict.Allowed;
        }

        private static bool Applies(Gate g, Source claimant)
        {
            Source[] list = g.AppliesTo;
            if (list.Length == 0) return true;
            for (int i = 0; i < list.Length; i++)
                if (list[i].SameKey(claimant)) return true;
            return false;
        }
    }

    /// <summary>
    /// Per-player factors on named wind sources: a registration scales one wind source for one player (default 1).
    /// Several registrations on the same pair multiply. Copy-on-write; with none registered, a lookup is one length
    /// test. Game-free.
    /// </summary>
    internal sealed class WindFactors
    {
        internal sealed class Entry
        {
            internal Source Owner;
            internal object Subject;
            internal Source Wind;
            internal float Factor;
            internal bool Removed;
        }

        private Entry[] _entries = Array.Empty<Entry>();

        internal int Count => _entries.Length;

        internal Entry Add(Source owner, object subject, Source wind, float factor)
        {
            Entry e = Create(owner, subject, wind, factor);
            Insert(e);
            return e;
        }

        /// <summary>A factor not yet in the set (so registration can be deferred while a callback runs).</summary>
        internal static Entry Create(Source owner, object subject, Source wind, float factor)
        {
            if (!owner.IsValid || !wind.IsValid) throw new ArgumentException("invalid source");
            if (subject == null) throw new ArgumentNullException(nameof(subject));
            return new Entry { Owner = owner, Subject = subject, Wind = wind, Factor = factor };
        }

        /// <summary>Adds a factor made by <see cref="Create"/> (no effect if it was removed meanwhile).</summary>
        internal void Insert(Entry e)
        {
            if (e.Removed) return;
            Entry[] old = _entries;
            var next = new Entry[old.Length + 1];
            Array.Copy(old, next, old.Length);
            next[old.Length] = e;
            _entries = next;
        }

        internal bool Remove(Entry e)
        {
            if (e == null) return false;
            e.Removed = true;
            Entry[] old = _entries;
            int at = Array.IndexOf(old, e);
            if (at < 0) return false;
            var next = new Entry[old.Length - 1];
            Array.Copy(old, 0, next, 0, at);
            Array.Copy(old, at + 1, next, at, old.Length - at - 1);
            _entries = next;
            return true;
        }

        /// <summary>Removes every factor whose player matches <paramref name="gone"/>; returns how many.</summary>
        internal int RemoveWhere(Func<object, bool> gone)
        {
            int n = 0;
            foreach (Entry e in _entries)
                if (!e.Removed && gone(e.Subject) && Remove(e)) n++;
            return n;
        }

        /// <summary>Removes every factor.</summary>
        internal void Clear()
        {
            foreach (Entry e in _entries) e.Removed = true;
            _entries = Array.Empty<Entry>();
        }

        /// <summary>The product of every factor registered for <paramref name="wind"/> on <paramref name="subject"/>; 1 when none.</summary>
        internal float FactorFor(object subject, Source wind)
        {
            Entry[] entries = _entries;
            if (entries.Length == 0) return 1f;
            float f = 1f;
            for (int i = 0; i < entries.Length; i++)
            {
                Entry e = entries[i];
                if (!e.Removed && ReferenceEquals(e.Subject, subject) && e.Wind.SameKey(wind)) f *= e.Factor;
            }
            return f;
        }
    }
}
