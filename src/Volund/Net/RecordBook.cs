using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Volund.Control;

namespace Volund
{
    /// <summary>A character-file player ID, or the world itself.</summary>
    public readonly struct RecordSubject : IEquatable<RecordSubject>
    {
        private RecordSubject(long player) => PlayerId = player;
        /// <summary>Zero denotes the world.</summary>
        public long PlayerId { get; }
        /// <summary>True for a world record.</summary>
        public bool IsWorld => PlayerId == 0;
        /// <summary>The current world.</summary>
        public static RecordSubject World => default;
        /// <summary>Select a character by its nonzero player ID.</summary>
        public static RecordSubject Character(long playerId) => playerId != 0 ? new RecordSubject(playerId) : throw new ArgumentOutOfRangeException(nameof(playerId));
        internal static RecordSubject From(long id) => new RecordSubject(id);
        /// <summary>Equal when both name the same player, or both the world.</summary>
        public bool Equals(RecordSubject other) => PlayerId == other.PlayerId;
        /// <inheritdoc/>
        public override bool Equals(object value) => value is RecordSubject other && Equals(other);
        /// <inheritdoc/>
        public override int GetHashCode() => PlayerId.GetHashCode();
        /// <summary>Compare two subjects.</summary>
        public static bool operator ==(RecordSubject a, RecordSubject b) => a.Equals(b);
        /// <summary>Compare two subjects.</summary>
        public static bool operator !=(RecordSubject a, RecordSubject b) => !a.Equals(b);
    }

    /// <summary>A caller-owned snapshot of one record.</summary>
    public readonly struct RecordView
    {
        internal RecordView(long player, long revision, byte[] bytes, long world, long session)
        { Subject = RecordSubject.From(player); Revision = revision; Bytes = (byte[])bytes.Clone(); WorldUid = world; Session = session; }
        /// <summary>Subject of the snapshot.</summary>
        public RecordSubject Subject { get; }
        /// <summary>Number of committed changes.</summary>
        public long Revision { get; }
        /// <summary>True for a stored record. A missing record has revision zero.</summary>
        public bool Exists => Revision > 0;
        /// <summary>Independent copy of the bytes.</summary>
        public byte[] Bytes { get; }
        /// <summary>World that produced these bytes.</summary>
        public long WorldUid { get; }
        /// <summary>Server session that produced these bytes.</summary>
        public long Session { get; }
    }

    /// <summary>Per-scope admission limits.</summary>
    public sealed class RecordOptions
    {
        /// <summary>Largest consumer payload in bytes, up to 16384.</summary>
        public int MaxBytes { get; set; } = 16384;
        /// <summary>Allow clients to request this scope's world record.</summary>
        public bool WorldRecordPublic { get; set; }
        /// <summary>Exact, case-sensitive latch keys that clients may request. Copied on registration. Default is empty.</summary>
        public IReadOnlyList<string> ClientLatchKeys { get; set; } = Array.Empty<string>();
        /// <summary>Case-sensitive key prefixes that clients may request, each 1 to 64 UTF-8 bytes. Copied on registration. Default is empty.</summary>
        public IReadOnlyList<string> ClientLatchPrefixes { get; set; } = Array.Empty<string>();
    }

    /// <summary>Outcome of a server-side grant.</summary>
    public enum RecordWrite
    {
        /// <summary>Committed to server memory.</summary>
        Applied,
        /// <summary>This record remembers the grant.</summary>
        AlreadyApplied,
        /// <summary>No change was committed.</summary>
        Refused
    }

    /// <summary>Outcome of claiming or committing a world latch.</summary>
    public enum LatchState
    {
        /// <summary>The caller committed the latch.</summary>
        Latched,
        /// <summary>A previous commit won.</summary>
        AlreadyLatched,
        /// <summary>A temporary reservation was acquired.</summary>
        Claimed,
        /// <summary>Another reservation is live.</summary>
        Busy,
        /// <summary>Invalid or stale request.</summary>
        Refused,
        /// <summary>No reply before timeout.</summary>
        NoAnswer,
        /// <summary>The holder released its claim.</summary>
        Released
    }

