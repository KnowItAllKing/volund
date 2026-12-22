using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Volund.Control;
using Volund.Net;
using Volund.Registry;
using Volund.Registry.Dependencies;
using D = Volund.Registry.Dependencies.RecordDependencies;

namespace Volund
{
    /// <summary>Server-authoritative progress saved with the current world.</summary>
    public static class ServerRecords
    {
        /// <summary>Register a scope on every participating machine, on the game thread. Null options use the defaults.
        /// Throws <see cref="ServiceUnavailableException"/> while server records or the peer channel is unusable,
        /// <see cref="ArgumentException"/> for an invalid source, a source whose GUID or name is not well-formed text, a
        /// source with an open scope on this machine, or an invalid client latch key or prefix, and
        /// <see cref="ArgumentOutOfRangeException"/> for an out-of-range <see cref="RecordOptions.MaxBytes"/>.</summary>
        public static RecordScope Register(Source scope, RecordOptions options = null)
        {
            Api.Require(ServiceNames.ServerRecords);
            Api.Require(ServiceNames.PeerChannel);
            return Game.RecordService.Current.Register(scope, options);
        }
    }
    /// <summary>Prefixes reserved for world-key changes originating on the server.</summary>
    public static class WorldKeys
    {
        /// <summary>Protect a prefix until the registration is disposed. Register on the server, on the game thread: the
        /// server's registrations decide which incoming key changes it refuses. An incoming key that the game reads as one
        /// of its own modifiers, by name, by number or as a comma list, is judged by that modifier's name too. Throws
        /// <see cref="ServiceUnavailableException"/> while server records is unusable, and <see cref="ArgumentException"/>
        /// for an invalid owner or a null or blank prefix, or one containing a space.
        /// Prefixes and incoming keys are lower-cased with the game thread's current culture each time; use prefixes of ASCII
        /// letters other than I, digits and punctuation, or keep that culture unchanged while the registration is active.</summary>
        public static IDisposable Protect(Source owner, string prefix)
        {
            Api.Require(ServiceNames.ServerRecords);
            return Game.RecordService.Current.Keys.Protect(owner, prefix);
        }
    }
}

