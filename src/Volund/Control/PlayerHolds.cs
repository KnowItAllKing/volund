using System;
using System.Collections.Generic;

namespace Volund
{
    /// <summary>Why a speed handle, crouch claim or pose hold (<c>SuppressSneak</c>, <c>ClaimJump</c>) stopped applying.</summary>
    public enum HoldEnd
    {
        /// <summary>The consumer disposed it.</summary>
        Released = 0,
        /// <summary>The player it was taken on is gone or is no longer the local player (death, logout, respawn).</summary>
        PlayerChanged = 1,
        /// <summary>The service faulted or is out, for example in a test outage; the game's own behaviour applies again. A
        /// player-pose outage ends crouch claims and pose holds; a player-speed outage ends speed handles.</summary>
        ServiceFault = 2,
        /// <summary>Volund is shutting down.</summary>
        Shutdown = 3,
    }
}

namespace Volund.Control
{
    /// <summary>
    /// The speed factors held on players. Pure: the game driver and the test kit share it. Factors compose by
    /// multiplication, and the product is clamped to [0, <see cref="MaxProduct"/>]: any zero factor gives 0, otherwise the
    /// product is formed as a sum of logarithms, so it stays finite and exact to the cap for every accepted set (no
    /// intermediate overflow to infinity, no infinity times zero). A factor must be finite and non-negative; an invalid
    /// one is refused, never applied.
    /// </summary>
    internal sealed class SpeedFactors
    {
        internal const float MaxProduct = 4f;

        internal sealed class Entry
        {
            internal object Player;
            internal Source Source;
            internal float Factor;
            internal HoldEnd? Ended;
        }

        private readonly List<Entry> _entries = new List<Entry>();

        internal static bool Valid(float factor) => !float.IsNaN(factor) && !float.IsInfinity(factor) && factor >= 0f;

        internal int Count => _entries.Count;

        /// <summary>Holds a factor on <paramref name="player"/>. Null when the source or factor is invalid.</summary>
        internal Entry Add(object player, Source source, float factor)
        {
            if (player == null || !source.IsValid || !Valid(factor)) return null;
            var e = new Entry { Player = player, Source = source, Factor = factor };
            _entries.Add(e);
            return e;
        }

        /// <summary>Changes a held factor. False (and unchanged) when the entry ended or the factor is invalid.</summary>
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

        /// <summary>Ends every entry not held on <paramref name="current"/> (the local player changed or is gone).</summary>
        internal void EndOthers(object current)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
                if (!ReferenceEquals(_entries[i].Player, current)) End(_entries[i], HoldEnd.PlayerChanged);
        }

        internal void EndAll(HoldEnd reason)
        {
            for (int i = _entries.Count - 1; i >= 0; i--) End(_entries[i], reason);
        }

        /// <summary>
        /// The factor applied to <paramref name="player"/>'s native jog and sprint speed: the product of its held factors,
        /// clamped; 1 with none, and 1 while <paramref name="suspended"/> (a motion lease holds the player).
        /// </summary>
        internal float Product(object player, bool suspended)
        {
            if (suspended) return 1f;
            double logSum = 0;
            bool any = false;
            foreach (var e in _entries)
            {
                if (!ReferenceEquals(e.Player, player)) continue;
                if (e.Factor == 0f) return 0f;
                logSum += Math.Log(e.Factor);
                any = true;
            }
            if (!any) return 1f;
            if (logSum >= Math.Log(MaxProduct)) return MaxProduct;
            return (float)Math.Exp(logSum);
        }
    }

    /// <summary>
    /// Claims on a player's crouch key. Pure: the game driver and the test kit share it. While any claim is held the
    /// game's crouch toggle (sneaking) is held off, and every crouch press goes to the best-ranked claim only.
    /// </summary>
    internal sealed class CrouchClaims
    {
        /// <summary>Presses kept for a claim that is not drained: the oldest goes first beyond this.</summary>
        internal const int PressCapacity = 8;

        internal sealed class Entry
        {
            internal object Player;
            internal Source Source;
            internal bool WasLatched;
            /// <summary>Each delivered press, with whether the player was on the ground at that moment.</summary>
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

        /// <summary>
        /// One crouch press on <paramref name="player"/>, with whether it was on the ground at the press: delivered to its
        /// best-ranked claim. False with no claim.
        /// </summary>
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

        /// <summary>The oldest undelivered press and whether the player was grounded then. False when none.</summary>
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

    /// <summary>
    /// Plain holds on a player with no value (sneak suppression, the jump claim). Pure: the game driver and the test kit
    /// share it.
    /// </summary>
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
