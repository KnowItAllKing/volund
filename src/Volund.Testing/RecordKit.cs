using System;
using System.Collections.Generic;
using System.Linq;
using Volund.Control;
using Volund.Net;

namespace Volund.Testing
{
    public sealed partial class KitMachine
    {
        private ProtectedKeys protectedKeys = new ProtectedKeys();
        /// <summary>Reserve world-key prefixes on this endpoint for changes originating on the server.</summary>
        public IDisposable ProtectWorldKeys(Source owner, string prefix) => protectedKeys.Protect(owner, prefix);
        /// <summary>Model the server's decision on a set or remove received from this endpoint.</summary>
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
            public RecordBook Book => machine == machine.kit.Server && machine.Version != 0 ? machine.kit.Book : null;
            public CallbackGuard Guard => machine.guard;
            public long World => machine.kit.WorldUid;
            public double Now => machine.kit.Elapsed;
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
        /// <summary>Register this endpoint's record scope.</summary>
        public RecordScope Records(Source scope, RecordOptions options = null)
        {
            var records = new RecordScope(new Endpoint(this), scope, options);
            scopes.Add(records);
            return records;
        }
        internal void TickRecords() { scopes.RemoveAll(s => s.Closed); foreach (var scope in scopes.ToArray()) scope.Tick(); }
        internal void CloseRecordScopes() { protectedKeys = new ProtectedKeys(); foreach (var scope in scopes.ToArray()) scope.Dispose(); scopes.Clear(); }
    }

    public sealed partial class NetKit
    {
        private sealed class Vehicle
        {
            internal string Scope, Latch;
            internal long Player, Owner;
            internal bool Canonical, HasForeignFields;
            internal byte[] Data;
            internal Vehicle Copy() => new Vehicle { Scope = Scope, Latch = Latch, Player = Player, Canonical = Canonical, HasForeignFields = HasForeignFields, Data = (byte[])Data.Clone() };
        }
        private sealed class Vehicles : IRecordVehicles
        {
            internal readonly List<Vehicle> Live = new List<Vehicle>();
            internal long Session;
            public event Action SaveStarted;
            internal void BeginSave() => SaveStarted?.Invoke();
            public IEnumerable<(object, string, long, string, byte[])> Scan() =>
                Live.Where(v => v.Canonical).Select(v => ((object)v, v.Scope, v.Player, v.Latch, v.Data));
            public void Reown(object handle) => ((Vehicle)handle).Owner = Session;
            public void ClearFields(object handle)
            {
                var v = (Vehicle)handle;
                v.Owner = 0;
                v.HasForeignFields = false;
                v.Data = Array.Empty<byte>();
            }
            public bool Exists(object handle) => Live.Contains((Vehicle)handle);
            public object Create()
            {
                var v = new Vehicle();
                Live.Add(v);
                return v;
            }
            public void Write(object handle, string scope, long player, string latch, byte[] data)
            {
                var v = (Vehicle)handle;
                if (v.Owner != Session) throw new InvalidOperationException("Write to a record without server ownership.");
                if (v.HasForeignFields) throw new InvalidOperationException("Foreign data survived a rewrite.");
                v.Scope = scope;
                v.Player = player;
                v.Latch = latch;
                v.Data = (byte[])data.Clone();
                v.Canonical = true;
            }
        }
        private readonly Vehicles vehicles = new Vehicles();
        internal readonly HashSet<string> WorldKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string[]> keySaves = new List<string[]>();
        private readonly List<Vehicle[]> saves = new List<Vehicle[]>();
        private int selectedSave = -1;
        internal RecordBook Book;
        /// <summary>Whether record replication protection can install on the next server start.</summary>
        public bool RecordProtectionAvailable { get; set; } = true;
        /// <summary>World identity for this fixture.</summary>
        public long WorldUid { get; private set; } = 1;
        /// <summary>Number of record vehicles present in the live world.</summary>
        public int RecordVehicleCount => vehicles.Live.Count;
        /// <summary>Save after all records have been rewritten. Returns the zero-based backup index.</summary>
        public int SaveWorld()
        {
            vehicles.BeginSave();
            keySaves.Add(WorldKeys.ToArray());
            saves.Add(vehicles.Live.Select(v => v.Copy()).ToArray());
            return selectedSave = saves.Count - 1;
        }
        /// <summary>Discard every change made since the last completed save.</summary>
        public void CrashServer() => RestartFromSave();
        /// <summary>Restart using one of this world's earlier complete snapshots.</summary>
        public void RestoreBackup(int saveIndex)
        {
            if (saveIndex < 0 || saveIndex >= saves.Count) throw new ArgumentOutOfRangeException(nameof(saveIndex));
            selectedSave = saveIndex;
            RestartFromSave();
        }
        /// <summary>Join a fresh world with an empty save history.</summary>
        public void SwitchWorld(long worldUid)
        {
            WorldUid = worldUid;
            saves.Clear();
            keySaves.Clear();
            selectedSave = -1;
            RestartFromSave();
        }
        private void LoadRecords()
        {
            WorldKeys.Clear();
            if (selectedSave >= 0) WorldKeys.UnionWith(keySaves[selectedSave]);
            vehicles.Live.Clear();
            vehicles.Session = Server.Peer;
            // ZDO.Load clears ownership and assigns fresh IDs. Copy creates fresh handles with owner zero.
            if (selectedSave >= 0) vehicles.Live.AddRange(saves[selectedSave].Select(v => v.Copy()));
            Book?.Dispose();
            Book = RecordBook.Open(RecordProtectionAvailable, vehicles, WorldUid, Server.Peer);
        }
        /// <summary>Delete one record backing object between world saves.</summary>
        public void DeleteRecordVehicle(int index) => vehicles.Live.RemoveAt(index);
        /// <summary>Overwrite one object's identity, position, prefab, ownership and data.</summary>
        public void OverwriteRecordVehicle(int index)
        {
            var v = vehicles.Live[index];
            v.Scope = v.Latch = "foreign";
            v.Player = -1;
            v.Canonical = false;
            v.HasForeignFields = true;
            v.Owner = 0;
            v.Data = new byte[] { 255 };
        }
        /// <summary>Read current backing-object ownership, independently of the record API.</summary>
        public long RecordVehicleOwner(int index) => vehicles.Live[index].Owner;
    }
}