namespace Volund.Game
{
    internal sealed partial class RecordService : IRecordEndpoint, IRecordVehicles
    {
        internal static RecordService Current { get; private set; } = new RecordService();
        internal readonly ProtectedKeys Keys = new ProtectedKeys(ModifierName);
        private readonly List<RecordScope> scopes = new List<RecordScope>();
        private readonly VehicleVisibility<ZDOID, ZDO> visibility = new VehicleVisibility<ZDOID, ZDO>(zdo => Id.Get(zdo));
        private HashSet<ZDOID> privateIds => visibility.Ids;
        private RecordBook book;
        public event Action SaveStarted;
        private ZDOMan manager;
        private ZNet loaded;
        private GameObject prefab;
        private bool installed;
        private int vehicleHash, destroyHash, requestHash;
        private const string VehicleName = "volund_record_vehicle";
        private const string ScopeKey = "volund.records.scope", PlayerKey = "volund.records.player",
            LatchKey = "volund.records.latch", PayloadKey = "volund.records.data";
        private static readonly Vector3 Position = new Vector3(255 * 64, 0, 255 * 64);
        private const int Sector = 511 * 512 + 511;
        private static readonly GameStaticGetter<ZNet> Net = Bind.StaticGetter<ZNet>(PresentationDependencies.Net);
        private static readonly GameStaticGetter<ZDOMan> Manager = Bind.StaticGetter<ZDOMan>(BodyDependencies.Data);
        private static readonly GameMethod<Func<ZNet, long>> Uid = Bind.Method<Func<ZNet, long>>(D.WorldUid);
        private static readonly GameStaticField<Player> PlayerInstance = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private static readonly GameMethod<Func<Player, long>> PlayerId = Bind.Method<Func<Player, long>>(D.LocalPlayerId);
        private static readonly GameMethod<Func<UserInfo>> User = Bind.Method<Func<UserInfo>>(D.LocalUser);
        private delegate string FormatUser(ref Splatform.PlatformUserID account);
        private static readonly GameMethod<FormatUser> Format = Bind.Method<FormatUser>(D.FormatUser);
        private static readonly GameField<UserInfo, Splatform.PlatformUserID> Account = Bind.Field<UserInfo, Splatform.PlatformUserID>(D.UserId);
        private static readonly GameMethod<Func<string, int>> Hash = Bind.Method<Func<string, int>>(D.StableHash);
        private static readonly GameStaticField<Action> Saving = Bind.StaticField<Action>(D.SaveStart);
        private static readonly GameField<ZNetScene, Dictionary<int, GameObject>> Prefabs = Bind.Field<ZNetScene, Dictionary<int, GameObject>>(D.Prefabs);
        private static readonly GameField<ZDOMan, List<ZDO>[]> Sectors = Bind.Field<ZDOMan, List<ZDO>[]>(D.Sectors);
        private static readonly GameField<ZDOMan, Dictionary<ZDOID, ZDO>> Objects = Bind.Field<ZDOMan, Dictionary<ZDOID, ZDO>>(D.Objects);
        private static readonly GameMethod<Func<ZDO, Vector3>> GetPosition = Bind.Method<Func<ZDO, Vector3>>(D.GetPosition);
        private static readonly GameMethod<Func<ZDOMan, Dictionary<ZoneSystem.SectorIndex, List<ZDO>>>> Portals =
            Bind.Method<Func<ZDOMan, Dictionary<ZoneSystem.SectorIndex, List<ZDO>>>>(D.Portals);
        private static readonly GameMethod<Action<ZDOMan>> DirtyPortals = Bind.Method<Action<ZDOMan>>(D.DirtyPortals);
        private static readonly GameMethod<Action<ZDOMan, ZoneSystem.SectorIndex>> DirtyChunk =
            Bind.Method<Action<ZDOMan, ZoneSystem.SectorIndex>>(D.DirtyChunk);
        private static Func<uint, ZoneSystem.SectorIndex> sectorIndex;
        private static readonly GameField<ZDO, ZDOID> Id = Bind.Field<ZDO, ZDOID>(LooseDependencies.Identity);
        private static readonly GameMethod<Func<ZDOMan, Vector3, int, ZDO>> NewObject = Bind.Method<Func<ZDOMan, Vector3, int, ZDO>>(D.Create);
        private static readonly GameMethod<Func<ZDOMan, ZDOID, ZDO>> Lookup = Bind.Method<Func<ZDOMan, ZDOID, ZDO>>(BodyDependencies.Lookup);
        private static readonly GameMethod<Func<ZDO, int>> PrefabHash = Bind.Method<Func<ZDO, int>>(D.Prefab);
        private static readonly GameMethod<Action<ZDO, ZDOID>> ReleaseFields = Bind.Method<Action<ZDO, ZDOID>>(D.ClearFields);
        private static readonly GameMethod<Action<ZDO, Quaternion>> Rotation = Bind.Method<Action<ZDO, Quaternion>>(D.Rotation);
        private static readonly GameMethod<Action<ZDO, ZDO.ObjectType>> Category = Bind.Method<Action<ZDO, ZDO.ObjectType>>(D.ObjectType);
        private static readonly GameMethod<Action<ZDO, bool>> Distant = Bind.Method<Action<ZDO, bool>>(D.Distant);
        private static readonly GameMethod<Action<ZDO, int>> SetPrefab = Bind.Method<Action<ZDO, int>>(D.SetPrefab);
        private static readonly GameMethod<Action<ZDO, long>> Owner = Bind.Method<Action<ZDO, long>>(D.Reown);
        private static readonly GameMethod<Action<ZDO, Vector3>> Move = Bind.Method<Action<ZDO, Vector3>>(D.Position);
        private static readonly GameAccessor<ZDO, bool> Persistent = Bind.Accessor<ZDO, bool>(D.Persistent);
        private static readonly GameAccessor<ZDO, uint> DataRevision = Bind.Accessor<ZDO, uint>(D.DataRevision);
        private static readonly GameAccessor<ZDO, ushort> OwnerRevision = Bind.Accessor<ZDO, ushort>(D.OwnerRevision);
        private static readonly GameMethod<Action<ZDOMan, ZDO>> Dirty = Bind.Method<Action<ZDOMan, ZDO>>(D.Dirty);
        private static readonly GameMethod<Action<ZDOMan, ZDOID>> Remove = Bind.Method<Action<ZDOMan, ZDOID>>(D.Remove);
        private static readonly GameMethod<Func<ZDO, string, string, string>> Text = Bind.Method<Func<ZDO, string, string, string>>(D.GetText);
        private static readonly GameMethod<Func<ZDO, string, long, long>> Number = Bind.Method<Func<ZDO, string, long, long>>(BodyDependencies.PlayerId);
        private static readonly GameMethod<Func<ZDO, string, byte[], byte[]>> Bytes = Bind.Method<Func<ZDO, string, byte[], byte[]>>(BodyDependencies.Record);
        private static readonly GameMethod<Action<ZDO, string, string>> PutText = Bind.Method<Action<ZDO, string, string>>(D.SetText);
        private static readonly GameMethod<Action<ZDO, string, long>> PutNumber = Bind.Method<Action<ZDO, string, long>>(D.SetLong);
        private static readonly GameMethod<Action<ZDO, string, byte[]>> PutBytes = Bind.Method<Action<ZDO, string, byte[]>>(BodyDependencies.Publish);

