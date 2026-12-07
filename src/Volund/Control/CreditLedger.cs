using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using Volund.Contracts;

namespace Volund
{
    /// <summary>A player ID and consumer key supplied with a hit: by the caller on the victim's owner, or for a
    /// requested hit by the requesting machine, once a credit gate admits it.</summary>
    public readonly struct CreditTag : IEquatable<CreditTag>
    {
        /// <summary>Player to credit.</summary>
        public long PlayerId { get; }
        /// <summary>Consumer that submitted the credit.</summary>
        public Source Source { get; }
        /// <summary>Consumer marker. Submission accepts up to 64 UTF-8 bytes.</summary>
        public string Marker { get; }
        /// <summary>Create an attribution tag. A null marker becomes empty. Sizes are checked only on submission.</summary>
        public CreditTag(long playerId, Source source, string marker = null)
        { PlayerId = playerId; Source = source; Marker = marker ?? string.Empty; }

        internal string Key => Source.PluginGuid.Replace("%", "%25").Replace("/", "%2F") + "/" +
            Source.Name.Replace("%", "%25").Replace("/", "%2F");
        /// <summary>Equal when the player, the source (GUID, name and priority) and the marker are equal. A null marker
        /// equals an empty one.</summary>
        public bool Equals(CreditTag other) => PlayerId == other.PlayerId && Source.Equals(other.Source) && string.Equals(Marker ?? "", other.Marker ?? "", StringComparison.Ordinal);
        /// <inheritdoc/>
        public override bool Equals(object value) => value is CreditTag other && Equals(other);
        /// <inheritdoc/>
        public override int GetHashCode() => HashCode.Combine(PlayerId, Source, Marker ?? "");
        /// <summary>Compare two tags.</summary>
        public static bool operator ==(CreditTag a, CreditTag b) => a.Equals(b);
        /// <summary>Compare two tags.</summary>
        public static bool operator !=(CreditTag a, CreditTag b) => !a.Equals(b);

        internal bool Fits => Source.IsValid && Source.PluginGuid.Length < 64 && Source.Name.Length < 64 && Control.CreditLedger.Fits(Key, 64) && Control.CreditLedger.Fits(Marker, 64);
    }

    /// <summary>The observed path of a contribution.</summary>
    public enum ContributionKind
    {
        /// <summary>Damage carrying an attacker or a credit tag, other than a fall or a status tick.</summary>
        Hit,
        /// <summary>Periodic damage from a supported status effect.</summary>
        StatusTick,
        /// <summary>Damage of the game's fall kind, with or without an attacker.</summary>
        Fall,
        /// <summary>Other damage: no attacker, no credit tag, not a fall or a status tick.</summary>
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
        /// <summary>A coarse row from the replicated summary: one per player and kind, damage rounded and capped at 65,535,
        /// both times the last whole world second, Count 0, and no contributor, source key, marker or skill.</summary>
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
        /// <summary>Level observed by the victim's owner at death. Zero in a report from an older Volund.</summary>
        public int VictimLevel { get; }
        /// <summary>Maximum hit points observed by the victim's owner at death. Zero if the observed maximum was non-finite
        /// or the report came from an older Volund.</summary>
        public float VictimMaxHealth { get; }
        /// <summary>Whether the victim's owner observed it as tamed at death. False in a report from an older Volund.</summary>
        public bool VictimTamed { get; }
        /// <summary>World seconds at death.</summary>
        public double At { get; }
        /// <summary>Victim's world position at death.</summary>
        public Vector3 Position { get; }
        /// <summary>The released health service's lethal hit.</summary>
        public LethalHit Lethal { get; }
        /// <summary>False when delivery omitted a lethal marker that was over its UTF-8 budget or not valid text.</summary>
        public bool LethalMarkerComplete { get; }
        /// <summary>Reporting connection on the server event, otherwise default.</summary>
        public PeerConnection ReportingConnection { get; }
        /// <summary>Frozen contributions in ledger order.</summary>
        public IReadOnlyList<Contribution> Contributions { get; }
        internal KillReport(ObjectKey victim, int prefab, long player, double at, Vector3 position,
            LethalHit lethal, Contribution[] contributions, bool markerComplete = true, PeerConnection reporter = default,
            (int Level, float MaxHealth, bool Tamed) facts = default)
        {
            Victim = victim; VictimPrefab = prefab; VictimPlayerId = player; At = at;
            (VictimLevel, VictimMaxHealth, VictimTamed) = facts;
            Position = position; Lethal = lethal; LethalMarkerComplete = markerComplete; ReportingConnection = reporter; Contributions = Array.AsReadOnly(contributions);
        }
    }
}

