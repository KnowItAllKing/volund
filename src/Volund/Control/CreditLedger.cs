using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using Volund.Contracts;

namespace Volund
{
    /// <summary>A player ID and consumer key supplied by the caller on the victim's owner.</summary>
    public readonly struct CreditTag
    {
        /// <summary>Player to credit.</summary>
        public long PlayerId { get; }
        /// <summary>Consumer that submitted the credit.</summary>
        public Source Source { get; }
        /// <summary>Consumer marker, up to 64 UTF-8 bytes.</summary>
        public string Marker { get; }
        /// <summary>Create an attribution tag. Submission validates its size before entering damage.</summary>
        public CreditTag(long playerId, Source source, string marker = null)
        { PlayerId = playerId; Source = source; Marker = marker ?? string.Empty; }

        // Escape the separator so different GUID/name pairs always have different keys.
        internal string Key => Source.PluginGuid.Replace("%", "%25").Replace("/", "%2F") + "/" +
            Source.Name.Replace("%", "%25").Replace("/", "%2F");
        internal bool Fits => Source.IsValid && Source.PluginGuid.Length < 64 && Source.Name.Length < 64 && Control.CreditLedger.Fits(Key, 64) && Control.CreditLedger.Fits(Marker, 64);
    }

    /// <summary>The observed path of a contribution.</summary>
    public enum ContributionKind
    {
        /// <summary>Hit carrying an attacker.</summary>
        Hit,
        /// <summary>Periodic damage from a supported status effect.</summary>
        StatusTick,
        /// <summary>Hit carrying the game's fall kind.</summary>
        Fall,
        /// <summary>Attackerless damage.</summary>
        Environment,
        /// <summary>Consumer-recorded movement with no damage.</summary>
        Displacement
    }

    /// <summary>One merged entry on the victim. Times are world seconds.</summary>
    public readonly struct Contribution
    {
        /// <summary>Credited player ID. Zero means anonymous.</summary>
        public long PlayerId { get; }
        /// <summary>Contributing object's session key when known.</summary>
        public ObjectKey Contributor { get; }
        /// <summary>Observed damage path or displacement.</summary>
        public ContributionKind Kind { get; }
        /// <summary>Consumer source key, empty for native hits.</summary>
        public string SourceKey { get; }
        /// <summary>Most recent marker.</summary>
        public string Marker { get; }
        /// <summary>Most recent hit's skill.</summary>
        public string Skill { get; }
        /// <summary>First observed world time.</summary>
        public double FirstAt { get; }
        /// <summary>Last observed world time.</summary>
        public double LastAt { get; }
        /// <summary>Sum of HP removed.</summary>
        public float Damage { get; }
        /// <summary>Number of observations.</summary>
        public int Count { get; }
        /// <summary>Inherited coarse total. Count is unknown (zero), and both times give the last whole world second.</summary>
        public bool SummaryOnly { get; }

        internal Contribution(long player, ObjectKey key, ContributionKind kind, string source, string marker,
            string skill, double first, double last, float damage, int count, bool summaryOnly = false)
        {
            PlayerId = player; Contributor = key; Kind = kind; SourceKey = source; Marker = marker;
            Skill = skill; FirstAt = first; LastAt = last; Damage = damage; Count = count; SummaryOnly = summaryOnly;
        }
    }

    /// <summary>The owner's immutable snapshot at the positive-to-zero health transition.</summary>
    public sealed class KillReport
    {
        /// <summary>Owner-assigned lethal hit ID.</summary>
        public Guid KillId => Lethal.HitId;
        /// <summary>Victim's session key.</summary>
        public ObjectKey Victim { get; }
        /// <summary>Prefab hash from the victim record.</summary>
        public int VictimPrefab { get; }
        /// <summary>Player ID from the victim record.</summary>
        public long VictimPlayerId { get; }
        /// <summary>World seconds at death.</summary>
        public double At { get; }
        /// <summary>Victim's world position at death.</summary>
        public Vector3 Position { get; }
        /// <summary>The released health service's lethal hit.</summary>
        public LethalHit Lethal { get; }
        /// <summary>False when delivery omitted a lethal marker outside its UTF-8 budget.</summary>
        public bool LethalMarkerComplete { get; }
        /// <summary>Reporting connection on the server event, otherwise default.</summary>
        public PeerConnection ReportingConnection { get; }
        /// <summary>Frozen contributions in ledger order.</summary>
        public IReadOnlyList<Contribution> Contributions { get; }
        internal KillReport(ObjectKey victim, int prefab, long player, double at, Vector3 position,
            LethalHit lethal, Contribution[] contributions, bool markerComplete = true, PeerConnection reporter = default)
        {
            Victim = victim; VictimPrefab = prefab; VictimPlayerId = player; At = at;
            Position = position; Lethal = lethal; LethalMarkerComplete = markerComplete; ReportingConnection = reporter; Contributions = Array.AsReadOnly(contributions);
        }
    }
}

