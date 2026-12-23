using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing
{
    public sealed partial class KitMachine
    {
        private ProtectedKeys protectedKeys = new ProtectedKeys();
        /// <summary>Reserve world-key prefixes on this endpoint for changes originating on the server. Only the server
        /// machine's registrations decide (see <see cref="ChangeWorldKey"/>). Throws <see cref="ArgumentException"/> for an
        /// invalid owner or a null or blank prefix, or one containing a space. Unlike the game, it accepts a registration while
        /// records are stopped.</summary>
        public IDisposable ProtectWorldKeys(Source owner, string prefix) => protectedKeys.Protect(owner, prefix);
        /// <summary>Model the server's decision on a set or remove received from this endpoint. The kit compares the key's
        /// text only: it does not read a number or a comma list as one of the game's modifiers.</summary>
        public bool ChangeWorldKey(string key, bool set)
        {
            if (!Connected || !kit.Server.protectedKeys.Allows(key, this != kit.Server)) return false;
            if (set) kit.WorldKeys.Add(key); else kit.WorldKeys.Remove(key);
            return true;
        }
        /// <summary>Server-side key presence in the fixture.</summary>
        public bool HasWorldKey(string key) => kit.WorldKeys.Contains(key);
        private readonly List<RecordScope> scopes = new List<RecordScope>();
        private sealed class Endpoint : IRecordEndpoint
        {
            private readonly KitMachine machine;
            internal Endpoint(KitMachine machine) => this.machine = machine;
            public PeerProtocol Peers => machine.Protocol;
            public RecordBook Book => machine == machine.kit.Server && machine.Version != 0 && !machine.RecordsStopped ? machine.kit.Book : null;
            public IEnumerable<RecordScope> Scopes => machine.scopes;
            public CallbackGuard Guard => machine.guard;
            public long World => machine.kit.WorldUid;
            public double Now => machine.kit.Elapsed;
            public IEnumerable<PeerIdentity> ConnectedCharacters
            {
                get
                {
                    if (!machine.kit.DedicatedServer && Identify(machine.Peer, out var local)) yield return local;
                    foreach (var client in machine.kit.Clients)
                        if (client.Connected && Identify(client.Peer, out var remote)) yield return remote;
                }
            }
            public bool Identify(long peer, out PeerIdentity identity)
            {
                if (peer == machine.Peer && machine == machine.kit.Server)
                {
                    identity = new PeerIdentity(peer, machine.PlatformUser, machine.ReportedPlatformUser, machine.Backend,
                        machine.ReportedPlayerId, machine.ReportedCharacter);
                    return true;
                }
                return machine.TryIdentify(peer, out identity);
            }
            public void Warn(string message) => machine.kit.Record(message);
        }
        /// <summary>Register this endpoint's record scope. Throws <see cref="InvalidOperationException"/> between
        /// <see cref="StopRecords"/> and <see cref="StartRecords"/>, as registering does in a game while server records are
        /// unusable (there, its subclass <c>ServiceUnavailableException</c>). Throws as the game does for an invalid source,
        /// invalid options or a source already open here. Unlike the game, it also registers when the server has no record
        /// book (record protection unavailable or version 0); the server's scope then never becomes ready.
        /// On a dedicated-server fixture the server machine still reports its own <see cref="ReportedPlayerId"/> for its own
        /// connection, which a dedicated game server never does; set the server's ReportedPlayerId to 0 to model one.</summary>
        public RecordScope Records(Source scope, RecordOptions options = null)
        {
            if (RecordsStopped) throw new InvalidOperationException("Server records are stopped on this machine.");
            var records = new RecordScope(new Endpoint(this), scope, options);
            scopes.Add(records);
            return records;
        }
        internal void TickRecords()
        {
            scopes.RemoveAll(s => s.Closed);
            ticking.Clear();
            ticking.AddRange(scopes);
            foreach (var scope in ticking) scope.Tick();
            ticking.Clear();
        }
        private readonly List<RecordScope> ticking = new List<RecordScope>();
        /// <summary>True between <see cref="StopRecords"/> and <see cref="StartRecords"/>.</summary>
        public bool RecordsStopped { get; private set; }
        /// <summary>Do what the plugin does when server records have an outage on this machine alone and a Volund update
        /// runs during it, as <c>Volund.TestOutages</c> causes in a game: every record scope registered here is disposed,
        /// and on the server the record book reads as unavailable until <see cref="StartRecords"/>. Other machines carry on.
        /// Stored records are kept. The fixture disposes the scopes at once, so every pending request gets null or NoAnswer.
        /// The game disposes them in its next update, after that update has delivered peer-channel messages, so a reply
        /// already received can still complete a request.</summary>
        public void StopRecords()
        {
            if (RecordsStopped) return;
            RecordsStopped = true;
            foreach (var scope in scopes.ToArray()) scope.Dispose();
            scopes.Clear();
        }
        /// <summary>Make server records usable again on this machine after <see cref="StopRecords"/>, as the plugin does
        /// when the outage ends. Scopes registered before the stop are disposed: register them again. Throws
        /// <see cref="InvalidOperationException"/> without a preceding stop.</summary>
        public void StartRecords()
        {
            if (!RecordsStopped) throw new InvalidOperationException("Stop server records first.");
            RecordsStopped = false;
        }
        internal void CloseRecordScopes() { protectedKeys = new ProtectedKeys(); foreach (var scope in scopes.ToArray()) scope.Dispose(); scopes.Clear(); }
    }

    public sealed partial class NetKit
    {
        private const string VehicleName = "volund_record_vehicle";
        private static readonly Vector3 RecordPosition = new Vector3(16320, 0, 16320);
        private static bool InStorage(Vector3 point) => RecordBook.InStorage(point.X, point.Z);

        private sealed class ObjectSnapshot
        {
            private readonly KitObject record;
            private readonly string prefab;
            private readonly Vector3 position;
            private readonly bool distant;
            private readonly Dictionary<string, byte[]> data;
            internal ObjectSnapshot(KitObject record, KitObject.View serverView)
            {
                this.record = record;
                prefab = record.Prefab;
                position = serverView.Position;
                distant = record.Distant;
                data = record.Data.ToDictionary(p => p.Key, p => (byte[])p.Value?.Clone());
            }
            internal Vector3 Position => position;
            internal KitObject Restore(HashSet<KitObject> restored)
            {
                var target = restored.Add(record) ? record : new KitObject(record.Key, prefab, position, true, null, record.BodyKind);
                target.Prefab = prefab;
                target.Position = position;
                target.Persistent = true;
                target.Distant = distant;
                target.Data.Clear();
                foreach (var pair in data) target.Data.Add(pair.Key, (byte[])pair.Value?.Clone());
                return target;
            }
            internal string ContentKey()
            {
                var text = new StringBuilder();
                void Part(string value)
                {
                    if (value == null) text.Append('~');
                    else text.Append(value.Length).Append(':').Append(value);
                }
                Part(prefab);
                text.Append(position.X.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                    .Append(position.Y.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                    .Append(position.Z.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                    .Append(distant ? '1' : '0').Append(data.Count).Append(';');
                foreach (var pair in data.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    Part(pair.Key);
                    if (pair.Value == null) text.Append('-');
                    else text.Append('+').Append(pair.Value.Length).Append(':').Append(Convert.ToBase64String(pair.Value));
                }
                return text.ToString();
            }
        }

        private sealed class Vehicles : IRecordVehicles
        {
            private readonly NetKit kit;
            internal Vehicles(NetKit kit) => this.kit = kit;
            public event Action SaveStarted;
            internal void BeginSave() => SaveStarted?.Invoke();
            public IEnumerable<(object, string, long, string, byte[])> Scan()
            {
                foreach (var v in kit.objects.Values)
                {
                    if (!InStorage(v.IndexedPosition) || v.Prefab != VehicleName) continue;
                    v.Data.TryGetValue("scope", out var scope);
                    v.Data.TryGetValue("player", out var player);
                    v.Data.TryGetValue("latch", out var latch);
                    v.Data.TryGetValue("payload", out var data);
                    bool valid = scope != null && player?.Length == 8 && v.Position == RecordPosition && v.Persistent;
                    yield return (v, valid ? Encoding.UTF8.GetString(scope) : null, valid ? BitConverter.ToInt64(player, 0) : 0,
                        latch == null ? "" : Encoding.UTF8.GetString(latch), data ?? Array.Empty<byte>());
                }
            }
            public void Sweep(HashSet<object> owned, HashSet<object> quarantine)
            {
                var victims = new List<KitObject>();
                foreach (var v in kit.objects.Values)
                    if ((v.Prefab == VehicleName || InStorage(v.Position) || quarantine.Contains(v)) && !owned.Contains(v))
                        victims.Add(v);
                foreach (var v in victims) kit.RemoveObject(v);
            }
            public void Reown(object handle)
            {
                var v = (KitObject)handle;
                if (!Exists(v) || v.Prefab != VehicleName && !kit.bookVehicles.Contains(v))
                    kit.FailObjectInvariant("Record ownership requires a live store vehicle.");
                kit.bookVehicles.Add(v);
                kit.SetOwner(v, kit.Server, kit.Server.Peer);
            }
            public void ClearFields(object handle)
            {
                var v = (KitObject)handle;
                v.Data.Clear();
                kit.SetOwner(v, kit.Server, 0);
            }
            public bool Exists(object handle) => handle is KitObject v && kit.Find(v.Key) == v;
            public object Stamp(object handle)
            {
                var v = (KitObject)handle;
                var view = v.Views[kit.Server];
                v.Data.TryGetValue("payload", out var payload);
                return (view.Revision, view.DataRevision, v.Prefab, v.Position, v.IndexedPosition, v.Persistent, payload);
            }
            public object Create() => kit.Spawn(VehicleName, RecordPosition, null);
            public void Write(object handle, string scope, long player, string latch, byte[] data)
            {
                var v = (KitObject)handle;
                var view = v.Views[kit.Server];
                if (view.Owner != kit.Server.Peer) throw new InvalidOperationException("Write to a record without server ownership.");
                if (v.Data.Count != 0) throw new InvalidOperationException("Foreign data survived a rewrite.");
                v.Prefab = VehicleName;
                v.Position = RecordPosition;
                v.Persistent = true;
                v.Distant = false;
                v.Data["scope"] = Encoding.UTF8.GetBytes(scope);
                v.Data["player"] = BitConverter.GetBytes(player);
                v.Data["latch"] = Encoding.UTF8.GetBytes(latch);
                v.Data["payload"] = data;
                v.Views[kit.Server] = new KitObject.View(view.Revision, view.Owner, unchecked(view.DataRevision + 1), RecordPosition,
                    new Dictionary<string, byte[]>(v.Data));
            }
        }
        private readonly Vehicles vehicles;
        private readonly HashSet<KitObject> bookVehicles = new HashSet<KitObject>();
        private void RemoveObject(KitObject v)
        {
            DestroyRecord(v);
            bookVehicles.Remove(v);
        }
        internal readonly HashSet<string> WorldKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string[]> keySaves = new List<string[]>();
        private readonly List<double> timeSaves = new List<double>();
        private readonly List<ObjectSnapshot[]> saves = new List<ObjectSnapshot[]>();
        private int selectedSave = -1;
        private ObjectSnapshot[] storageChunk;
        private static bool SameContents(ObjectSnapshot[] a, ObjectSnapshot[] b)
        {
            if (a.Length != b.Length) return false;
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var s in b) { var k = s.ContentKey(); counts[k] = counts.TryGetValue(k, out var n) ? n + 1 : 1; }
            foreach (var s in a)
            {
                var k = s.ContentKey();
                if (!counts.TryGetValue(k, out var n) || n == 0) return false;
                counts[k] = n - 1;
            }
            return true;
        }
        private readonly List<ObjectSnapshot[]> storageFiles = new List<ObjectSnapshot[]>();
        /// <summary>Whether the last <see cref="SaveWorld"/> wrote the record storage chunk. A game save skips a chunk with
        /// no objects, so a save after the last record object there is removed leaves the old chunk to be loaded again. The
        /// fixture treats the storage zone as one chunk and writes it when the zone has objects whose contents differ from the
        /// last snapshot written; the game writes chunks by its own boundaries and dirty marks.</summary>
        public bool StorageChunkWritten { get; private set; }
        internal RecordBook Book;
        /// <summary>Whether record replication protection can install on the next server start. The constructor opens the
        /// first book with the default, true, before an object initializer runs, and a change leaves the open book alone: set
        /// it before <see cref="RestartServer"/>, <see cref="CrashServer"/>, <see cref="RestoreBackup"/> or
        /// <see cref="SwitchWorld"/> to control the next one.</summary>
        public bool RecordProtectionAvailable { get; set; } = true;
        /// <summary>Number of record vehicles present in the live world, not counting the store's keeper.</summary>
        public int RecordVehicleCount => objects.Values.Count(v => (v.Prefab == VehicleName || bookVehicles.Contains(v)) && !IsKeeper(v));
        /// <summary>Number of live record vehicles carrying the keeper scope, wherever they are. One after a save made while a
        /// record book is open.</summary>
        public int RecordKeeperCount => objects.Values.Count(IsKeeper);
        private static bool IsKeeper(KitObject v) => v.Prefab == VehicleName && v.Data.TryGetValue("scope", out var scope) &&
            scope != null && Encoding.UTF8.GetString(scope) == RecordBook.KeeperScope;
        /// <summary>Run the save-start handlers, which, while a record book is open, write the records changed since the last
        /// save and repair tampered ones. Then snapshot the server's view of the persistent objects, the world keys and the
        /// world clock. Returns the zero-based backup index.</summary>
        public int SaveWorld()
        {
            vehicles.BeginSave();
            keySaves.Add(WorldKeys.ToArray());
            timeSaves.Add(WorldTime);
            var snapshots = new List<ObjectSnapshot>();
            foreach (var record in objects.Values)
                if (record.Persistent && record.Views.TryGetValue(Server, out var view))
                    snapshots.Add(new ObjectSnapshot(record, view));
            var storage = snapshots.Where(s => InStorage(s.Position)).ToArray();
            bool unchanged = storageChunk != null && SameContents(storage, storageChunk);
            StorageChunkWritten = storage.Length != 0 && !unchanged;
            if (StorageChunkWritten) storageChunk = storage;
            else if (storage.Length == 0 && storageChunk != null) snapshots.AddRange(storageChunk);
            saves.Add(snapshots.ToArray());
            storageFiles.Add(storageChunk);
            return selectedSave = saves.Count - 1;
        }
        /// <summary>Restart the server from the selected save: the last <see cref="SaveWorld"/>, or the backup a later
        /// <see cref="RestoreBackup"/> chose. Its objects, world keys and clock come back. With no save, the world restarts
        /// with no objects or keys and the clock keeps its current value. The restart disposes the server's record scopes and
        /// world-key registrations: register them again in <see cref="ServerStarted"/>.</summary>
        public void CrashServer() => RestartFromSave();
        /// <summary>Restart using one of this world's earlier complete snapshots. World time steps back to its clock. An index
        /// outside the saved list throws <see cref="ArgumentOutOfRangeException"/>. Later <see cref="CrashServer"/> calls
        /// restart from this backup until the next <see cref="SaveWorld"/>. The restart disposes the server's record scopes and
        /// world-key registrations: register them again in <see cref="ServerStarted"/>.</summary>
        public void RestoreBackup(int saveIndex)
        {
            if (saveIndex < 0 || saveIndex >= saves.Count) throw new ArgumentOutOfRangeException(nameof(saveIndex));
            selectedSave = saveIndex;
            storageChunk = storageFiles[saveIndex];
            RestartFromSave();
        }
        /// <summary>Join a fresh world with an empty save history. The restart disposes the server's record scopes and
        /// world-key registrations: register them again in <see cref="ServerStarted"/>.
        /// World time keeps its current value.</summary>
        public void SwitchWorld(long worldUid)
        {
            WorldUid = worldUid;
            saves.Clear();
            storageChunk = null;
            storageFiles.Clear();
            keySaves.Clear();
            timeSaves.Clear();
            selectedSave = -1;
            RestartFromSave();
        }
        private void LoadClock()
        {
            if (selectedSave >= 0) WorldTime = timeSaves[selectedSave];
        }
        private void LoadRecords()
        {
            WorldKeys.Clear();
            if (selectedSave >= 0) WorldKeys.UnionWith(keySaves[selectedSave]);
            bookVehicles.Clear();
            Book?.Dispose();
            Book = RecordBook.Open(RecordProtectionAvailable && Server.Version != 0, vehicles, WorldUid, Server.Peer, Record);
        }
        /// <summary>Inspect a live vehicle using the same object and per-machine owner views as ordinary world objects.
        /// <paramref name="index"/> is zero-based in the fixture's current object order, below
        /// <see cref="RecordVehicleCount"/>, and skips the keeper; out of range throws
        /// <see cref="ArgumentOutOfRangeException"/>.</summary>
        public KitObject RecordVehicle(int index) =>
            objects.Values.Where(v => (v.Prefab == VehicleName || bookVehicles.Contains(v)) && !IsKeeper(v)).ElementAt(index);
        /// <summary>Remove one backing object between world saves. Takes an index as <see cref="RecordVehicle"/> does.</summary>
        public void DeleteRecordVehicle(int index) => RemoveObject(RecordVehicle(index));
        /// <summary>Tamper with a backing object between saves, to exercise save-time repair: move it out of storage, change
        /// its prefab and data, and clear its owner. The game refuses a peer's data for a known record object; this helper
        /// applies the change directly. Takes an index as <see cref="RecordVehicle"/> does.</summary>
        public void OverwriteRecordVehicle(int index)
        {
            var v = RecordVehicle(index);
            v.Prefab = "foreign";
            v.Position = Vector3.Zero;
            v.IndexedPosition = new Vector3(64, 0, 64);
            v.Data["scope"] = v.Data["payload"] = v.Data["foreign"] = new byte[] { 255 };
            var view = v.Views[Server];
            v.Views[Server] = new KitObject.View(view.Revision, view.Owner, unchecked(view.DataRevision + 1), v.Position, new Dictionary<string, byte[]>(v.Data));
            SetOwner(v, Server, 0);
        }
        /// <summary>Read current server-side backing-object ownership. Takes an index as <see cref="RecordVehicle"/> does.</summary>
        public long RecordVehicleOwner(int index) => RecordVehicle(index).OwnerSeenBy(Server);
    }
}
