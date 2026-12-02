using System;
using System.Collections.Generic;
using System.IO;

namespace Volund.Control
{
    // Rows stay in observation order. A common player table lets a burn refer to the hitter
    // without repeating their 64-bit ID. Player index zero means anonymous.
    internal sealed class CreditSummary
    {
        internal const string Key = "volund.health.summary.v1";
        internal const int Maximum = 122, Lifetime = 60;
        private readonly List<(long Player, ContributionKind Kind, uint At, float Damage)> rows = new();
        private readonly List<(int Hash, long Player, uint At)> effects = new();
        internal bool Empty => rows.Count == 0 && effects.Count == 0;
        internal double Expires
        {
            get
            {
                uint latest = 0;
                foreach (var row in rows) latest = Math.Max(latest,row.At);
                foreach (var effect in effects) latest = Math.Max(latest,effect.At);
                return (double)latest + Lifetime;
            }
        }
        internal bool Dirty { get; private set; }
        private bool urgent;
        private double nextWrite;
        private static uint Second(double now) => (uint)Math.Min(uint.MaxValue, Math.Max(0, Math.Floor(now)));
        private static int Age(uint now, uint at) => (int)Math.Min(255u, now > at ? now - at : 0u);

        internal void Add(long player, ContributionKind kind, double now, float damage)
        {
            Expire(now);
            int i = rows.FindIndex(r => r.Player == player && r.Kind == kind);
            if (i >= 0)
            {
                damage += rows[i].Damage;
                rows.RemoveAt(i);
            }
            else urgent = true;
            rows.Add((player, kind, Second(now), Math.Min(ushort.MaxValue, damage)));
            if (rows.Count > 5)
            {
                // Evict the oldest second row for a player before evicting anyone's only row.
                int oldest = 0;
                for (int candidate = 0; candidate < rows.Count; candidate++)
                {
                    long id = rows[candidate].Player;
                    if (rows.FindLastIndex(r => r.Player == id) <= candidate) continue;
                    oldest = candidate;
                    break;
                }
                rows.RemoveAt(oldest);
            }
            Dirty = true;
        }
        internal void Effect(int hash, long player, double now)
        {
            Expire(now);
            int i = effects.FindIndex(e => e.Hash == hash);
            if (i < 0 && player == 0) return;
            bool changed = i < 0 || effects[i].Player != player;
            if (i >= 0) effects.RemoveAt(i);
            if (player != 0)
            {
                if (effects.Count == 4) effects.RemoveAt(0);
                effects.Add((hash, player, Second(now)));
            }
            Dirty = true;
            urgent |= changed;
        }
        internal void ForgetMissingAppliers(CreditLedger ledger)
        {
            if (effects.RemoveAll(e => ledger.Applier(e.Hash) == 0) == 0) return;
            Dirty = urgent = true;
        }
        internal void Expire(double now)
        {
            uint t = Second(now);
            bool dropped = rows.RemoveAll(r => Age(t,r.At) >= Lifetime) != 0;
            dropped |= effects.RemoveAll(e => Age(t,e.At) >= Lifetime) != 0;
            Dirty |= dropped;
            urgent |= dropped;
        }
        internal void Clear()
        {
            if (Empty) return;
            rows.Clear(); effects.Clear();
            Dirty = urgent = true;
        }
        internal bool Due(double elapsed) => Dirty && (urgent || elapsed >= nextWrite);
        internal void Published(double elapsed) { Dirty = urgent = false; nextWrite = elapsed + 1; }

        internal int Read(List<Contribution> into)
        {
            foreach (var r in rows)
                into.Add(new Contribution(r.Player, default, r.Kind, "", "", "", r.At, r.At,
                    (float)Math.Round(r.Damage, MidpointRounding.AwayFromZero), 0, true));
            return rows.Count;
        }
        internal void Inherit(CreditLedger ledger)
        {
            var inherited = new List<Contribution>();
            Read(inherited);
            foreach (var r in inherited) ledger.Inherit(r);
            foreach (var e in effects) ledger.AppliedEffect(e.Hash, e.Player, e.At);
        }

        internal byte[] Encode(double now)
        {
            Expire(now);
            if (Empty) return null;
            var players = new List<long>(9);
            void Include(long player) { if (player != 0 && !players.Contains(player)) players.Add(player); }
            foreach (var r in rows) Include(r.Player);
            foreach (var e in effects) Include(e.Player);
            uint at = Second(now);
            using var buffer = new MemoryStream(Maximum);
            using var w = new BinaryWriter(buffer);
            w.Write(at); w.Write((byte)(rows.Count | effects.Count << 4)); w.Write((byte)players.Count);
            foreach (long id in players) w.Write(id);
            foreach (var r in rows)
            {
                w.Write((byte)(players.IndexOf(r.Player) + 1 | (int)r.Kind << 4));
                w.Write((byte)Age(at,r.At)); w.Write((ushort)Math.Round(r.Damage, MidpointRounding.AwayFromZero));
            }
            foreach (var e in effects)
            {
                w.Write((byte)(players.IndexOf(e.Player) + 1)); w.Write((byte)Age(at,e.At)); w.Write(e.Hash);
            }
            return buffer.ToArray();
        }
        internal static CreditSummary Decode(byte[] bytes, double now)
        {
            var empty = new CreditSummary();
            if (bytes == null || bytes.Length < 6 || bytes.Length > Maximum) return empty;
            using var r = new BinaryReader(new MemoryStream(bytes, false));
            uint at = r.ReadUInt32();
            byte counts = r.ReadByte();
            int nr = counts & 15, ne = counts >> 4, np = r.ReadByte();
            if (nr > 5 || ne > 4 || np > nr + ne || bytes.Length != 6 + np*8 + nr*4 + ne*6) return empty;
            var players = new List<long> { 0 };
            for (int i = 0; i < np; i++)
            {
                long id = r.ReadInt64();
                if (players.Contains(id)) return empty;
                players.Add(id);
            }
            var result = new CreditSummary();
            for (int i = 0; i < nr; i++)
            {
                byte key = r.ReadByte(); int player = key & 15;
                var kind = (ContributionKind)(key >> 4);
                byte age = r.ReadByte(); ushort damage = r.ReadUInt16();
                if (player > np || kind > ContributionKind.Displacement || age >= Lifetime || age > at ||
                    result.rows.Exists(t => t.Player == players[player] && t.Kind == kind)) return empty;
                result.rows.Add((players[player],kind,at-age,damage));
            }
            for (int i = 0; i < ne; i++)
            {
                int player = r.ReadByte(); byte age = r.ReadByte(); int hash = r.ReadInt32();
                if (player == 0 || player > np || age >= Lifetime || age > at || result.effects.Exists(e => e.Hash == hash)) return empty;
                result.effects.Add((hash,players[player],at-age));
            }
            result.Expire(now);
            return result;
        }
    }
}