namespace Volund.Control
{
    internal sealed class CreditLedger
    {
        internal const int LedgerBytes = 1024, MaxEntries = 16;
        // One row count plus 16 hash/int64 player/double time triples.
        internal const int ApplierBytes = 321;
        // A frozen record has a 61-byte report header and an empty applier table.
        // The largest combination is a live ledger plus all appliers and the one-byte live flag.
        internal const int MaxBytes = LedgerBytes + ApplierBytes + 1;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly List<Contribution> entries = new List<Contribution>();
        private readonly List<(int Hash, long Player, double At)> effects = new List<(int, long, double)>();
        internal Guid DeathId;
        internal ObjectKey Victim;
        internal int Prefab;
        internal long VictimPlayer;
        internal double At;
        internal Vector3 Position;
        internal bool Dirty { get; private set; }
        private double nextWrite = double.NegativeInfinity;

        internal static bool Fits(string value, int limit)
        {
            if (value == null || value.Length > limit) return false;
            try { return Utf8.GetByteCount(value) <= limit; }
            catch (EncoderFallbackException) { return false; }
        }
        internal long Applier(int hash)
        {
            int i = effects.FindIndex(e => e.Hash == hash);
            return i < 0 ? 0 : effects[i].Player;
        }
        internal bool AppliersFull => effects.Count == MaxEntries;
        internal void ForgetInactive(Predicate<int> active)
        {
            if (effects.RemoveAll(e => !active(e.Hash)) != 0) Dirty = true;
        }

        internal void AppliedEffect(int hash, long player, double at)
        {
            if (DeathId != Guid.Empty) return;
            int index = effects.FindIndex(e => e.Hash == hash);
            if (index >= 0 && index == effects.Count - 1 && effects[index].Player == player && effects[index].At == at) return;
            if (index >= 0) effects.RemoveAt(index);
            else if (player == 0) return;
            if (player != 0)
            {
                if (effects.Count == MaxEntries) effects.RemoveAt(0);
                effects.Add((hash, player, at));
            }
            Dirty = true;
        }
        private static int Size(Contribution e) => 48 + Utf8.GetByteCount(e.SourceKey) + Utf8.GetByteCount(e.Marker) + Utf8.GetByteCount(e.Skill);
        internal void Inherit(Contribution row) => entries.Add(row);
        internal void Add(long player, ObjectKey key, ContributionKind kind, string source, string marker, string skill,
            double now, float removed)
        {
            if (DeathId != Guid.Empty) return;
            int index = entries.FindIndex(e => !e.SummaryOnly && e.PlayerId == player && e.Contributor.Equals(key) && e.Kind == kind && e.SourceKey == source);
            var previous = index < 0 ? default : entries[index];
            if (index >= 0) entries.RemoveAt(index);
            entries.Add(new Contribution(player, key, kind, source, marker, skill, index < 0 ? now : previous.FirstAt, now,
                previous.Damage + removed, previous.Count + 1));
            int bytes = 1;
            foreach (var entry in entries) bytes += Size(entry);
            while (entries.Count > MaxEntries || bytes > LedgerBytes)
            {
                bytes -= Size(entries[0]);
                entries.RemoveAt(0);
            }
            Dirty = true;
        }
        internal void Freeze(Guid id, ObjectKey victim, int prefab, long player, double now, Vector3 position)
        {
            if (DeathId != Guid.Empty) return;
            DeathId = id; Victim = victim; Prefab = prefab; VictimPlayer = player; At = now; Position = position;
            effects.Clear();
            Dirty = true;
        }
        internal void Recover()
        {
            if (DeathId == Guid.Empty && entries.Count == 0 && effects.Count == 0) return;
            DeathId = Guid.Empty;
            entries.Clear();
            effects.Clear();
            Dirty = true;
        }
        internal static byte[] EncodeFrozen(KillReport report)
        {
            var ledger = new CreditLedger();
            ledger.entries.AddRange(report.Contributions);
            ledger.Freeze(report.KillId, report.Victim, report.VictimPrefab, report.VictimPlayerId, report.At, report.Position);
            return ledger.Encode();
        }
        internal KillReport Report(LethalHit lethal, bool complete = true, PeerConnection reporter = default) => lethal.HitId != Guid.Empty && DeathId == lethal.HitId
            ? new KillReport(Victim, Prefab, VictimPlayer, At, Position, lethal, entries.ToArray(), complete, reporter) : null;
        internal int Read(List<Contribution> into) { into.AddRange(entries); return entries.Count; }
        internal bool Due(double realtime) => Dirty && realtime >= nextWrite;
        internal void Published(double realtime) { nextWrite = realtime + 0.2; Dirty = false; }