        public PeerProtocol Peers => PeerNetwork.Instance.Protocol;
        public CallbackGuard Guard => Callbacks.Guard;
        public double Now => PeerNetwork.Instance.Now;
        private static readonly GameStaticGetter<World> WorldData = Bind.StaticGetter<World>(D.World);
        public long World => Peers.Server == 0 || Net.Get() == null || WorldData.Get() == null ? 0 : Uid.Call(Net.Get());
        public IEnumerable<RecordScope> Scopes => scopes;
        public RecordBook Book => installed && Api.IsUsable(ServiceNames.ServerRecords) && loaded != null && ReferenceEquals(loaded, Net.Get()) ? book : null;
        public void Warn(string message) => VolundPlugin.Warn(message);
        public IEnumerable<PeerIdentity> ConnectedCharacters
        {
            get
            {
                var remote = PeerNetwork.Instance.ConnectedCharacters();
                return remote != null && Identify(Peers.Local, out var local) ? remote.Append(local) : remote;
            }
        }
        public bool Identify(long peer, out PeerIdentity who)
        {
            who = default;
            if (peer != Peers.Local)
                return PeerNetwork.Instance.HasRoute(peer) && Volund.Peers.TryIdentify(peer, out who);
            var player = PlayerInstance.Get();
            if (Book == null || player == null) return false;
            var account = Account.Get(User.Call());
            string user = Format.Call(ref account);
            if (user.StartsWith("Steam_", StringComparison.Ordinal)) user = user.Substring(6);
            who = new PeerIdentity(peer, user, user, PeerBackend.Other, PlayerId.Call(player), default);
            return true;
        }
        internal RecordScope Register(Source source, RecordOptions options)
        {
            var scope = new RecordScope(this, source, options);
            scopes.Add(scope);
            return scope;
        }