namespace Volund.Control
{
    internal sealed class CreditLedger
    {
        internal const string Key = "volund.health.credit.v1";
        internal const int LedgerBytes = 1024, MaxEntries = 16;
        private const int VictimFactsBytes = 9;
        internal const int MaxBytes = 61 + VictimFactsBytes + LedgerBytes + 1;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly List<Contribution> entries = new List<Contribution>();
        private readonly List<(int Hash, long Player, double At)> effects = new List<(int, long, double)>();
        internal Guid DeathId;
        internal ObjectKey Victim;
        internal int Prefab;
        internal long VictimPlayer;
        private (int Level, float MaxHealth, bool Tamed) facts;
        internal double At;
        internal Vector3 Position;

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
            effects.RemoveAll(e => !active(e.Hash));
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
        }
        internal void Freeze(Guid id, ObjectKey victim, int prefab, long player, double now, Vector3 position,
            (int Level, float MaxHealth, bool Tamed) facts = default)
        {
            if (DeathId != Guid.Empty) return;
            DeathId = id; Victim = victim; Prefab = prefab; VictimPlayer = player; At = now; Position = position;
            this.facts = (facts.Level, Finite(facts.MaxHealth) ? facts.MaxHealth : 0, facts.Tamed);
            effects.Clear();
        }
        internal void Recover()
        {
            if (DeathId == Guid.Empty && entries.Count == 0 && effects.Count == 0) return;
            DeathId = Guid.Empty;
            entries.Clear();
            effects.Clear();
        }
        internal static byte[] EncodeFrozen(KillReport report)
        {
            var ledger = new CreditLedger();
            ledger.entries.AddRange(report.Contributions);
            ledger.Freeze(report.KillId, report.Victim, report.VictimPrefab, report.VictimPlayerId, report.At, report.Position,
                (report.VictimLevel, report.VictimMaxHealth, report.VictimTamed));
            return ledger.Encode();
        }
        internal KillReport Report(LethalHit lethal, bool complete = true, PeerConnection reporter = default) => lethal.HitId != Guid.Empty && DeathId == lethal.HitId
            ? new KillReport(Victim, Prefab, VictimPlayer, At, Position, lethal, entries.ToArray(), complete, reporter, facts) : null;
        internal int Read(List<Contribution> into) { into.AddRange(entries); return entries.Count; }
        internal byte[] Encode()
        {
            using var buffer = new MemoryStream();
            using var w = new BinaryWriter(buffer, Utf8, true);
            if (DeathId == Guid.Empty) throw new InvalidOperationException("Only a frozen ledger can be encoded.");
            w.Write((byte)2);
            w.Write(DeathId.ToByteArray()); w.Write(Victim.User); w.Write(Victim.Id); w.Write(Prefab);
            w.Write(VictimPlayer); w.Write(At); w.Write(Position.X); w.Write(Position.Y); w.Write(Position.Z);
            w.Write(facts.Level); w.Write(facts.MaxHealth); w.Write(facts.Tamed);
            w.Write((byte)entries.Count);
            foreach (var e in entries)
            {
                w.Write(e.PlayerId); w.Write(e.Contributor.User); w.Write(e.Contributor.Id); w.Write((byte)((int)e.Kind | (e.SummaryOnly ? 128 : 0)));
                w.Write(e.SourceKey); w.Write(e.Marker); w.Write(e.Skill); w.Write(e.FirstAt); w.Write(e.LastAt);
                w.Write(e.Damage); w.Write(e.Count);
            }
            w.Write((byte)0);
            return buffer.ToArray();
        }

        private static string ReadText(BinaryReader reader, int limit)
        {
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
                byte version = r.ReadByte();
                if (version < 1 || version > 2 || (version == 1 && data.Length > MaxBytes - VictimFactsBytes)) return empty;
                result.DeathId = new Guid(r.ReadBytes(16));
                result.Victim = new ObjectKey(r.ReadInt64(), r.ReadUInt32()); result.Prefab = r.ReadInt32();
                result.VictimPlayer = r.ReadInt64(); result.At = r.ReadDouble();
                result.Position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                if (version == 2)
                {
                    int level = r.ReadInt32();
                    float maxHealth = r.ReadSingle();
                    byte tamed = r.ReadByte();
                    if (!Finite(maxHealth) || tamed > 1) return empty;
                    result.facts = (level, maxHealth, tamed == 1);
                }
                if (result.DeathId == Guid.Empty || !result.Victim.IsValid || !Finite(result.At) ||
                    !Finite(result.Position.X) || !Finite(result.Position.Y) || !Finite(result.Position.Z)) return empty;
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
                if (r.ReadByte() != 0) return empty;
                return stream.Position == stream.Length ? result : empty;
            }
            catch (IOException) { return empty; }
            catch (FormatException) { return empty; }
            catch (ArgumentException) { return empty; }
        }
        private static bool Finite(double x) => !double.IsInfinity(x) && !double.IsNaN(x);
    }
}