    /// <summary>Latch state, holder player ID and the time a claim had left when the server answered.</summary>
    public readonly struct LatchAnswer
    {
        internal LatchAnswer(LatchState state, long holder = 0, double remaining = 0, double expires = 0)
        {
            State = state; Holder = holder; Expires = expires;
            RemainingSeconds = remaining > 0 && !double.IsInfinity(remaining) ? Math.Min(remaining, RecordScope.MaxClaimSeconds) : 0;
        }
        /// <summary>Outcome.</summary>
        public LatchState State { get; }
        /// <summary>Holder's reported player ID.</summary>
        public long Holder { get; }
        /// <summary>
        /// For <see cref="LatchState.Claimed"/> and <see cref="LatchState.Busy"/>: the seconds the live claim had left
        /// when the server made this answer, at most 60. Zero for every other state. It is a duration, not a time on
        /// any clock: world time can jump (a sleep skip, a server time change) and does not shorten or lengthen it. On
        /// the machine that receives it, count it from the moment the answer arrived: the claim ends no later than that,
        /// and earlier by up to the delivery delay. Commit well before it runs out. A live claim can only be taken
        /// again after it expires. Keep this duration separate from world time and other machines' clocks.
        /// </summary>
        public double RemainingSeconds { get; }
        // The claim's deadline on the server's own clock, so a repeated answer is re-measured when it is sent. Never sent.
        internal double Expires { get; }
        internal double RemainingAt(double now) => Expires > 0 ? Math.Max(0, Expires - now) : RemainingSeconds;
    }
}

namespace Volund.Net
{
    // Handles are session-local. Keys, grant history and bindings travel in the world snapshot.
    internal interface IRecordVehicles
    {
        event Action SaveStarted;
        IEnumerable<(object Handle, string Scope, long Player, string Latch, byte[] Data)> Scan();
        void Sweep(HashSet<object> owned, HashSet<object> quarantine);
        bool Exists(object handle);
        object Create();
        void Write(object handle, string scope, long player, string latch, byte[] data);
        void ClearFields(object handle);
        void Reown(object handle);
        // An equatable value that changes whenever the game, a peer or another mod changes the vehicle through the
        // game's object API, including its payload array reference. In-place edits of that array are checked separately.
        object Stamp(object handle);
    }

    internal sealed class RecordBook : IDisposable
    {
        internal sealed class Row
        {
            internal object Vehicle;
            internal string Platform = "";
            internal long Revision;
            internal byte[] Bytes = Array.Empty<byte>();
            internal readonly Queue<Guid> Grants = new Queue<Guid>();
            // The array last handed to or loaded from the vehicle. A save encodes again when it no longer matches the fields.
            internal byte[] Image;

            private byte[] Header()
            {
                using var stream = new MemoryStream(32);
                using var writer = new BinaryWriter(stream);
                writer.Write((byte)1);
                writer.Write(Platform);
                writer.Write(Revision);
                writer.Write(Grants.Count);
                return stream.ToArray();
            }

            internal byte[] Encode()
            {
                var header = Header();
                var image = new byte[header.Length + Grants.Count * 16 + Bytes.Length];
                header.CopyTo(image, 0);
                int at = header.Length;
                foreach (var grant in Grants)
                {
                    grant.TryWriteBytes(image.AsSpan(at, 16));
                    at += 16;
                }
                Bytes.CopyTo(image, at);
                return Image = image;
            }

            // A world object exposes its arrays to other mods. Compare the saved image with the fields without encoding.
            internal bool Matches(byte[] image, Scratch scratch)
            {
                var header = Header();
                int grants = Grants.Count * 16;
                if (image == null || image.Length != header.Length + grants + Bytes.Length ||
                    !image.AsSpan(0, header.Length).SequenceEqual(header)) return false;
                Grants.CopyTo(scratch.Ids, 0);
                for (int i = 0; i < Grants.Count; i++) scratch.Ids[i].TryWriteBytes(scratch.Bytes.AsSpan(i * 16, 16));
                return image.AsSpan(header.Length, grants).SequenceEqual(scratch.Bytes.AsSpan(0, grants)) &&
                    image.AsSpan(header.Length + grants).SequenceEqual(Bytes);
            }

            internal static Row Decode(object handle, byte[] data)
            {
                using var stream = new MemoryStream(data, false);
                using var reader = new BinaryReader(stream);
                if (reader.ReadByte() != 1) throw new InvalidDataException("Unknown record version.");
                var row = new Row { Vehicle = handle, Platform = reader.ReadString(), Revision = reader.ReadInt64() };
                var count = reader.ReadInt32();
                if (count < 0 || count > 1024 || row.Revision < 1) throw new InvalidDataException("Invalid record history.");
                for (int i = 0; i < count; i++) row.Grants.Enqueue(new Guid(reader.ReadBytes(16)));
                if (count != Math.Min(1024L, row.Revision) || row.Grants.Distinct().Count() != count)
                    throw new InvalidDataException("Inconsistent grant history.");
                long length = stream.Length - stream.Position;
                if (length > 16384) throw new InvalidDataException("Invalid record size.");
                row.Bytes = reader.ReadBytes((int)length);
                row.Image = data;
                return row;
            }
        }

