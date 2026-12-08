using System;
using System.Collections.Generic;

namespace Volund
{
    /// <summary>Why a speed, knockback or reach handle, crouch claim or pose hold (<c>SuppressSneak</c>, <c>ClaimJump</c>) stopped applying.</summary>
    public enum HoldEnd
    {
        /// <summary>The consumer disposed it.</summary>
        Released = 0,
        /// <summary>The player it was taken on is gone or is no longer the local player (death, logout, respawn).</summary>
        PlayerChanged = 1,
        /// <summary>The service faulted or is out, for example in a test outage; the game's own behaviour applies again. A
        /// player-pose outage ends crouch claims and pose holds; a player-speed outage ends speed handles; a player-knockback
        /// outage ends knockback handles; a melee-reach outage ends reach handles.</summary>
        ServiceFault = 2,
        /// <summary>Volund is shutting down.</summary>
        Shutdown = 3,
    }
}

namespace Volund.Control
{
    internal sealed class SpeedFactors
    {
        internal const float MaxProduct = 4f;

        internal sealed class Entry
        {
            internal object Player;
            internal object Key;
            internal Source Source;
            internal float Factor;
            internal HoldEnd? Ended;
        }

        private readonly List<Entry> _entries = new List<Entry>();

        internal static bool Valid(float factor) => !float.IsNaN(factor) && !float.IsInfinity(factor) && factor >= 0f;

        internal int Count => _entries.Count;

        internal Entry Add(object player, Source source, float factor, object key = null)
        {
            if (player == null || !source.IsValid || !Valid(factor)) return null;
            var e = new Entry { Player = player, Key = key, Source = source, Factor = factor };
            _entries.Add(e);
            return e;
        }

        internal bool Set(Entry e, float factor)
        {
            if (e == null || e.Ended.HasValue || !Valid(factor)) return false;
            e.Factor = factor;
            return true;
        }

        internal void End(Entry e, HoldEnd reason)
        {
            if (e == null || e.Ended.HasValue) return;
            e.Ended = reason;
            _entries.Remove(e);
        }

        internal bool Holds(object player, object key)
        {
            foreach (var e in _entries)
                if (ReferenceEquals(e.Player, player) && ReferenceEquals(e.Key, key)) return true;
            return false;
        }

        internal void EndOthers(object current)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
                if (!ReferenceEquals(_entries[i].Player, current)) End(_entries[i], HoldEnd.PlayerChanged);
        }

        internal void EndAll(HoldEnd reason)
        {
            for (int i = _entries.Count - 1; i >= 0; i--) End(_entries[i], reason);
        }

        internal float Product(object player, bool suspended) => Product(player, suspended, null);

        internal float Product(object player, bool suspended, object key)
        {
            if (suspended) return 1f;
            double logSum = 0;
            bool any = false;
            foreach (var e in _entries)
            {
                if (!ReferenceEquals(e.Player, player) || !ReferenceEquals(e.Key, key)) continue;
                if (e.Factor == 0f) return 0f;
                logSum += Math.Log(e.Factor);
                any = true;
            }
            if (!any) return 1f;
            if (logSum >= Math.Log(MaxProduct)) return MaxProduct;
            return (float)Math.Exp(logSum);
        }
    }

    internal sealed class CrouchClaims
    {
        internal const int PressCapacity = 8;

        internal sealed class Entry
        {
            internal object Player;
            internal Source Source;
            internal bool WasLatched;
            internal readonly Queue<bool> Presses = new Queue<bool>();
            internal HoldEnd? Ended;
        }

        private readonly RankedSet<Entry> _entries = new RankedSet<Entry>();

        internal int Count => _entries.Count;

        internal Entry Add(object player, Source source, bool latched)
        {
            if (player == null || !source.IsValid) return null;
            var e = new Entry { Player = player, Source = source, WasLatched = latched };
            return _entries.Add(source, e) ? e : null;
        }

        internal bool Any(object player)
        {
            foreach (var e in _entries.Snapshot) if (ReferenceEquals(e.Value.Player, player)) return true;
            return false;
        }

        internal bool Press(object player, bool grounded)
        {
            foreach (var e in _entries.Snapshot)
            {
                if (!ReferenceEquals(e.Value.Player, player)) continue;
                if (e.Value.Presses.Count >= PressCapacity) e.Value.Presses.Dequeue();
                e.Value.Presses.Enqueue(grounded);
                return true;
            }
            return false;
        }

        internal bool TryTake(Entry e, out bool grounded)
        {
            grounded = false;
            if (e == null || e.Ended.HasValue || e.Presses.Count == 0) return false;
            grounded = e.Presses.Dequeue();
            return true;
        }

        internal void End(Entry e, HoldEnd reason)
        {
            if (e == null || e.Ended.HasValue) return;
            e.Ended = reason;
            _entries.Remove(e);
        }

        internal void EndOthers(object current)
        {
            foreach (var e in _entries.Snapshot)
                if (!ReferenceEquals(e.Value.Player, current)) End(e.Value, HoldEnd.PlayerChanged);
        }

        internal void EndAll(HoldEnd reason)
        {
            foreach (var e in _entries.Snapshot) End(e.Value, reason);
        }
    }

    internal sealed class PlayerFlags
    {
        internal sealed class Entry
        {
            internal object Player;
            internal Source Source;
            internal HoldEnd? Ended;
        }

        private readonly RankedSet<Entry> _entries = new RankedSet<Entry>();

        internal int Count => _entries.Count;

        internal Entry Add(object player, Source source)
        {
            if (player == null || !source.IsValid) return null;
            var e = new Entry { Player = player, Source = source };
            return _entries.Add(source, e) ? e : null;
        }

        internal bool Any(object player)
        {
            foreach (var e in _entries.Snapshot) if (ReferenceEquals(e.Value.Player, player)) return true;
            return false;
        }

        internal void End(Entry e, HoldEnd reason)
        {
            if (e == null || e.Ended.HasValue) return;
            e.Ended = reason;
            _entries.Remove(e);
        }

        internal void EndOthers(object current)
        {
            foreach (var e in _entries.Snapshot)
                if (!ReferenceEquals(e.Value.Player, current)) End(e.Value, HoldEnd.PlayerChanged);
        }

        internal void EndAll(HoldEnd reason)
        {
            foreach (var e in _entries.Snapshot) End(e.Value, reason);
        }
    }
}