        private static MethodInfo Patch(string name) => typeof(RecordService).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        internal static void Install()
        {
            var service = ServiceCatalog.ServerRecords;
            if (!Api.IsUsable(ServiceNames.PeerChannel)) throw new InvalidOperationException("Records require peer-channel.");
            var s = Current;
            ResolveFilters();
            _ = KeyValue.Call;
            sectorIndex = Bind.Constructor<uint, ZoneSystem.SectorIndex>(D.SectorIndex);
            s.vehicleHash = Hash.Call(VehicleName);
            s.destroyHash = Hash.Call("DestroyZDO");
            s.requestHash = Hash.Call("RequestZDO");
            if (Hooks.Postfix(service, D.NetworkFields, Patch(nameof(FilterConnection))) == null ||
                Hooks.Prefix(service, D.Invalidate, Patch(nameof(AllowDeserialize))) == null ||
                Hooks.Finalizer(service, D.Send, Patch(nameof(EndSend))) == null ||
                Hooks.Postfix(service, D.Sync, Patch(nameof(FilterSync)), Priority.Last) == null ||
                Hooks.Prefix(service, D.SendDestroyed, Patch(nameof(FilterDestroyed))) == null ||
                Hooks.Prefix(service, D.Route, Patch(nameof(FilterRoute))) == null ||
                Hooks.Prefix(service, D.Deserialize, Patch(nameof(AllowDeserialize))) == null ||
                Hooks.Prefix(service, D.ReceiveRoute, Patch(nameof(EnterRoute))) == null ||
                Hooks.Finalizer(service, D.ReceiveRoute, Patch(nameof(ExitRoute))) == null ||
                Hooks.Prefix(service, D.LocalRoute, Patch(nameof(EnterLocalRoute))) == null ||
                Hooks.Finalizer(service, D.LocalRoute, Patch(nameof(ExitRoute))) == null ||
                Hooks.Prefix(service, D.SetKey, Patch(nameof(AllowKey))) == null ||
                Hooks.Prefix(service, D.RemoveKey, Patch(nameof(AllowKey))) == null ||
                Hooks.Postfix(service, D.SceneAwake, Patch(nameof(RegisterPrefab))) == null ||
                Hooks.Postfix(service, D.Loaded, Patch(nameof(WorldLoaded))) == null)
                throw new InvalidOperationException("Record protection could not be installed.");
            Saving.Set(Saving.Get() + Save);
            s.installed = true;
        }

        private static void RegisterPrefab(ZNetScene __instance)
        {
            if (!Current.installed) return;
            try
            {
                var holder = new GameObject("Volund record prefabs");
                holder.SetActive(false);
                holder.transform.SetParent(__instance.transform, false);
                var prefab = new GameObject(VehicleName);
                prefab.transform.SetParent(holder.transform, false);
                prefab.AddComponent<ZNetView>();
                Prefabs.Get(__instance).Add(Current.vehicleHash, prefab);
                Current.prefab = prefab;
            }
            catch (Exception e) { ServiceStates.Fault(ServiceNames.ServerRecords, "registering the record prefab", e); }
        }

        private static void WorldLoaded(ZNet __instance)
        {
            var s = Current;
            if (!s.installed) return;
            try
            {
                foreach (var scope in s.scopes.ToArray()) scope.Reset();
                s.book?.Dispose();
                s.book = null;
                s.saveFaulted = false;
                s.privateIds.Clear();
                s.privateWireIds.Clear();
                s.loaded = __instance;
                s.manager = Manager.Get();
                if (Api.IsUsable(ServiceNames.ServerRecords))
                {
                    if (s.prefab == null) throw new InvalidOperationException("The record vehicle is unavailable.");
                    s.book = RecordBook.Open(s.installed, s, Uid.Call(__instance), BodyPeers.Local, s.Warn);
                }
                else foreach (var _ in s.Scan()) { }
            }
            catch (Exception e) { ServiceStates.Fault(ServiceNames.ServerRecords, "loading world records", e); }
        }

        private bool saveFaulted;
        private static void Save()
        {
            var s = Current;
            if (s.book == null || s.saveFaulted) return;
            try
            {
                if (ReferenceEquals(s.loaded, Net.Get()) && ReferenceEquals(s.manager, Manager.Get())) s.SaveStarted?.Invoke();
            }
            catch (Exception e)
            {
                s.saveFaulted = true;
                ServiceStates.Fault(ServiceNames.ServerRecords, "saving world records", e);
            }
        }

        public void Sweep(HashSet<object> owned, HashSet<object> quarantine)
        {
            var victims = new HashSet<ZDO>();
            foreach (var entry in Objects.Get(manager))
            {
                var zdo = entry.Value;
                var position = GetPosition.Call(zdo);
                if (!RecordBook.InStorage(position.x, position.z) && PrefabHash.Call(zdo) != vehicleHash &&
                    (quarantine.Count == 0 || !quarantine.Contains(entry.Key))) continue;
                if (!owned.Contains(entry.Key)) victims.Add(zdo);
            }
            if (victims.Count == 0) return;

            var sectors = Sectors.Get(manager);
            Predicate<ZDO> remove = victims.Contains;
            for (int i = 0; i < sectors.Length; i++)
                if (sectors[i] != null && sectors[i].RemoveAll(remove) != 0)
                    DirtyChunk.Call(manager, sectorIndex((uint)i));
            var portals = Portals.Call(manager);
            foreach (var pair in portals.ToArray())
            {
                if (pair.Value.RemoveAll(remove) == 0) continue;
                if (pair.Value.Count == 0) portals.Remove(pair.Key);
                DirtyPortals.Call(manager);
            }
            foreach (var zdo in victims) Remove.Call(manager, Id.Get(zdo));
        }