        // Reused by every comparison at save start.
        internal sealed class Scratch
        {
            internal readonly Guid[] Ids = new Guid[1024];
            internal readonly byte[] Bytes = new byte[1024 * 16];
        }

        internal sealed class Ledger
        {
            internal readonly Dictionary<long, Row> Rows = new Dictionary<long, Row>();
            internal readonly Dictionary<string, (long Holder, object Vehicle)> Latches = new Dictionary<string, (long, object)>();
        }

        private readonly Dictionary<string, Ledger> scopes = new Dictionary<string, Ledger>();
        private readonly IRecordVehicles vehicles;
        internal readonly long World, Session;
        private readonly HashSet<object> owned = new HashSet<object>();
        private readonly HashSet<object> quarantine = new HashSet<object>();
        // The game writes no chunk left without objects (ZDOMan.AddObjectsPerChunk), and the next load reads that chunk's
        // last file again, so removing the last record object would come back. One keeper object always stays in the
        // storage sector. Its scope has no slash, so no record scope can equal it.
        internal const string KeeperScope = "volund.keeper";
        private object keeper;
        internal object Keeper => keeper;
        internal static RecordBook Open(bool protectedReplication, IRecordVehicles vehicles, long world, long session, Action<string> warn = null) =>
            protectedReplication ? new RecordBook(vehicles, world, session, warn) : null;

        internal static bool InStorage(float x, float z) =>
            x >= 16288f && x < 16352f && z >= 16288f && z < 16352f;

        private static bool ValidScope(string value)
        {
            int slash = value?.IndexOf('/') ?? -1;
            return slash > 0 && value[0] != '0' && int.TryParse(value.Substring(0, slash),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var length) &&
                length > 0 && length < value.Length - slash - 1;
        }

        private RecordBook(IRecordVehicles vehicles, long world, long session, Action<string> warn)
        {
            this.vehicles = vehicles;
            World = world;
            Session = session;
            var aside = new List<(object Handle, string Scope, long Player, string Latch, byte[] Data, string Reason)>();
            var conflicts = new List<string>();
            // Group by durable keys. A latch's holder is a value, not part of its key.
            var scanned = vehicles.Scan().ToList();
            foreach (var saved in scanned)
            {
                if (saved.Scope != KeeperScope) continue;
                // One keeper is kept; another one is removed at the next save, after which the first still holds the chunk.
                if (keeper == null && saved.Player == 0 && saved.Latch == "" && saved.Data != null && saved.Data.Length == 0)
                {
                    keeper = saved.Handle;
                    owned.Add(keeper);
                    vehicles.Reown(keeper);
                    stamps[keeper] = vehicles.Stamp(keeper);
                }
                else quarantine.Add(saved.Handle);
            }
            var groups = scanned.Where(v => v.Scope != KeeperScope).GroupBy(v => (v.Scope, Player: v.Latch == "" ? v.Player : 0, v.Latch))
                .OrderBy(g => g.Key.Scope, StringComparer.Ordinal).ThenBy(g => g.Key.Player).ThenBy(g => g.Key.Latch, StringComparer.Ordinal);
            foreach (var group in groups)
            {
                var key = group.Key;
                var copies = new List<(object Handle, long Player, byte[] Data, Row Row)>();
                foreach (var saved in group)
                {
                    string reason = Check(key.Scope, key.Latch, saved.Player, saved.Data, saved.Handle, out var row);
                    if (reason == null) copies.Add((saved.Handle, saved.Player, saved.Data, row));
                    else aside.Add((saved.Handle, saved.Scope, saved.Player, saved.Latch, saved.Data, reason));
                }
                if (copies.Count == 0) continue;
                int kept = Choose(key.Latch, copies, out string outcome);
                if (copies.Count > 1)
                    conflicts.Add($"server-records: {copies.Count} copies of {Describe(key.Latch, key.Player)} in scope {Quote(key.Scope)}; {outcome}.");
                for (int i = 0; i < copies.Count; i++)
                    if (i != kept) aside.Add((copies[i].Handle, key.Scope, copies[i].Player, key.Latch, copies[i].Data, "duplicate"));
                if (kept < 0) continue;
                var copy = copies[kept];
                var ledger = For(key.Scope);
                if (key.Latch == "" ? ledger.Rows.Count >= 4096 : ledger.Latches.Count >= RecordScope.MaxLatches)
                {
                    aside.Add((copy.Handle, key.Scope, copy.Player, key.Latch, copy.Data, "over the scope limit"));
                    continue;
                }
                if (key.Latch == "") ledger.Rows.Add(key.Player, copy.Row);
                else ledger.Latches.Add(key.Latch, (copy.Player, copy.Handle));
                owned.Add(copy.Handle);
                vehicles.Reown(copy.Handle);
                stamps[copy.Handle] = vehicles.Stamp(copy.Handle);
            }
            foreach (var item in aside) quarantine.Add(item.Handle);
            if (aside.Count != 0 && warn != null)
            {
                var log = new LoadLog(warn);
                log.Write($"server-records: set aside {aside.Count} saved objects for removal at the next save. Their contents follow.");
                foreach (var line in conflicts) log.Write(line);
                Report(aside, log);
                log.Close();
            }
            vehicles.SaveStarted += Save;
        }

