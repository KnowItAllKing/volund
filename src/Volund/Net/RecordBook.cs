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
                return stream.ToArray();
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
                long length = stream.Length - stream.Position;
                if (length > 16384) throw new InvalidDataException("Invalid record size.");
                row.Bytes = reader.ReadBytes((int)length);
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
        internal static RecordBook Open(bool protectedReplication, IRecordVehicles vehicles, long world, long session) =>
            protectedReplication ? new RecordBook(vehicles, world, session) : null;

        private RecordBook(IRecordVehicles vehicles, long world, long session)
        {
            this.vehicles = vehicles;
            World = world;
            Session = session;
            foreach (var saved in vehicles.Scan())
            {
                var ledger = For(saved.Scope);
                if (saved.Latch == "") ledger.Rows.Add(saved.Player, Row.Decode(saved.Handle, saved.Data));
                else ledger.Latches.Add(saved.Latch, (saved.Player, saved.Handle));
                vehicles.Reown(saved.Handle);
            }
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
            if (handle == null || !vehicles.Exists(handle)) handle = vehicles.Create();
            else vehicles.ClearFields(handle);
            // The game keeps owner information with the other extra data.
            vehicles.Reown(handle);
            vehicles.Write(handle, scope, player, latch, data);
            return handle;
        }

        private void Save()
        {
            foreach (var scope in scopes)
            {
                foreach (var pair in scope.Value.Rows)
                {
                    var row = pair.Value;
                    row.Vehicle = Rewrite(row.Vehicle, scope.Key, pair.Key, "", row.Encode());
                }
                foreach (var latch in scope.Value.Latches.ToArray())
                    scope.Value.Latches[latch.Key] = (latch.Value.Holder, Rewrite(latch.Value.Vehicle,
                        scope.Key, latch.Value.Holder, latch.Key, Array.Empty<byte>()));
            }
        }
    }
}
