using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Volund.Control;

namespace Volund
{
    /// <summary>A character-file player ID, or the world itself.</summary>
    public readonly struct RecordSubject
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

    /// <summary>Latch state, holder player ID and server monotonic deadline in seconds.</summary>
    public readonly struct LatchAnswer
    {
        internal LatchAnswer(LatchState state, long holder = 0, double until = 0)
        { State = state; Holder = holder; Until = until; }
        /// <summary>Outcome.</summary>
        public LatchState State { get; }
        /// <summary>Holder's reported player ID.</summary>
        public long Holder { get; }
        /// <summary>Expiry in server monotonic seconds.</summary>
        public double Until { get; }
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
            internal byte[] Encoded;
            private byte[] published;
            internal byte[] VehicleBytes()
            {
                var encoded = Encoded ?? Encode();
                // A world object exposes its byte arrays to other mods. Keep the authoritative image private.
                if (published == null || !encoded.AsSpan().SequenceEqual(published))
                    published = (byte[])encoded.Clone();
                return published;
            }
            internal byte[] Encode()
            {
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream);
                writer.Write((byte)1);
                writer.Write(Platform);
                writer.Write(Revision);
                writer.Write(Grants.Count);
                foreach (var grant in Grants) writer.Write(grant.ToByteArray());
                writer.Write(Bytes);
                return Encoded = stream.ToArray();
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
                row.Encoded = (byte[])data.Clone();
                return row;
            }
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
            // Group by durable keys. A latch's holder is a value, not part of its key.
            var groups = vehicles.Scan().GroupBy(v => (v.Scope, Player: v.Latch == "" ? v.Player : 0, v.Latch))
                .OrderBy(g => g.Key.Scope, StringComparer.Ordinal).ThenBy(g => g.Key.Player).ThenBy(g => g.Key.Latch, StringComparer.Ordinal);
            foreach (var group in groups)
            {
                var key = group.Key;
                Row selectedRow = null;
                object winner = null;
                long holder = 0;
                int valid = 0;
                foreach (var saved in group)
                {
                    quarantine.Add(saved.Handle);
                    if (!ValidScope(key.Scope) || saved.Data == null) continue;
                    if (key.Latch == "")
                    {
                        Row row;
                        try { row = Row.Decode(saved.Handle, saved.Data); }
                        catch (Exception e) when (e is InvalidDataException || e is IOException || e is ArgumentException || e is FormatException) { continue; }
                        if ((row.Platform.Length == 0) != (saved.Player == 0)) continue;
                        selectedRow = row;
                    }
                    else if (!RecordScope.ValidKey(key.Latch) || saved.Player == 0 || saved.Data.Length != 0) continue;
                    winner = saved.Handle;
                    holder = saved.Player;
                    valid++;
                }
                if (valid != 1) continue;
                var ledger = For(key.Scope);
                if (key.Latch == "")
                {
                    if (ledger.Rows.Count >= 4096) continue;
                    ledger.Rows.Add(key.Player, selectedRow);
                }
                else
                {
                    if (ledger.Latches.Count >= RecordScope.MaxLatches) continue;
                    ledger.Latches.Add(key.Latch, (holder, winner));
                }
                quarantine.Remove(winner);
                owned.Add(winner);
                vehicles.Reown(winner);
            }
            if (quarantine.Count != 0) warn?.Invoke($"server-records: set aside {quarantine.Count} invalid or conflicting vehicles for removal at the next save.");
            vehicles.SaveStarted += Save;
        }

        internal Ledger For(string scope)
        {
            if (!scopes.TryGetValue(scope, out var ledger)) scopes.Add(scope, ledger = new Ledger());
            return ledger;
        }

        public void Dispose() => vehicles.SaveStarted -= Save;

        private object Rewrite(object handle, string scope, long player, string latch, byte[] data)
        {
            if (handle == null || !vehicles.Exists(handle))
            {
                if (handle != null) owned.Remove(handle);
                handle = vehicles.Create();
                owned.Add(handle);
            }
            else vehicles.ClearFields(handle);
            // The game keeps owner information with the other extra data.
            vehicles.Reown(handle);
            vehicles.Write(handle, scope, player, latch, data);
            return handle;
        }

        private void Save()
        {
            vehicles.Sweep(owned, quarantine);
            quarantine.Clear();
            foreach (var scope in scopes)
            {
                foreach (var pair in scope.Value.Rows)
                {
                    var row = pair.Value;
                    row.Vehicle = Rewrite(row.Vehicle, scope.Key, pair.Key, "", row.VehicleBytes());
                }
                foreach (var latch in scope.Value.Latches.ToArray())
                    scope.Value.Latches[latch.Key] = (latch.Value.Holder, Rewrite(latch.Value.Vehicle,
                        scope.Key, latch.Value.Holder, latch.Key, Array.Empty<byte>()));
            }
        }
    }
}