        // Null for a sound copy. A row is decoded into its record.
        private static string Check(string scope, string latch, long player, byte[] data, object handle, out Row row)
        {
            row = null;
            if (scope == null) return "misplaced or not persistent";
            if (!ValidScope(scope)) return "invalid scope";
            if (data == null) return "no data";
            if (latch != "")
                return !RecordScope.ValidKey(latch) ? "invalid latch key" : player == 0 ? "latch without holder" : data.Length != 0 ? "latch with data" : null;
            try { row = Row.Decode(handle, data); }
            catch (Exception e) when (e is InvalidDataException || e is IOException || e is ArgumentException || e is FormatException) { return "undecodable"; }
            return (row.Platform.Length == 0) != (player == 0) ? "binding does not match subject" : null;
        }

        // The highest revision wins. Copies sharing it must be identical, or none is used. Latches compare holders.
        // The outcome depends only on the copies' contents, never on the order the world listed them.
        private static int Choose(string latch, List<(object Handle, long Player, byte[] Data, Row Row)> copies, out string outcome)
        {
            if (latch != "")
            {
                bool same = copies.All(c => c.Player == copies[0].Player);
                outcome = same ? $"kept holder {copies[0].Player}" : "the holders differ, so none is used";
                return same ? 0 : -1;
            }
            long top = copies.Max(c => c.Row.Revision);
            var best = Enumerable.Range(0, copies.Count).Where(i => copies[i].Row.Revision == top).ToList();
            if (best.Count == 1) { outcome = $"kept revision {top}"; return best[0]; }
            if (best.All(i => copies[i].Data.AsSpan().SequenceEqual(copies[best[0]].Data)))
            {
                outcome = $"kept one of {best.Count} identical copies at revision {top}";
                return best[0];
            }
            outcome = $"{best.Count} differing copies share revision {top}, so none is used";
            return -1;
        }

        private static string Describe(string latch, long player) =>
            latch != "" ? $"latch {Quote(latch)}" : player == 0 ? "the world record" : $"character {player}";

        internal const int ReportBytesPerObject = 65536, ReportBytesPerLoad = 1048576, ReportLinesPerLoad = 1000;
        // Every line one world load writes, closing line included. Lines are ASCII, so characters are bytes.
        private sealed class LoadLog
        {
            private const int Closing = 256;
            private readonly Action<string> warn;
            private int written, lines, omitted;
            internal LoadLog(Action<string> warn) => this.warn = warn;
            // What one more line may take, keeping room for the closing line.
            internal int Room => lines + 1 >= ReportLinesPerLoad ? 0 : Math.Max(0, ReportBytesPerLoad - Closing - written);
            internal void Write(string line)
            {
                if (line.Length > Room) { omitted++; return; }
                warn(line);
                written += line.Length;
                lines++;
            }
            internal void Close()
            {
                if (omitted != 0)
                    warn($"server-records: the log limit of {ReportBytesPerLoad} bytes and {ReportLinesPerLoad} lines per world load was reached. {omitted} further lines were not written.");
            }
        }