        internal byte[] Encode()
        {
            using var buffer = new MemoryStream();
            using var w = new BinaryWriter(buffer, Utf8, true);
            w.Write((byte)(DeathId == Guid.Empty ? 0 : 1));
            if (DeathId != Guid.Empty)
            {
                w.Write(DeathId.ToByteArray()); w.Write(Victim.User); w.Write(Victim.Id); w.Write(Prefab);
                w.Write(VictimPlayer); w.Write(At); w.Write(Position.X); w.Write(Position.Y); w.Write(Position.Z);
            }
            w.Write((byte)entries.Count);
            foreach (var e in entries)
            {
                w.Write(e.PlayerId); w.Write(e.Contributor.User); w.Write(e.Contributor.Id); w.Write((byte)((int)e.Kind | (e.SummaryOnly ? 128 : 0)));
                w.Write(e.SourceKey); w.Write(e.Marker); w.Write(e.Skill); w.Write(e.FirstAt); w.Write(e.LastAt);
                w.Write(e.Damage); w.Write(e.Count);
            }
            w.Write((byte)effects.Count);
            foreach (var e in effects) { w.Write(e.Hash); w.Write(e.Player); w.Write(e.At); }
            return buffer.ToArray();
        }

        private static string ReadText(BinaryReader reader, int limit)
        {
            // Each bounded string written by BinaryWriter has a one-byte length prefix.
            int length = reader.ReadByte();
            if (length > limit) throw new FormatException("Oversized credit field.");
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return Utf8.GetString(bytes);
        }

        internal static CreditLedger Decode(byte[] data)
        {
            var empty = new CreditLedger();
            if (data == null || data.Length > MaxBytes) return empty;
            try
            {
                using var stream = new MemoryStream(data, false);
                using var r = new BinaryReader(stream, Utf8);
                var result = new CreditLedger();
                byte frozen = r.ReadByte();
                if (frozen > 1) return empty;
                if (frozen == 1)
                {
                    result.DeathId = new Guid(r.ReadBytes(16));
                    if (result.DeathId == Guid.Empty) return empty;
                    result.Victim = new ObjectKey(r.ReadInt64(), r.ReadUInt32()); result.Prefab = r.ReadInt32();
                    result.VictimPlayer = r.ReadInt64(); result.At = r.ReadDouble();
                    result.Position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                }
                long start = stream.Position;
                int count = r.ReadByte();
                if (count > MaxEntries) return empty;
                for (int i = 0; i < count; i++)
                {
                    long player = r.ReadInt64();
                    var key = new ObjectKey(r.ReadInt64(), r.ReadUInt32());
                    byte kind = r.ReadByte();
                    var e = new Contribution(player, key, (ContributionKind)(kind & 127), ReadText(r, 64), ReadText(r, 64),
                        ReadText(r, 32), r.ReadDouble(), r.ReadDouble(), r.ReadSingle(), r.ReadInt32(), (kind & 128) != 0);
                    if ((uint)e.Kind > (uint)ContributionKind.Displacement || !(e.Damage >= 0) || float.IsInfinity(e.Damage) ||
                        !Finite(e.FirstAt) || !Finite(e.LastAt) || (e.SummaryOnly ? e.Count != 0 || key.IsValid ||
                        e.SourceKey.Length + e.Marker.Length + e.Skill.Length != 0 || e.FirstAt != e.LastAt : e.Count < 1) ||
                        result.entries.Exists(p => p.SummaryOnly == e.SummaryOnly && p.PlayerId == player && p.Contributor.Equals(key) &&
                            p.Kind == e.Kind && p.SourceKey == e.SourceKey)) return empty;
                    result.entries.Add(e);
                }
                if (stream.Position - start > LedgerBytes) return empty;
                int effects = r.ReadByte();
                if (effects > MaxEntries || frozen == 1 && effects != 0) return empty;
                for (int i = 0; i < effects; i++)
                {
                    int hash = r.ReadInt32(); long player = r.ReadInt64(); double at = r.ReadDouble();
                    if (player == 0 || !Finite(at) || result.effects.Exists(e => e.Hash == hash)) return empty;
                    result.effects.Add((hash,player,at));
                }
                return stream.Position == stream.Length ? result : empty;
            }
            catch (IOException) { return empty; }
            catch (FormatException) { return empty; }
            catch (ArgumentException) { return empty; }
        }
        private static bool Finite(double x) => !double.IsInfinity(x) && !double.IsNaN(x);
    }
}