        public IEnumerable<(object, string, long, string, byte[])> Scan()
        {
            foreach (var zdo in Sectors.Get(manager)[Sector] ?? Enumerable.Empty<ZDO>())
            {
                if (PrefabHash.Call(zdo) != vehicleHash) continue;
                var id = Id.Get(zdo);
                Remember(id);
                yield return (id, GetPosition.Call(zdo).Equals(Position) && Persistent.Get(zdo) ? Text.Call(zdo, ScopeKey, "") : null, Number.Call(zdo, PlayerKey, 0),
                    Text.Call(zdo, LatchKey, ""), Bytes.Call(zdo, PayloadKey, Array.Empty<byte>()));
            }
        }

        public bool Exists(object handle) => Lookup.Call(manager, (ZDOID)handle) != null;

        public object Create()
        {
            var zdo = NewObject.Call(manager, Position, vehicleHash);
            var id = Id.Get(zdo);
            Remember(id);
            return id;
        }

        public void ClearFields(object handle) => ReleaseFields.Call(Lookup.Call(manager, (ZDOID)handle), (ZDOID)handle);

        public void Reown(object handle) => Owner.Call(Lookup.Call(manager, (ZDOID)handle), BodyPeers.Local);

        public object Stamp(object handle)
        {
            var zdo = Lookup.Call(manager, (ZDOID)handle);
            return (DataRevision.Get(zdo), OwnerRevision.Get(zdo), PrefabHash.Call(zdo), GetPosition.Call(zdo),
                Persistent.Get(zdo), Outside.Get(zdo), Bytes.Call(zdo, PayloadKey, null));
        }

        public void Write(object handle, string scope, long player, string latch, byte[] data)
        {
            var zdo = Lookup.Call(manager, (ZDOID)handle);
            SetPrefab.Call(zdo, vehicleHash);
            Persistent.Set(zdo, true);
            Category.Call(zdo, default);
            Distant.Call(zdo, false);
            Rotation.Call(zdo, Quaternion.identity);
            if (Outside.Get(zdo)) Move.Call(zdo, Position + Vector3.right);
            Move.Call(zdo, Position);
            PutText.Call(zdo, ScopeKey, scope);
            PutNumber.Call(zdo, PlayerKey, player);
            PutText.Call(zdo, LatchKey, latch);
            PutBytes.Call(zdo, PayloadKey, data);
            Dirty.Call(manager, zdo);
        }

        internal static void Tick()
        {
            var s = Current;
            if (s.book != null && (s.loaded == null || !ReferenceEquals(Net.Get(), s.loaded)))
            {
                s.book.Dispose();
                s.book = null;
                s.manager = null;
                s.loaded = null;
                s.privateIds.Clear();
                s.privateWireIds.Clear();
                foreach (var scope in s.scopes.ToArray()) scope.Reset();
            }
            Current.scopes.RemoveAll(scope => scope.Closed);
            s.ticking.Clear();
            s.ticking.AddRange(s.scopes);
            foreach (var scope in s.ticking) scope.Tick();
            s.ticking.Clear();
        }
        private readonly List<RecordScope> ticking = new List<RecordScope>();
        internal static void CancelRegistrations()
        {
            var s = Current;
            if (s.scopes.Count == 0) return;
            foreach (var scope in s.scopes.ToArray()) scope.Dispose();
            s.scopes.Clear();
        }

        internal static void Stop()
        {
            var s = Current;
            s.book?.Dispose();
            if (s.installed) Saving.Set(Saving.Get() - Save);
            CancelRegistrations();
            Current = new RecordService();
        }
    }
}