        // Write each set-aside object once, in a form a person can copy back by hand.
        private static void Report(List<(object Handle, string Scope, long Player, string Latch, byte[] Data, string Reason)> aside, LoadLog log)
        {
            const string loadCut = " Cut at the per-load limit.";
            for (int i = 0; i < aside.Count; i++)
            {
                var item = aside[i];
                var data = item.Data ?? Array.Empty<byte>();
                string head = $"server-records: set-aside object {i + 1} of {aside.Count} ({item.Reason}): scope {Quote(item.Scope)} " +
                    $"player {item.Player} latch {Quote(item.Latch)} data {data.Length} bytes, base64 ";
                int count = Math.Min(data.Length, ReportBytesPerObject);
                string cut = count == data.Length ? "" : $" Cut at the per-object limit of {ReportBytesPerObject} bytes.";
                if (head.Length + (count + 2) / 3 * 4 + 1 + cut.Length > log.Room)
                {
                    // Keep whole base64 groups. A line whose fixed part does not fit is counted as left out.
                    count = Math.Max(0, Math.Min(count, (log.Room - head.Length - 1 - loadCut.Length) / 4 * 3));
                    cut = count == data.Length ? "" : loadCut;
                }
                log.Write(head + Convert.ToBase64String(data, 0, count) + "." + cut);
            }
        }

        // Keys come from saved objects. Quote each one on one line and within a readable length.
        private static string Quote(string value)
        {
            if (value == null) return "unknown";
            var text = new System.Text.StringBuilder("\"");
            foreach (char c in value.Length > 256 ? value.Substring(0, 256) : value)
            {
                if (c >= ' ' && c <= '~' && c != '"' && c != '\\') text.Append(c);
                else text.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
            }
            text.Append('"');
            if (value.Length > 256) text.Append(" (cut at 256 of ").Append(value.Length).Append(" characters)");
            return text.ToString();
        }

        internal Ledger For(string scope)
        {
            if (!scopes.TryGetValue(scope, out var ledger)) scopes.Add(scope, ledger = new Ledger());
            return ledger;
        }

        internal bool Remove(string scope, long player, out Row row)
        {
            if (!For(scope).Rows.Remove(player, out row)) return false;
            if (row.Vehicle != null)
            {
                owned.Remove(row.Vehicle);
                stamps.Remove(row.Vehicle);
                quarantine.Add(row.Vehicle);
            }
            return true;
        }

        public void Dispose() => vehicles.SaveStarted -= Save;

        // What each owned vehicle looked like right after the store last wrote or indexed it.
        private readonly Dictionary<object, object> stamps = new Dictionary<object, object>();
        private readonly Scratch scratch = new Scratch();
        private bool Intact(object handle) => handle != null && vehicles.Exists(handle) &&
            stamps.TryGetValue(handle, out var stamp) && Equals(stamp, vehicles.Stamp(handle));

        private object Rewrite(object handle, string scope, long player, string latch, byte[] data)
        {
            if (handle == null || !vehicles.Exists(handle))
            {
                if (handle != null)
                {
                    owned.Remove(handle);
                    stamps.Remove(handle);
                }
                handle = vehicles.Create();
                owned.Add(handle);
            }
            else vehicles.ClearFields(handle);
            // The game keeps owner information with the other extra data.
            vehicles.Reown(handle);
            vehicles.Write(handle, scope, player, latch, data);
            stamps[handle] = vehicles.Stamp(handle);
            return handle;
        }

        private void Save()
        {
            vehicles.Sweep(owned, quarantine);
            quarantine.Clear();
            if (!Intact(keeper)) keeper = Rewrite(keeper, KeeperScope, 0, "", Array.Empty<byte>());
            foreach (var scope in scopes)
            {
                foreach (var pair in scope.Value.Rows)
                {
                    var row = pair.Value;
                    // An unchanged row whose vehicle nobody touched is already in the last snapshot of its chunk.
                    bool current = row.Matches(row.Image, scratch);
                    if (current && Intact(row.Vehicle)) continue;
                    if (!current) row.Encode();
                    row.Vehicle = Rewrite(row.Vehicle, scope.Key, pair.Key, "", row.Image);
                }
                foreach (var latch in scope.Value.Latches.ToArray())
                {
                    if (Intact(latch.Value.Vehicle)) continue;
                    scope.Value.Latches[latch.Key] = (latch.Value.Holder, Rewrite(latch.Value.Vehicle,
                        scope.Key, latch.Value.Holder, latch.Key, Array.Empty<byte>()));
                }
            }
        }
    }
}
