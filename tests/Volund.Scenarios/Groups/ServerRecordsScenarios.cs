using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Bench.Harness;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Volund.Scenarios.Framework;
using ValheimGame = global::Game;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.ServerRecordsScenarios))]

namespace Volund.Scenarios.Groups
{
    /// <summary>
    /// Server-side records, world latches and protected world keys: the single-player and one-client rows of
    /// docs/server-records-gates.md (two-client pair.* rows and the crossplay row are not written). Every game fact
    /// a check rests on names its decompiled file and line (client build unless "server" is said).
    /// </summary>
    public sealed class ServerRecordsScenarios : ScenarioGroup
    {
        // ---------------------------------------------------------------- names and constants

        private const string ScopeGuid = "volund.test.records";
        private const string VehicleName = "volund_record_vehicle";
        private static readonly int VehicleHash = VehicleName.GetStableHashCode();
        private const string ScopeKey = "volund.records.scope";
        private const string PlayerKey = "volund.records.player";
        private const string LatchKey = "volund.records.latch";
        private const string PayloadKey = "volund.records.data";
        private const string FixtureTag = "volund.test.records.fixture";
        private const string OrdinaryPiece = "wood_floor";
        private const string RoutedKeyRpc = "VolundRecordsTest_SetKey";
        private const string OracleRpc = "VolundRecordsTest_Oracle";
        private const string PingRpc = "VolundRecordsTest_Ping";
        private const string VolundSource = "Volund";

        // Storage sector (255,255) = 511 * 512 + 511, positioned at (16320, 0, 16320) (server ZoneSystem.cs:2982-3004).
        private static readonly Vector3 Storage = new Vector3(16320f, 0f, 16320f);
        private static readonly Vector3 FarOutside = new Vector3(1000000f, 0f, 1000000f);
        // Adjacent to Storage in sector (254, 255): outside RecordBook.InStorage (x < 16288), inside NearSimulationDistance.
        private static readonly Vector3 NearStorage = new Vector3(16256f, 0f, 16320f);
        // Inside sector (255, 255) (16288 <= x,z < 16352) but not equal to Storage.
        private static readonly Vector3 MisplacedInStorage = new Vector3(16300f, 0f, 16300f);
        private const int StorageSector = 511 * 512 + 511;

        private static ServerQuery s_query;
        private static ProcessLog s_log;
        private static bool s_logInstalled;

        // Game private members read for setup, observation and misbehaving-client fixtures (never Volund internals).
        private static readonly FieldInfo ZdoByIdField = Field(typeof(ZDOMan), "m_objectsByID");
        private static readonly FieldInfo ZdoBySectorField = Field(typeof(ZDOMan), "m_objectsBySector");
        private static readonly FieldInfo ZdoPeersField = Field(typeof(ZDOMan), "m_peers");
        private static readonly FieldInfo DirtyChunksField = Field(typeof(ZDOMan), "m_dirtyChunks");
        private static readonly FieldInfo ChunkMappingField = Field(typeof(ZDOMan), "m_chunkSaveMapping");
        private static readonly FieldInfo DestroySendListField = Field(typeof(ZDOMan), "m_destroySendList");
        private static readonly FieldInfo ZdoPrefabField = Field(typeof(ZDO), "m_prefab");
        private static readonly PropertyInfo ZdoOutsideProp = AccessTools.Property(typeof(ZDO), "OutsideZones");
        private static readonly FieldInfo NamedPrefabsField = Field(typeof(ZNetScene), "m_namedPrefabs");
        private static readonly FieldInfo UserInfoIdField = AccessTools.Field(typeof(UserInfo), "UserId");
        private static readonly MethodInfo GameContinueLogoutMethod = AccessTools.DeclaredMethod(typeof(ValheimGame), "ContinueLogout", new[] { typeof(bool), typeof(bool), typeof(bool) });
        private static readonly MethodInfo CreateSyncListMethod = AccessTools.DeclaredMethod(typeof(ZDOMan), "CreateSyncList", new[] { typeof(ZDOMan.ZDOPeer), typeof(List<ZDO>) });
        private static readonly MethodInfo SendDestroyedMethod = AccessTools.DeclaredMethod(typeof(ZDOMan), "SendDestroyed", Type.EmptyTypes);
        private static readonly MethodInfo RouteRpcMethod = AccessTools.DeclaredMethod(typeof(ZRoutedRpc), "RouteRPC", new[] { typeof(ZRoutedRpc.RoutedRPCData) });
        private static readonly MethodInfo RpcRoutedRpcMethod = AccessTools.DeclaredMethod(typeof(ZRoutedRpc), "RPC_RoutedRPC", new[] { typeof(ZRpc), typeof(ZPackage) });
        private static readonly MethodInfo RpcZdoDataMethod = AccessTools.DeclaredMethod(typeof(ZDOMan), "RPC_ZDOData", new[] { typeof(ZRpc), typeof(ZPackage) });
        private static readonly MethodInfo PrepareSaveMethod = AccessTools.DeclaredMethod(typeof(ZDOMan), "PrepareSave", Type.EmptyTypes);
        private static readonly MethodInfo SetDirtySectorMethod = AccessTools.DeclaredMethod(typeof(ZDOMan), "SetDirtySector", new[] { typeof(ZDO) });
        private static readonly MethodInfo SendServerSyncPlayerDataMethod = AccessTools.DeclaredMethod(typeof(ZNet), "SendServerSyncPlayerData", new[] { typeof(ZNetPeer) });
        private static readonly FieldInfo NetPublicRefPosField = Field(typeof(ZNet), "m_publicReferencePosition");
        private static readonly FieldInfo NetSyncedPlayerDataField = Field(typeof(ZNet), "m_serverSyncedPlayerData");

        private static FieldInfo Field(Type type, string name) =>
            AccessTools.Field(type, name) ?? throw new MissingFieldException(type.Name, name);

        public override string Name => "records";

        public override void Register(Registrar r)
        {
            EnsureLogListener();

            // Rows 1-4: single player / local host.
            r.Scenario("volund.records.local", RecordsLocal, 180f);
            r.HostOnly("volund.records.local", "local host record save, reload and Steam binding");
            r.Scenario("volund.records.local.no-save", RecordsLocalNoSave, 180f);
            r.HostOnly("volund.records.local.no-save", "local host quit without save and reload");
            r.Scenario("volund.records.local.host-connection", RecordsLocalHostConnection, 90f);
            r.HostOnly("volund.records.local.host-connection", "host loopback PeerConnection grant");
            r.Scenario("volund.latch.local", LatchLocal, 180f);
            r.HostOnly("volund.latch.local", "local host latch persistence across save and reload");

            // Rows 5-20, 26-27: dedicated server (and host where the gate specifies).
            r.Explicit("volund.server.records.exclusion",
                "the supported mod set (pack flavour) to verify CreateSyncList postfix ordering against third-party mods",
                ServerExclusion, 360f);
            r.RestartsServer("volund.server.records.exclusion");

            r.ServerCheck("volund.server.records.request", ServerRequest, 120f);

            r.ServerCheck("volund.server.records.tamper", ServerTamper, 240f);
            r.RestartsServer("volund.server.records.tamper");

            r.Explicit("volund.server.records.forged-vehicle",
                "a saved non-persistent vehicle (Valheim 1.0.32 ZDOMan.AddObjectsPerChunk skips non-persistent ZDOs)",
                ServerForgedVehicle, 600f);
            r.RestartsServer("volund.server.records.forged-vehicle");

            r.ServerCheck("volund.server.records.restart", ServerRestart, 240f);
            r.RestartsServer("volund.server.records.restart");

            // The game writes no chunk left without objects, and loads that chunk's last file again. These two rows
            // show that removing the last record and changing a loaded one both survive a restart.
            r.ServerCheck("volund.server.records.remove-last", ServerRemoveLast, 300f);
            r.RestartsServer("volund.server.records.remove-last");
            r.ServerCheck("volund.server.records.update-loaded", ServerUpdateLoaded, 300f);
            r.RestartsServer("volund.server.records.update-loaded");

            // Needs the run's throwaway world (game-test-server.sh --throwaway-world); skipped on any other world.
            r.ServerCheck("volund.server.records.crash", ServerCrash, 300f);
            r.RestartsServer("volund.server.records.crash");

            r.Explicit("volund.server.records.backup",
                "a harness backup/restore action (C0's restore action) on the throwaway world",
                ServerBackup, 120f);
            r.RestartsServer("volund.server.records.backup");

            r.ServerCheck("volund.server.records.own-read", ServerOwnRead, 120f);
            r.ServerCheck("volund.server.records.forged-subject", ServerForgedSubject, 120f);
            r.ServerCheck("volund.server.records.connection-grant", ServerConnectionGrant, 120f);

            r.ServerCheck("volund.server.latch.once", ServerLatchOnce, 480f);
            r.RestartsServer("volund.server.latch.once");

            r.ServerAndHostCheck("volund.server.worldkeys.protect", ServerWorldKeysProtect, 120f);
            r.ServerCheck("volund.server.records.oracle", ServerOracle, 180f);

            r.Explicit("volund.server.records.save-cost",
                "a throwaway server world (--throwaway-world) and time budget to grow 1,000,000 objects and 4,096 x 1,024 grants",
                ServerSaveCost, 900f);

            r.Explicit("volund.server.records.fail-closed",
                "a startup hook-failure flag, listen host with a remote client, throwing AllowDeserialize/FilterConnection without library reflection, and second_world in bench.toml",
                ServerFailClosed, 480f);
            r.RestartsServer("volund.server.records.fail-closed");

            r.ServerCheck("volund.server.records.log-flood", ServerLogFlood, 600f);
            r.RestartsServer("volund.server.records.log-flood");

            r.Explicit("volund.server.records.world-version",
                "a save whose chunk header carries an earlier Version.World (Valheim 1.0.32 SaveChunk always writes 42)",
                ServerWorldVersion, 120f);
            r.RestartsServer("volund.server.records.world-version");

            r.ServerCheck("volund.server.records.offline-grant", ServerOfflineGrant, 240f);

            r.Explicit("volund.server.records.remove",
                "a harness backup/restore action to restore the save made before removal",
                ServerRemove, 300f);
            r.RestartsServer("volund.server.records.remove");

            r.FixturePrefab(OrdinaryPiece);
            s_query = r.Query("volund-records", Answer);
            r.RecoverStep(RecoverLeftovers);
            r.EveryFrame("server records: routed key RPC, offline-grant job, large-world builder", Watch);
        }

        // ---------------------------------------------------------------- process-wide log listener

        /// <summary>
        /// Captures Volund log lines and missing-prefab warnings for the vehicle hash from plugin registration onward
        /// (including ServerLoadWorld on a dedicated server before any client joins). Touches no game state.
        /// </summary>
        private sealed class ProcessLog : ILogListener
        {
            private readonly object gate = new object();
            private readonly List<(long Seq, double At, LogLevel Level, string Source, string Text)> entries =
                new List<(long, double, LogLevel, string, string)>();
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private long seq;

            // Load-log summary for the most recent world load (server-records: lines).
            private readonly List<string> recordLines = new List<string>();
            private bool recordLinesNonAscii;
            private long recordLinesTotalChars;
            private long recordLinesTotalCount;

            internal long Mark() { lock (gate) return seq; }

            internal void ResetRecordLoadWindow()
            {
                lock (gate)
                {
                    recordLines.Clear();
                    recordLinesNonAscii = false;
                    recordLinesTotalChars = 0;
                    recordLinesTotalCount = 0;
                }
            }

            public void LogEvent(object sender, LogEventArgs e)
            {
                string src = e.Source?.SourceName ?? "";
                string text = e.Data?.ToString() ?? "";
                bool isVolund = src == VolundSource;
                bool isMissingVehicle = text.Contains("Missing prefab") &&
                    (text.Contains(VehicleHash.ToString(CultureInfo.InvariantCulture)) || text.Contains(VehicleName));
                bool isUnknownPrefab = text.Contains("unknown prefabs") || text.Contains("Hash " + VehicleHash);
                if (!isVolund && !isMissingVehicle && !isUnknownPrefab) return;
                lock (gate)
                {
                    long id = ++seq;
                    if (isVolund && text.StartsWith("server-records:", StringComparison.Ordinal))
                    {
                        recordLinesTotalCount++;
                        recordLinesTotalChars += text.Length;
                        if (!IsPrintableAscii(text)) recordLinesNonAscii = true;
                        if (recordLines.Count < 1200) recordLines.Add(text);
                    }
                    if (entries.Count < 4000) entries.Add((id, clock.Elapsed.TotalSeconds, e.Level, src, text));
                }
            }

            internal List<(long Seq, double At, LogLevel Level, string Source, string Text)> Since(long mark)
            {
                lock (gate) return entries.Where(x => x.Seq > mark).ToList();
            }

            internal (long Count, long Chars, bool NonAscii, List<string> Sample) SnapshotRecordLines()
            {
                lock (gate) return (recordLinesTotalCount, recordLinesTotalChars, recordLinesNonAscii, recordLines.ToList());
            }

            internal List<string> UnexpectedSince(long mark, bool allowVehicleMissing = false, bool allowFilterFault = false)
            {
                var problems = new List<string>();
                foreach (var e in Since(mark))
                {
                    if (e.Source == VolundSource)
                    {
                        bool isException = e.Text.Contains("Exception", StringComparison.Ordinal) ||
                            (e.Level & (LogLevel.Error | LogLevel.Fatal)) != 0;
                        if (isException && !(allowFilterFault && e.Text.Contains("server-records", StringComparison.Ordinal)))
                            problems.Add($"{e.Level}: {e.Text}");
                    }
                    else if (!allowVehicleMissing && e.Text.Contains("Missing prefab"))
                    {
                        problems.Add($"Game: {e.Text}");
                    }
                }
                return problems;
            }

            public void Dispose() { }
        }

        private static void EnsureLogListener()
        {
            if (s_logInstalled) return;
            s_logInstalled = true;
            s_log = new ProcessLog();
            BepInEx.Logging.Logger.Listeners.Add(s_log);
        }

        private static bool IsPrintableAscii(string s)
        {
            foreach (char c in s)
                if (c < 0x20 || c > 0x7E) return false;
            return true;
        }

        // ---------------------------------------------------------------- helpers: scope keys, encoding, ZDOs

        private static Source ScopeSource(string name) => new Source(ScopeGuid, name);

        private static string EncodedScope(Source s) =>
            s.PluginGuid.Length.ToString(CultureInfo.InvariantCulture) + "/" + s.PluginGuid + s.Name;

        private static string RunToken() => Guid.NewGuid().ToString("N").Substring(0, 10);

        private static string Hex(byte[] bytes) => bytes == null ? "null" : BitConverter.ToString(bytes);

        private static bool BytesEqual(byte[] a, byte[] b) =>
            a != null && b != null && a.Length == b.Length && a.SequenceEqual(b);

        /// <summary>
        /// Encodes a valid v1 record blob matching RecordBook.Row.Encode / Decode (RecordBook.cs:153-208):
        /// byte version=1, string platform, long revision, int count=min(1024, revision), count distinct 16-byte Guids, payload.
        /// </summary>
        private static byte[] EncodeRecordBlob(string platform, long revision, byte[] payload, int seed = 1)
        {
            int count = (int)Math.Min(1024L, revision);
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            w.Write((byte)1);
            w.Write(platform ?? "");
            w.Write(revision);
            w.Write(count);
            for (int i = 0; i < count; i++)
            {
                var g = new byte[16];
                BitConverter.GetBytes(seed).CopyTo(g, 0);
                BitConverter.GetBytes(i + 1).CopyTo(g, 4);
                BitConverter.GetBytes(revision).CopyTo(g, 8);
                w.Write(g);
            }
            if (payload != null && payload.Length > 0) w.Write(payload);
            w.Flush();
            return ms.ToArray();
        }

        private static Dictionary<ZDOID, ZDO> ObjectsById() =>
            (Dictionary<ZDOID, ZDO>)ZdoByIdField.GetValue(ZDOMan.instance);

        private static List<ZDO>[] ObjectsBySector() =>
            (List<ZDO>[])ZdoBySectorField.GetValue(ZDOMan.instance);

        private static List<ZDOMan.ZDOPeer> ZdoPeers() =>
            (List<ZDOMan.ZDOPeer>)ZdoPeersField.GetValue(ZDOMan.instance);

        private static HashSet<ZoneSystem.ChunkIndex>[] DirtyChunks() =>
            (HashSet<ZoneSystem.ChunkIndex>[])DirtyChunksField.GetValue(ZDOMan.instance);

        private static ChunkSaveMapping ChunkMapping() =>
            (ChunkSaveMapping)ChunkMappingField.GetValue(ZDOMan.instance);

        private static bool IsOutsideZones(ZDO zdo) => (bool)ZdoOutsideProp.GetValue(zdo);

        private static List<ZDO> SectorList(int sector)
        {
            var sectors = ObjectsBySector();
            return sector >= 0 && sector < sectors.Length && sectors[sector] != null
                ? sectors[sector]
                : new List<ZDO>();
        }

        // Record objects in storage, not counting the store's keeper, which keeps the storage chunk from emptying.
        private const string KeeperScope = "volund.keeper";
        private static List<ZDO> VehiclesInStorage() =>
            SectorList(StorageSector).Where(z => z != null && z.GetPrefab() == VehicleHash && z.GetString(ScopeKey, "") != KeeperScope).ToList();

        /// <summary>Creates a persistent server ZDO cleanly (server ZDOMan.cs:719-735, server ZDO.cs:258-266).</summary>
        private static ZDO CreateServerZdo(Vector3 pos, int prefabHash, bool persistent = true, string tag = null)
        {
            var zdo = ZDOMan.instance.CreateNewZDO(pos, prefabHash);
            zdo.SetPrefab(prefabHash);
            zdo.Persistent = persistent;
            zdo.SetOwner(ZDOMan.GetSessionID());
            if (!string.IsNullOrEmpty(tag)) zdo.Set(FixtureTag, tag);
            if (persistent) ZDOMan.instance.SetDirtySector(zdo);
            if (ValheimGame.instance != null && ValheimGame.instance.PortalPrefabHash.Contains(prefabHash))
                ZDOMan.instance.SetDirtyPortals();
            return zdo;
        }

        /// <summary>Builds a ZDO's serialized body without calling IncreaseDataRevision / ClientChanged (server ZDO.cs:587-595, 867-938).</summary>
        private static ZPackage SerializeForgedZdo(ZDOID id, int prefabHash, bool persistent,
            Action<ZDOID> setFields = null)
        {
            var tmp = new ZDO();
            tmp.Init();
            tmp.m_uid = id;
            tmp.Persistent = persistent;
            ZdoPrefabField.SetValue(tmp, prefabHash);
            try
            {
                setFields?.Invoke(id);
                var inner = new ZPackage();
                tmp.Serialize(inner);
                return inner;
            }
            finally
            {
                ZDOExtraData.Release(tmp, id);
            }
        }

        /// <summary>Wraps invalid-sector IDs and ZDO entries into a ZDOData packet (server ZDOMan.cs:1061-1174).</summary>
        private static ZPackage BuildZdoDataPacket(
            IEnumerable<ZDOID> invalidIds,
            IEnumerable<(ZDOID Id, ushort OwnerRev, uint DataRev, long Owner, Vector3 Pos, ZPackage Body)> entries)
        {
            var pkg = new ZPackage();
            var inv = invalidIds?.ToList() ?? new List<ZDOID>();
            pkg.Write(inv.Count);
            foreach (var id in inv) pkg.Write(id);
            if (entries != null)
            {
                foreach (var e in entries)
                {
                    pkg.Write(e.Id);
                    pkg.Write(e.OwnerRev);
                    pkg.Write(e.DataRev);
                    pkg.Write(e.Owner);
                    pkg.Write(e.Pos);
                    pkg.Write(e.Body);
                }
            }
            pkg.Write(ZDOID.None);
            return pkg;
        }

        /// <summary>Builds a DestroyZDO ZPackage containing the given IDs (server ZDOMan.cs:978-985).</summary>
        private static ZPackage BuildDestroyPackage(IList<ZDOID> ids)
        {
            var pkg = new ZPackage();
            pkg.Write(ids.Count);
            for (int i = 0; i < ids.Count; i++) pkg.Write(ids[i]);
            return pkg;
        }

        /// <summary>Sends a raw RoutedRPC envelope directly to the server peer (server ZRoutedRpc.cs:140-187).</summary>
        private static void SendRawRoutedRpc(long msgId, long sender, long targetPeer, ZDOID targetZdo, int methodHash, ZPackage parameters)
        {
            var data = new ZRoutedRpc.RoutedRPCData
            {
                m_msgID = msgId,
                m_senderPeerID = sender,
                m_targetPeerID = targetPeer,
                m_targetZDO = targetZdo,
                m_methodHash = methodHash,
                m_parameters = parameters ?? new ZPackage(),
            };
            var pkg = new ZPackage();
            data.Serialize(pkg);
            ZNet.instance.GetServerPeer().m_rpc.Invoke("RoutedRPC", pkg);
        }

        private static string FormatZdoId(ZDOID id) =>
            id.UserID.ToString(CultureInfo.InvariantCulture) + ":" + id.ID.ToString(CultureInfo.InvariantCulture);

        private static bool TryParseZdoId(string text, out ZDOID id)
        {
            id = ZDOID.None;
            if (string.IsNullOrEmpty(text)) return false;
            int sep = text.IndexOf(':');
            if (sep <= 0) return false;
            if (!long.TryParse(text.Substring(0, sep), NumberStyles.Integer, CultureInfo.InvariantCulture, out long u)) return false;
            if (!uint.TryParse(text.Substring(sep + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint i)) return false;
            id = new ZDOID(u, i);
            return true;
        }

        private static long ServerPeer() => Observe.IsServer ? Peers.Local : ZNet.instance?.GetServerPeer()?.m_uid ?? 0L;

        private static string LocalSteamUserRaw()
        {
            var info = UserInfo.GetLocalUser();
            return UserInfoIdField?.GetValue(info)?.ToString() ?? "";
        }

        private sealed class Release : IDisposable
        {
            private Action undo;
            internal Release(Action undo) => this.undo = undo;
            public void Dispose()
            {
                var u = undo;
                undo = null;
                u?.Invoke();
            }
        }


        // ---------------------------------------------------------------- server side: state, watchers and query

        private static readonly Dictionary<string, RecordScope> s_serverScopes =
            new Dictionary<string, RecordScope>(StringComparer.Ordinal);
        private static Channel s_connChannel;
        private static PeerConnection s_lastConn;
        private static long s_lastConnPeer;
        private static ZRoutedRpc s_routedRpcRegisteredOn;
        private static bool s_allowRoutedKeyRpc;
        private static Action s_pendingSaveInjector;
        private static OfflineJob s_offlineJob;
        private static LargeWorldJob s_largeJob;
        private static Harmony s_measureHarmony;
        private static int s_measureVehicleWrites;
        private static readonly HashSet<ZDOID> s_measureVehicleIds = new HashSet<ZDOID>();
        private static bool s_measureStorageDirty;
        private static Harmony s_faultHarmony;
        private static bool s_faultSyncArmed;
        private static long s_faultSyncPeer;

        private sealed class OfflineJob
        {
            internal string ScopeName;
            internal long OldPeer;
            internal PeerConnection OldConn;
            internal long PlayerId;
            internal long UnboundPlayerId;
            internal Guid Grant2, Grant3, Grant4;
            internal bool Done;
            internal bool RanWhileOffline;
            internal string Error;
            internal RecordWrite SubjectResult, OldConnResult, UnboundResult;
            internal bool OldConnCallbackRan, UnboundCallbackRan;
            internal long RevisionAfter;
            internal byte[] BytesAfter;
        }

        private sealed class LargeWorldJob
        {
            internal string ScopeName;
            internal long OwnerPeer;
            internal int TargetObjects;
            internal int Stage; // 0 = objects, 1 = save bg, 2 = latches, 3 = records, 4 = done
            internal int ObjectsCreated;
            internal int LatchesCreated;
            internal int RecordsCreated;
            internal string Error;
            internal bool Done;
            internal long SamplePlayerId;
        }

        private static void Watch()
        {
            // Register our single routed RPC once per ZRoutedRpc instance (server ZRoutedRpc.cs:215).
            // Outside row 15 it does nothing because s_allowRoutedKeyRpc is false.
            var rpc = ZRoutedRpc.instance;
            if (rpc != null && !ReferenceEquals(rpc, s_routedRpcRegisteredOn) && Observe.IsServer)
            {
                s_routedRpcRegisteredOn = rpc;
                rpc.Register<string>(RoutedKeyRpc, OnRoutedSetKey);
            }

            TickOfflineJob();
            TickLargeWorldJob();
        }

        private static void OnRoutedSetKey(long sender, string key)
        {
            if (!s_allowRoutedKeyRpc || !Observe.IsServer || ZoneSystem.instance == null) return;
            ZoneSystem.instance.SetGlobalKey(key);
        }

        private static void TickOfflineJob()
        {
            var job = s_offlineJob;
            if (job == null || job.Done || !Observe.IsServer || ZNet.instance == null) return;
            // Wait until the server has dropped the peer from both ZNet and Peers.Ready (server ZNet.cs:1628-1653).
            if (ZNet.instance.GetPeer(job.OldPeer) != null || Peers.Ready.Contains(job.OldPeer)) return;
            try
            {
                if (!s_serverScopes.TryGetValue(job.ScopeName, out var scope))
                {
                    job.Error = $"scope '{job.ScopeName}' is not open on the server";
                    job.Done = true;
                    return;
                }
                job.RanWhileOffline = ZNet.instance.GetPeer(job.OldPeer) == null && !Peers.Ready.Contains(job.OldPeer);
                job.SubjectResult = scope.TryApply(RecordSubject.Character(job.PlayerId), job.Grant2, _ => new byte[] { 8 });
                job.OldConnResult = scope.TryApply(job.OldConn, job.Grant3, _ =>
                {
                    job.OldConnCallbackRan = true;
                    return new byte[] { 9 };
                });
                job.UnboundResult = scope.TryApply(RecordSubject.Character(job.UnboundPlayerId), job.Grant4, _ =>
                {
                    job.UnboundCallbackRan = true;
                    return new byte[] { 10 };
                });
                if (scope.TryRead(RecordSubject.Character(job.PlayerId), out var view))
                {
                    job.RevisionAfter = view.Revision;
                    job.BytesAfter = view.Bytes;
                }
            }
            catch (Exception e)
            {
                job.Error = $"{e.GetType().Name}: {e.Message}";
            }
            finally
            {
                job.Done = true;
            }
        }

        private static void TickLargeWorldJob()
        {
            var job = s_largeJob;
            if (job == null || job.Done || !Observe.IsServer || ZDOMan.instance == null || ZNet.instance == null) return;
            try
            {
                if (job.Stage == 0)
                {
                    // Spread ordinary persistent ZDOs across 400 sectors (100..119, 100..119), far from spawn and Storage.
                    int prefab = OrdinaryPiece.GetStableHashCode();
                    int budget = 25000;
                    while (budget-- > 0 && ZDOMan.instance.NrOfObjects() < job.TargetObjects)
                    {
                        int n = job.ObjectsCreated++;
                        int sx = 100 + (n % 20);
                        int sz = 100 + ((n / 20) % 20);
                        Vector3 pos = new Vector3(sx * 64f + (n % 17), 0f, sz * 64f + ((n / 17) % 17));
                        CreateServerZdo(pos, prefab, persistent: true);
                    }
                    if (ZDOMan.instance.NrOfObjects() >= job.TargetObjects) job.Stage = 1;
                    return;
                }
                if (job.Stage == 1)
                {
                    // Save the background objects once so their chunks are clean before measuring record saves.
                    ZNet.instance.Save(sync: true);
                    job.Stage = 2;
                    return;
                }
                if (!s_serverScopes.TryGetValue(job.ScopeName, out var scope))
                {
                    job.Error = $"scope '{job.ScopeName}' not open";
                    job.Done = true;
                    return;
                }
                if (job.Stage == 2)
                {
                    int budget = 512;
                    while (budget-- > 0 && job.LatchesCreated < 4096)
                    {
                        int i = job.LatchesCreated++;
                        var ans = scope.TryLatch("sc." + i.ToString(CultureInfo.InvariantCulture), 1L);
                        if (ans.State != LatchState.Latched)
                        {
                            job.Error = $"latch {i} returned {ans.State}";
                            job.Done = true;
                            return;
                        }
                    }
                    if (job.LatchesCreated >= 4096) job.Stage = 3;
                    return;
                }
                if (job.Stage == 3)
                {
                    var peer = ZNet.instance.GetPeer(job.OwnerPeer);
                    if (peer == null)
                    {
                        job.Error = "client peer disconnected while building records";
                        job.Done = true;
                        return;
                    }
                    // The server reads a client's player ID from its character (Player.SetPlayerID, Player.cs:745-751). Forge it in
                    // the server's copy only: with no revision change nothing syncs, and the finally restores it in this frame.
                    var character = peer.m_characterID;
                    if (character == ZDOID.None || ZDOMan.instance.GetZDO(character) == null)
                    {
                        job.Error = "the client's character is not on the server";
                        job.Done = true;
                        return;
                    }
                    long savedPlayerId = ZDOExtraData.GetLong(character, ZDOVars.s_playerID);
                    var payload16k = new byte[16384];
                    for (int b = 0; b < payload16k.Length; b++) payload16k[b] = (byte)(b * 31 + 7);
                    try
                    {
                        int budget = 8; // 8 records x 1024 grants per frame keeps the server heartbeat alive.
                        while (budget-- > 0 && job.RecordsCreated < 4096)
                        {
                            int idx = job.RecordsCreated++;
                            RecordSubject subject;
                            if (idx == 0)
                            {
                                subject = RecordSubject.World;
                            }
                            else
                            {
                                long synthPlayer = 8800000000000L + idx;
                                if (idx == 1) job.SamplePlayerId = synthPlayer;
                                ZDOExtraData.Set(character, ZDOVars.s_playerID, synthPlayer);
                                subject = RecordSubject.Character(synthPlayer);
                            }
                            for (int g = 0; g < 1024; g++)
                            {
                                byte[] data = g == 1023 ? payload16k : Array.Empty<byte>();
                                var gBytes = new byte[16];
                                BitConverter.GetBytes(idx + 1).CopyTo(gBytes, 0);
                                BitConverter.GetBytes(g + 1).CopyTo(gBytes, 4);
                                BitConverter.GetBytes(0x5A5A5A5A).CopyTo(gBytes, 8);
                                var w = scope.TryApply(subject, new Guid(gBytes), _ => data);
                                if (w != RecordWrite.Applied)
                                {
                                    job.Error = $"record {idx} grant {g} returned {w}";
                                    job.Done = true;
                                    return;
                                }
                            }
                        }
                    }
                    finally
                    {
                        ZDOExtraData.Set(character, ZDOVars.s_playerID, savedPlayerId);
                    }
                    if (job.RecordsCreated >= 4096)
                    {
                        job.Stage = 4;
                        job.Done = true;
                    }
                }
            }
            catch (Exception e)
            {
                job.Error = $"{e.GetType().Name}: {e.Message}";
                job.Done = true;
            }
        }

        private static void BeforePrepareSave()
        {
            var dirty = DirtyChunks();
            if (dirty != null && dirty.Length > 0)
            {
                var baseChunk = ZoneSystem.GetZonesChunk(new ZoneSystem.SectorIndex(StorageSector));
                for (byte size = 0; size <= ZoneSystem.c_MaxChunkSize; size++)
                {
                    var ci = ZoneSystem.ChunkIndexFromIndexAndSize(baseChunk, size);
                    if (dirty[0].Contains(ci)) s_measureStorageDirty = true;
                }
            }
        }

        private static void BeforeSetDirtySector(ZDO zdo)
        {
            if (zdo == null || zdo.GetPrefab() != VehicleHash) return;
            // One vehicle rewrite reaches SetDirtySector once per changed field plus Volund's own dirty call,
            // so the row counts distinct vehicles and reports the raw calls separately.
            s_measureVehicleWrites++;
            s_measureVehicleIds.Add(zdo.m_uid);
        }

        private static void FaultSyncPrefix(ZDOMan.ZDOPeer __0, ref List<ZDO> __1)
        {
            if (!s_faultSyncArmed || __0?.m_peer == null || __0.m_peer.m_uid != s_faultSyncPeer) return;
            s_faultSyncArmed = false;
            // Setting the candidate list to null triggers NullReferenceException inside Volund's FilterSync postfix,
            // which catches it, logs once, faults server-records, and throws AbortRecordSend caught by EndSend.
            __1 = null;
        }

        private static string Answer(long sender, string[] args, ServerAnswer a)
        {
            if (!Observe.IsServer) return "not running on a server";
            string verb = args.Length > 0 ? args[0] : "";
            try
            {
                switch (verb)
                {
                    case "status" when args.Length == 1: return QueryStatus(a);
                    case "open" when args.Length == 5: return QueryOpen(args[1], args[2] == "true", args[3], args[4], a);
                    case "close" when args.Length == 2: return QueryClose(args[1]);
                    case "apply" when args.Length == 5: return QueryApply(args[1], L(args[2]), Guid.Parse(args[3]), Convert.FromBase64String(args[4]), synthPeer: 0, a);
                    case "apply-synth" when args.Length == 5: return QueryApply(args[1], L(args[2]), Guid.Parse(args[3]), Convert.FromBase64String(args[4]), synthPeer: sender, a);
                    case "apply-conn" when args.Length == 4: return QueryApplyConn(args[1], Guid.Parse(args[2]), Convert.FromBase64String(args[3]), a);
                    case "read" when args.Length == 3: return QueryRead(args[1], L(args[2]), a);
                    case "rebind" when args.Length == 4: return QueryRebind(args[1], L(args[2]), args[3], a);
                    case "remove" when args.Length == 3: return QueryRemove(args[1], L(args[2]), a);
                    case "remove-and-reapply" when args.Length == 5:
                        return QueryRemoveAndReapply(args[1], L(args[2]), Guid.Parse(args[3]), Convert.FromBase64String(args[4]), a);
                    case "latch" when args.Length == 4: return QueryLatch(args[1], args[2], L(args[3]), a);
                    case "latch-bulk" when args.Length == 5: return QueryLatchBulk(args[1], args[2], (int)L(args[3]), L(args[4]), a);
                    case "save" when args.Length == 1:
                        ZNet.instance.Save(sync: true);
                        a.Put("saved", true);
                        return null;
                    case "save-measured" when args.Length == 1: return QuerySaveMeasured(a);
                    case "vehicles" when args.Length == 1: return QueryVehicles(a, null, null);
                    case "save-storage" when args.Length == 1: return QuerySaveStorage(a);
                    case "vehicles" when args.Length == 2: return QueryVehicles(a, args[1], null);
                    case "vehicles" when args.Length == 3: return QueryVehicles(a, args[1], L(args[2]));
                    case "peer-check" when args.Length == 1: return QueryPeerCheck(sender, a);
                    case "create-obj" when args.Length == 5: return QueryCreateObj(F(args[1]), F(args[2]), F(args[3]), args[4], a);
                    case "link-obj" when args.Length == 6: return QueryLinkObj(F(args[1]), F(args[2]), F(args[3]), args[4], args[5], a);
                    case "destroy-zdo" when args.Length == 2: return QueryDestroyZdo(args[1], a);
                    case "send-server-routes" when args.Length == 3: return QuerySendServerRoutes(sender, args[1], args[2], a);
                    case "sync-order" when args.Length == 1: return QuerySyncOrder(a);
                    case "chunk-inspect" when args.Length == 2: return QueryChunkInspect(args[1], a);
                    case "arm-inject" when args.Length == 5: return QueryArmInject(args[1], args[2], args[3], args[4], a);
                    case "open-conn-channel" when args.Length == 2: return QueryOpenConnChannel(args[1], a);
                    case "conn-seen" when args.Length == 1:
                        a.Put("peer", s_lastConnPeer).Put("valid", s_lastConnPeer != 0);
                        return null;
                    case "arm-offline" when args.Length == 7:
                        return QueryArmOffline(sender, args[1], L(args[2]), L(args[3]),
                            Guid.Parse(args[4]), Guid.Parse(args[5]), Guid.Parse(args[6]), a);
                    case "offline-result" when args.Length == 1: return QueryOfflineResult(a);
                    case "protect-key" when args.Length == 2: return QueryProtectKey(args[1], a);
                    case "key-op" when args.Length == 3: return QueryKeyOp(args[1], args[2], a);
                    case "log-since" when args.Length == 3: return QueryLogSince(L(args[1]), args[2], a);
                    case "load-log" when args.Length == 1: return QueryLoadLog(a);
                    case "build-large-start" when args.Length == 3: return QueryBuildLargeStart(sender, args[1], (int)L(args[2]), a);
                    case "build-large-poll" when args.Length == 1: return QueryBuildLargePoll(a);
                    case "fault-filter" when args.Length == 2: return QueryFaultFilter(sender, args[1], a);
                    case "cleanup-tagged" when args.Length == 2: return QueryCleanupTagged(args[1], a);
                    case "count-tagged" when args.Length == 2: return QueryCountTagged(args[1], a);
                }
            }
            catch (Exception e) { return $"{verb} threw {e.GetType().Name}: {e.Message}"; }
            return $"unknown volund-records verb '{verb}' ({args.Length} args)";
        }

        private static long L(string s) => long.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture);
        private static float F(string s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        private static string R(double v) => v.ToString("R", CultureInfo.InvariantCulture);

        private static string QueryStatus(ServerAnswer a)
        {
            var status = Api.GetStatus(ServiceNames.ServerRecords);
            var namedPrefabs = ZNetScene.instance != null ? (Dictionary<int, GameObject>)NamedPrefabsField.GetValue(ZNetScene.instance) : null;
            a.Put("usable", status.IsUsable)
                .Put("state", status.State.ToString())
                .Put("peerUsable", Api.GetStatus(ServiceNames.PeerChannel).IsUsable)
                .Put("clockUsable", Api.GetStatus(ServiceNames.WorldClock).IsUsable)
                .Put("worldUid", ZNet.instance != null ? ZNet.instance.GetWorldUID() : 0L)
                .Put("session", ZDOMan.GetSessionID())
                .Put("throwaway", HarnessMode.ThrowawayWorld)
                .Put("vehicles", VehiclesInStorage().Count)
                .Put("sector0", SectorList(0).Count)
                .Put("hasPrefab", namedPrefabs != null && namedPrefabs.ContainsKey(VehicleHash))
                .Put("nrOfObjects", ZDOMan.instance != null ? ZDOMan.instance.NrOfObjects() : 0)
                .Put("portalHash", ValheimGame.instance != null && ValheimGame.instance.PortalPrefabHash.Count > 0
                    ? ValheimGame.instance.PortalPrefabHash[0] : 0)
                .Put("logMark", s_log?.Mark() ?? 0L);
            return null;
        }

        private static string QueryOpen(string scopeName, bool worldPublic, string keysCsv, string prefixesCsv, ServerAnswer a)
        {
            if (s_serverScopes.TryGetValue(scopeName, out var existing))
            {
                a.Put("alreadyOpen", true).Put("ready", existing.Ready);
                return null;
            }
            var options = new RecordOptions
            {
                WorldRecordPublic = worldPublic,
                ClientLatchKeys = string.IsNullOrEmpty(keysCsv) ? Array.Empty<string>() : keysCsv.Split(','),
                ClientLatchPrefixes = string.IsNullOrEmpty(prefixesCsv) ? Array.Empty<string>() : prefixesCsv.Split(','),
            };
            var scope = ServerRecords.Register(ScopeSource(scopeName), options);
            s_serverScopes[scopeName] = scope;
            string hold = ServerFixtures.Hold("record scope " + scopeName, new Release(() =>
            {
                s_serverScopes.Remove(scopeName);
                scope.Dispose();
            }));
            a.Put("alreadyOpen", false).Put("hold", hold).Put("ready", scope.Ready);
            return null;
        }

        private static string QueryClose(string scopeName)
        {
            if (s_serverScopes.TryGetValue(scopeName, out var scope))
            {
                s_serverScopes.Remove(scopeName);
                scope.Dispose();
            }
            return null;
        }

        private static string QueryApply(string scopeName, long playerId, Guid grantId, byte[] bytes, long synthPeer, ServerAnswer a)
        {
            if (!s_serverScopes.TryGetValue(scopeName, out var scope)) return $"scope '{scopeName}' not open";
            var subject = playerId == 0 ? RecordSubject.World : RecordSubject.Character(playerId);
            // Forge the player ID on the asking client's character in the server's copy only (no revision change, so
            // nothing syncs), as the server reads it there (Player.SetPlayerID, Player.cs:745-751), and restore it at once.
            ZNetPeer peer = synthPeer != 0 ? ZNet.instance.GetPeer(synthPeer) : null;
            var character = peer?.m_characterID ?? ZDOID.None;
            bool forge = playerId != 0 && character != ZDOID.None && ZDOMan.instance.GetZDO(character) != null;
            if (synthPeer != 0 && playerId != 0 && !forge) return "the client's character is not on the server";
            long savedId = forge ? ZDOExtraData.GetLong(character, ZDOVars.s_playerID) : 0L;
            if (forge) ZDOExtraData.Set(character, ZDOVars.s_playerID, playerId);
            RecordWrite result;
            try
            {
                result = scope.TryApply(subject, grantId, _ => bytes);
            }
            finally
            {
                if (forge) ZDOExtraData.Set(character, ZDOVars.s_playerID, savedId);
            }
            bool found = scope.TryRead(subject, out var view);
            a.Put("result", result.ToString()).Put("found", found)
                .Put("rev", found ? view.Revision : 0L)
                .Put("bytes", found ? Convert.ToBase64String(view.Bytes) : "");
            return null;
        }

        private static string QueryApplyConn(string scopeName, Guid grantId, byte[] bytes, ServerAnswer a)
        {
            if (!s_serverScopes.TryGetValue(scopeName, out var scope)) return $"scope '{scopeName}' not open";
            bool ran = false;
            var result = scope.TryApply(s_lastConn, grantId, _ =>
            {
                ran = true;
                return bytes;
            });
            a.Put("result", result.ToString()).Put("ran", ran);
            return null;
        }

        private static string QueryRead(string scopeName, long playerId, ServerAnswer a)
        {
            if (!s_serverScopes.TryGetValue(scopeName, out var scope)) return $"scope '{scopeName}' not open";
            var subject = playerId == 0 ? RecordSubject.World : RecordSubject.Character(playerId);
            bool ready = scope.Ready;
            bool found = scope.TryRead(subject, out var view);
            a.Put("ready", ready)
                .Put("found", found)
                .Put("exists", found && view.Exists)
                .Put("rev", found ? view.Revision : 0L)
                .Put("bytes", found ? Convert.ToBase64String(view.Bytes) : "")
                .Put("worldUid", found ? view.WorldUid : 0L)
                .Put("session", found ? view.Session : 0L);
            return null;
        }

        // The store's keeper as the library places it: the record prefab, exactly at Storage, persistent, keeper scope.
        private static bool IsKeeper(ZDO z) => z.GetPrefab() == VehicleHash && z.Persistent && z.GetPosition() == Storage &&
            z.GetString(ScopeKey, "") == KeeperScope;

        // In one call, so nothing can change between them: a save, then every persistent object in the largest chunk that can
        // hold the storage sector (64 x 64 sectors, as the game may merge sparse chunks). Counting after the save sees what
        // the save itself saw, including anything a save-start handler added. Any occupant other than a correctly placed
        // keeper keeps that chunk from emptying.
        private static string QuerySaveStorage(ServerAnswer a)
        {
            ZNet.instance.Save(sync: true);
            int others = 0, keepers = 0;
            for (int y = 448; y < 512; y++)
                for (int x = 448; x < 512; x++)
                    foreach (var z in SectorList(y * 512 + x))
                        if (z != null && z.Persistent) { if (IsKeeper(z)) keepers++; else others++; }
            a.Put("others", others).Put("keepersAfter", keepers);
            return null;
        }

        private static string QueryRebind(string scopeName, long playerId, string platform, ServerAnswer a)
        {
            if (!s_serverScopes.TryGetValue(scopeName, out var scope)) return $"scope '{scopeName}' not open";
            a.Put("ok", scope.Rebind(playerId, platform));
            return null;
        }

        private static string QueryRemove(string scopeName, long playerId, ServerAnswer a)
        {
            if (!s_serverScopes.TryGetValue(scopeName, out var scope)) return $"scope '{scopeName}' not open";
            var subject = playerId == 0 ? RecordSubject.World : RecordSubject.Character(playerId);
            a.Put("removed", scope.Remove(subject));
            return null;
        }

        private static string QueryRemoveAndReapply(string scopeName, long playerId, Guid grantId, byte[] bytes, ServerAnswer a)
        {
            if (!s_serverScopes.TryGetValue(scopeName, out var scope)) return $"scope '{scopeName}' not open";
            var subject = playerId == 0 ? RecordSubject.World : RecordSubject.Character(playerId);
            bool removed = scope.Remove(subject);
            var applied = scope.TryApply(subject, grantId, _ => bytes);
            bool found = scope.TryRead(subject, out var view);
            a.Put("removed", removed).Put("result", applied.ToString())
                .Put("rev", found ? view.Revision : 0L)
                .Put("bytes", found ? Convert.ToBase64String(view.Bytes) : "");
            return null;
        }

        private static string QueryLatch(string scopeName, string key, long holder, ServerAnswer a)
        {
            if (!s_serverScopes.TryGetValue(scopeName, out var scope)) return $"scope '{scopeName}' not open";
            var ans = scope.TryLatch(key, holder);
            a.Put("state", ans.State.ToString()).Put("holder", ans.Holder).Put("remaining", ans.RemainingSeconds);
            return null;
        }

        private static string QueryLatchBulk(string scopeName, string prefix, int count, long holder, ServerAnswer a)
        {
            if (!s_serverScopes.TryGetValue(scopeName, out var scope)) return $"scope '{scopeName}' not open";
            int latched = 0, refused = 0;
            for (int i = 0; i < count; i++)
            {
                var ans = scope.TryLatch(prefix + i.ToString(CultureInfo.InvariantCulture), holder);
                if (ans.State == LatchState.Latched) latched++;
                else if (ans.State == LatchState.Refused) refused++;
            }
            a.Put("latched", latched).Put("refused", refused);
            return null;
        }

        private static string QuerySaveMeasured(ServerAnswer a)
        {
            // Wrap ZNet.WorldSaveStarted (public static Action, server ZNet.cs:165, 1691) to time Volund's save-start
            // handler directly, and observe PrepareSave + SetDirtySector with scoped patches removed in finally.
            var sw = new Stopwatch();
            var original = ZNet.WorldSaveStarted;
            s_measureVehicleWrites = 0;
            s_measureVehicleIds.Clear();
            s_measureStorageDirty = false;
            s_measureHarmony = new Harmony(ScenarioPlugin.Guid + ".records.measure");
            try
            {
                s_measureHarmony.Patch(PrepareSaveMethod,
                    prefix: new HarmonyMethod(typeof(ServerRecordsScenarios), nameof(BeforePrepareSave)));
                s_measureHarmony.Patch(SetDirtySectorMethod,
                    prefix: new HarmonyMethod(typeof(ServerRecordsScenarios), nameof(BeforeSetDirtySector)));
                ZNet.WorldSaveStarted = () =>
                {
                    sw.Restart();
                    original?.Invoke();
                    sw.Stop();
                };
                ZNet.instance.Save(sync: true);
            }
            finally
            {
                ZNet.WorldSaveStarted = original;
                s_measureHarmony.UnpatchSelf();
                s_measureHarmony = null;
            }
            long chunkBytes = GetRecordChunkFileSize();
            a.Put("ms", sw.Elapsed.TotalMilliseconds)
                .Put("writes", s_measureVehicleIds.Count)
                .Put("dirtyCalls", s_measureVehicleWrites)
                .Put("storageDirty", s_measureStorageDirty)
                .Put("chunkBytes", chunkBytes);
            return null;
        }

        private static long GetRecordChunkFileSize()
        {
            var mapping = ChunkMapping();
            var world = ZNet.World;
            if (mapping == null || world == null) return -1L;
            string dir = world.GetSaveDirectory(world.m_fileSource);
            var baseChunk = ZoneSystem.GetZonesChunk(new ZoneSystem.SectorIndex(StorageSector));
            for (byte size = 0; size <= ZoneSystem.c_MaxChunkSize; size++)
            {
                var ci = ZoneSystem.ChunkIndexFromIndexAndSize(baseChunk, size);
                string file = mapping.GetChunkFilename(ci);
                if (!string.IsNullOrEmpty(file) && File.Exists(dir + file))
                    return new FileInfo(dir + file).Length;
            }
            return 0L;
        }

        private static string QueryVehicles(ServerAnswer a, string scopeFilter, long? playerFilter)
        {
            var inStorage = VehiclesInStorage();
            var everyVehicle = ObjectsById().Values.Where(z => z != null && z.GetPrefab() == VehicleHash).ToList();
            var allVehicles = everyVehicle.Where(z => z.GetString(ScopeKey, "") != KeeperScope).ToList();
            var sec0 = SectorList(0);
            var sec0Ids = new HashSet<ZDOID>(sec0.Select(z => z.m_uid));
            bool Matches(ZDO z) =>
                (scopeFilter == null || z.GetString(ScopeKey, "") == scopeFilter) &&
                (!playerFilter.HasValue || (z.GetString(LatchKey, "") == "" && z.GetLong(PlayerKey, 0L) == playerFilter.Value));
            var filteredStorage = scopeFilter == null && !playerFilter.HasValue ? inStorage : inStorage.Where(Matches).ToList();
            var idsSource = scopeFilter == null && !playerFilter.HasValue ? allVehicles : allVehicles.Where(Matches).ToList();
            a.Put("storageCount", inStorage.Count)
                .Put("totalCount", allVehicles.Count)
                .Put("keeperCount", everyVehicle.Count(IsKeeper))
                .Put("sector0VehicleCount", sec0.Count(z => z != null && z.GetPrefab() == VehicleHash))
                .Put("ids", idsSource.Count <= 256 ? string.Join(",", idsSource.Select(z => FormatZdoId(z.m_uid))) : "");
            int limit = Math.Min(filteredStorage.Count, 40);
            for (int i = 0; i < limit; i++)
            {
                var z = filteredStorage[i];
                ZDOExtraData.GetData(z.m_uid, out var fl, out var v3, out var q, out var ints, out var longs, out var strs, out var bytes, out var conn);
                bool onlyFour = fl.Count == 0 && v3.Count == 0 && q.Count == 0 && ints.Count == 0 &&
                    longs.Count == 1 && strs.Count == 2 && bytes.Count == 1 &&
                    (conn == null || conn.m_type == ZDOExtraData.ConnectionType.None);
                var pos = z.GetPosition();
                a.Put("v" + i, string.Join("|", new[]
                {
                    FormatZdoId(z.m_uid),
                    z.GetString(ScopeKey, ""),
                    Observe.Text(z.GetLong(PlayerKey, 0L)),
                    z.GetString(LatchKey, ""),
                    R(pos.x), R(pos.y), R(pos.z),
                    z.Persistent ? "1" : "0",
                    IsOutsideZones(z) ? "1" : "0",
                    Observe.Text(z.GetOwner()),
                    Observe.Text((long)z.DataRevision),
                    onlyFour ? "1" : "0",
                    sec0Ids.Contains(z.m_uid) ? "1" : "0",
                    Convert.ToBase64String(z.GetByteArray(PayloadKey) ?? Array.Empty<byte>()),
                }));
            }
            return null;
        }

        private static string QueryPeerCheck(long sender, ServerAnswer a)
        {
            var netPeer = ZNet.instance.GetPeer(sender);
            if (netPeer == null) return $"peer {sender} not found";
            var zdoPeer = ZdoPeers().FirstOrDefault(p => p.m_peer != null && p.m_peer.m_uid == sender);
            var privateIds = new HashSet<ZDOID>(ObjectsById().Values.Where(z => z != null && z.GetPrefab() == VehicleHash).Select(z => z.m_uid));
            int leakedZdos = zdoPeer != null ? zdoPeer.m_zdos.Keys.Count(id => privateIds.Contains(id)) : -1;
            int leakedForce = zdoPeer != null ? zdoPeer.m_forceSend.Count(id => privateIds.Contains(id)) : -1;
            int leakedInvalid = zdoPeer != null ? zdoPeer.m_invalidSector.Count(id => privateIds.Contains(id)) : -1;
            var pos = netPeer.GetRefPos();
            bool known = Peers.TryIdentify(sender, out var who);
            a.Put("refX", pos.x).Put("refY", pos.y).Put("refZ", pos.z)
                .Put("leakedZdos", leakedZdos).Put("leakedForce", leakedForce).Put("leakedInvalid", leakedInvalid)
                .Put("known", known).Put("reportedPlayer", known ? who.ReportedPlayerId : 0L)
                .Put("backend", known ? who.Backend.ToString() : "")
                .Put("platform", known ? who.PlatformUser : "")
                .Put("reportedPlatform", known ? who.ReportedPlatformUser : "")
                .Put("ready", Peers.Ready.Contains(sender));
            return null;
        }

        private static string QueryCreateObj(float x, float y, float z, string tag, ServerAnswer a)
        {
            var zdo = CreateServerZdo(new Vector3(x, y, z), OrdinaryPiece.GetStableHashCode(), persistent: true, tag: tag);
            a.Put("id", FormatZdoId(zdo.m_uid));
            return null;
        }

        private static string QueryLinkObj(float x, float y, float z, string targetText, string tag, ServerAnswer a)
        {
            if (!TryParseZdoId(targetText, out var target)) return "invalid target ZDOID: " + targetText;
            var zdo = CreateServerZdo(new Vector3(x, y, z), OrdinaryPiece.GetStableHashCode(), persistent: true, tag: tag);
            // ZDO.SetConnection serializes m_target via ZDOExtraData.GetData (server ZDO.cs:410-420, 869-929).
            // Use Spawned rather than Portal so the portal chunk is not touched.
            zdo.SetConnection(ZDOExtraData.ConnectionType.Spawned, target);
            ZDOMan.instance.ForceSendZDO(zdo.m_uid);
            a.Put("id", FormatZdoId(zdo.m_uid));
            return null;
        }

        private static string QueryDestroyZdo(string idText, ServerAnswer a)
        {
            if (!TryParseZdoId(idText, out var id)) return "invalid ZDOID: " + idText;
            var zdo = ZDOMan.instance.GetZDO(id);
            a.Put("existed", zdo != null);
            if (zdo != null)
            {
                zdo.SetOwner(ZDOMan.GetSessionID());
                ZDOMan.instance.DestroyZDO(zdo);
            }
            return null;
        }

        private static string QuerySendServerRoutes(long sender, string privateText, string ordinaryText, ServerAnswer a)
        {
            if (!TryParseZdoId(privateText, out var privId) || !TryParseZdoId(ordinaryText, out var ordId))
                return "invalid ZDOID arguments";
            // 1. Direct server-originated DestroyZDO naming both privateId and ordinaryId: FilterLocalRoute zeroes privId.
            var destroyPkg = BuildDestroyPackage(new[] { privId, ordId });
            ZRoutedRpc.instance.InvokeRoutedRPC(sender, "DestroyZDO", destroyPkg);
            // 2. Server-originated routed call targeting privId (dropped) and ordId (delivered).
            ZRoutedRpc.instance.InvokeRoutedRPC(sender, privId, PingRpc, 101);
            ZRoutedRpc.instance.InvokeRoutedRPC(sender, ordId, PingRpc, 202);
            // 3. Server-originated RequestZDO naming privId (dropped) and ordId (delivered).
            ZRoutedRpc.instance.InvokeRoutedRPC(sender, "RequestZDO", privId);
            ZRoutedRpc.instance.InvokeRoutedRPC(sender, "RequestZDO", ordId);
            a.Put("sent", true);
            return null;
        }

        private static string QuerySyncOrder(ServerAnswer a)
        {
            var info = Harmony.GetPatchInfo(CreateSyncListMethod);
            var postfixes = info?.Postfixes?.OrderByDescending(p => p.priority).ThenBy(p => p.index).ToList()
                ?? new List<Patch>();
            // In Harmony, lower priority numbers run AFTER higher priority numbers (Priority.Last == 0 < Priority.Normal == 400).
            var volund = postfixes.FirstOrDefault(p => p.owner != null && p.owner.StartsWith(Api.PluginGuid, StringComparison.Ordinal));
            var others = postfixes.Where(p => p != volund).Select(p => $"{p.owner}({p.priority})").ToList();
            bool isLast = volund != null && postfixes.Count > 0 && ReferenceEquals(postfixes[postfixes.Count - 1], volund);
            a.Put("foundVolund", volund != null)
                .Put("volundPriority", volund != null ? volund.priority : -1)
                .Put("volundIsLast", isLast)
                .Put("postfixCount", postfixes.Count)
                .Put("others", string.Join(";", others));
            return null;
        }

        private static string QueryChunkInspect(string tag, ServerAnswer a)
        {
            var mapping = ChunkMapping();
            var world = ZNet.World;
            if (mapping == null || world == null) return "no chunk mapping or world";
            string dir = world.GetSaveDirectory(world.m_fileSource);
            int sec0Total = 0, sec0Matches = 0, portalTotal = 0, portalMatches = 0;

            for (byte size = 0; size <= ZoneSystem.c_MaxChunkSize; size++)
            {
                var ci = ZoneSystem.ChunkIndexFromIndexAndSize(ZoneSystem.ChunkZero, size);
                string file = mapping.GetChunkFilename(ci);
                if (!string.IsNullOrEmpty(file) && File.Exists(dir + file))
                {
                    InspectChunkFile(dir + file, world.m_fileSource, tag, out sec0Total, out sec0Matches);
                    break;
                }
            }
            string portalFile = mapping.GetChunkFilename(ZoneSystem.ChunkPortal);
            if (!string.IsNullOrEmpty(portalFile) && File.Exists(dir + portalFile))
                InspectChunkFile(dir + portalFile, world.m_fileSource, tag, out portalTotal, out portalMatches);

            a.Put("sector0Total", sec0Total).Put("sector0Matches", sec0Matches)
                .Put("portalTotal", portalTotal).Put("portalMatches", portalMatches);
            return null;
        }

        /// <summary>
        /// Reads a saved chunk file (server ZDOMan.cs:502-527) using temporary ZDOs without changing ZDOID.m_loadID
        /// or leaving entries in ZDOExtraData. Counts entries matching VehicleHash, Storage, or FixtureTag == tag.
        /// </summary>
        private static void InspectChunkFile(string path, FileHelpers.FileSource source, string tag, out int total, out int matches)
        {
            total = 0;
            matches = 0;
            uint savedLoadId = ZDOID.m_loadID;
            try
            {
                using var reader = SaveFileHelper.CreateZPackageForReading(path, source);
                var pkg = reader.Pkg;
                var worldVer = (global::Version.World)pkg.ReadShort();
                total = pkg.ReadInt();
                for (int i = 0; i < total; i++)
                {
                    var tmp = new ZDO();
                    tmp.Init();
                    try
                    {
                        tmp.Load(pkg, worldVer);
                        var pos = tmp.GetPosition();
                        bool inStorage = pos.x >= 16288f && pos.x < 16352f && pos.z >= 16288f && pos.z < 16352f;
                        bool matched = tmp.GetPrefab() == VehicleHash || inStorage ||
                            (!string.IsNullOrEmpty(tag) && tmp.GetString(FixtureTag, "") == tag);
                        if (matched) matches++;
                    }
                    finally
                    {
                        tmp.Reset();
                    }
                }
            }
            finally
            {
                ZDOID.m_loadID = savedLoadId;
            }
        }

        /// <summary>
        /// Arms a one-shot ZNet.WorldSaveStarted subscriber that runs AFTER Volund's RecordService.Save sweep and
        /// BEFORE ZDOMan.PrepareSave (server ZNet.cs:1691-1699), creating real persistent ZDOs as if saved with
        /// Volund's records disabled. Removes itself after firing once (or on fixture release).
        /// </summary>
        private static string QueryArmInject(string mode, string scopeName, string arg2, string arg3, ServerAnswer a)
        {
            ClearPendingInjector();
            string encoded = EncodedScope(ScopeSource(scopeName));
            Action injector = null;
            injector = () =>
            {
                ClearPendingInjector();
                InjectVehiclesForSave(mode, encoded, arg2, arg3);
            };
            s_pendingSaveInjector = injector;
            ZNet.WorldSaveStarted += injector;
            string hold = ServerFixtures.Hold("save-time vehicle injector (" + mode + ")", new Release(ClearPendingInjector));
            a.Put("hold", hold);
            return null;
        }

        private static void ClearPendingInjector()
        {
            if (s_pendingSaveInjector == null) return;
            ZNet.WorldSaveStarted -= s_pendingSaveInjector;
            s_pendingSaveInjector = null;
        }

        private static void InjectVehiclesForSave(string mode, string encodedScope, string arg2, string arg3)
        {
            void AddVehicle(Vector3 pos, string scope, long player, string latch, byte[] data)
            {
                var z = CreateServerZdo(pos, VehicleHash, persistent: true);
                if (scope != null) z.Set(ScopeKey, scope);
                if (player != 0) z.Set(PlayerKey, player);
                if (latch != null) z.Set(LatchKey, latch);
                if (data != null) z.Set(PayloadKey, data);
                ZDOMan.instance.SetDirtySector(z);
            }

            if (mode == "misplaced")
            {
                long player = L(arg2);
                byte[] blob = EncodeRecordBlob("76561198000000001", 1, new byte[] { 66 }, seed: 10);
                AddVehicle(MisplacedInStorage, encodedScope, player, "", blob);
            }
            else if (mode == "conflicts-fwd" || mode == "conflicts-rev")
            {
                long p1 = L(arg2), p2 = p1 + 1, p3 = p1 + 2, p4 = p1 + 3;
                string acct = string.IsNullOrEmpty(arg3) ? "76561198000000002" : arg3;
                var items = new List<(long Player, byte[] Data)>
                {
                    (p1, EncodeRecordBlob(acct, 2, new byte[] { 2 }, seed: 21)),
                    (p1, EncodeRecordBlob(acct, 3, new byte[] { 3 }, seed: 22)),
                    (p2, EncodeRecordBlob(acct, 4, new byte[] { 44 }, seed: 23)),
                    (p2, EncodeRecordBlob(acct, 4, new byte[] { 44 }, seed: 23)),
                    (p3, EncodeRecordBlob(acct, 5, new byte[] { 55 }, seed: 24)),
                    (p3, EncodeRecordBlob(acct, 5, new byte[] { 56 }, seed: 25)),
                    (p4, new byte[] { 255, 1, 2, 3 }), // undecodable (bad version byte 255)
                };
                if (mode == "conflicts-rev") items.Reverse();
                foreach (var it in items) AddVehicle(Storage, encodedScope, it.Player, "", it.Data);
            }
            else if (mode == "flood-full")
            {
                // 20,000 empty vehicles at Storage (no fields) + 20 vehicles with 60,000-byte undecodable payloads + 3 pairs of conflicting latches.
                for (int i = 0; i < 20000; i++) AddVehicle(Storage, null, 0, null, null);
                var bigBad = new byte[60000];
                bigBad[0] = 255; // undecodable version
                for (int i = 1; i < bigBad.Length; i++) bigBad[i] = (byte)((i * 17 + 3) & 0xFF);
                for (int i = 0; i < 20; i++)
                {
                    var copy = (byte[])bigBad.Clone();
                    copy[1] = (byte)i;
                    AddVehicle(Storage, encodedScope, 9000L + i, "", copy);
                }
                for (int i = 0; i < 3; i++)
                {
                    AddVehicle(Storage, encodedScope, 101L + i * 2, "k" + i, Array.Empty<byte>());
                    AddVehicle(Storage, encodedScope, 102L + i * 2, "k" + i, Array.Empty<byte>());
                }
            }
            else if (mode == "flood-20x60k")
            {
                var bigBad = new byte[60000];
                bigBad[0] = 255;
                for (int i = 1; i < bigBad.Length; i++) bigBad[i] = (byte)((i * 29 + 5) & 0xFF);
                for (int i = 0; i < 20; i++)
                {
                    var copy = (byte[])bigBad.Clone();
                    copy[1] = (byte)(i + 1);
                    AddVehicle(Storage, encodedScope, 9100L + i, "", copy);
                }
            }
        }

        private static string QueryOpenConnChannel(string name, ServerAnswer a)
        {
            s_connChannel?.Dispose();
            s_lastConn = default;
            s_lastConnPeer = 0;
            var ch = Channels.Open(ScopeSource(name), 64, msg =>
            {
                s_lastConn = msg.Connection;
                s_lastConnPeer = msg.Sender;
            });
            s_connChannel = ch;
            string hold = ServerFixtures.Hold("connection capture channel " + name, new Release(() =>
            {
                ch.Dispose();
                if (ReferenceEquals(s_connChannel, ch)) s_connChannel = null;
                s_lastConn = default;
                s_lastConnPeer = 0;
            }));
            a.Put("hold", hold);
            return null;
        }

        private static string QueryArmOffline(long sender, string scopeName, long playerId, long unboundPlayerId,
            Guid g2, Guid g3, Guid g4, ServerAnswer a)
        {
            if (s_lastConnPeer != sender) return "server has not captured this peer's PeerConnection yet";
            s_offlineJob = new OfflineJob
            {
                ScopeName = scopeName,
                OldPeer = sender,
                OldConn = s_lastConn,
                PlayerId = playerId,
                UnboundPlayerId = unboundPlayerId,
                Grant2 = g2,
                Grant3 = g3,
                Grant4 = g4,
            };
            a.Put("armed", true);
            return null;
        }

        private static string QueryOfflineResult(ServerAnswer a)
        {
            var job = s_offlineJob;
            if (job == null) return "no offline job";
            a.Put("done", job.Done)
                .Put("error", job.Error ?? "")
                .Put("ranWhileOffline", job.RanWhileOffline)
                .Put("subjectResult", job.SubjectResult.ToString())
                .Put("oldConnResult", job.OldConnResult.ToString())
                .Put("oldConnCallbackRan", job.OldConnCallbackRan)
                .Put("unboundResult", job.UnboundResult.ToString())
                .Put("unboundCallbackRan", job.UnboundCallbackRan)
                .Put("rev", job.RevisionAfter)
                .Put("bytes", job.BytesAfter != null ? Convert.ToBase64String(job.BytesAfter) : "");
            return null;
        }

        private static string QueryProtectKey(string prefix, ServerAnswer a)
        {
            var handle = WorldKeys.Protect(ScopeSource("wk-" + prefix), prefix);
            a.Put("hold", ServerFixtures.Hold("protected world key prefix " + prefix, handle));
            return null;
        }

        private static string QueryKeyOp(string op, string key, ServerAnswer a)
        {
            if (op == "set") { ZoneSystem.instance.SetGlobalKey(key); a.Put("ok", true); return null; }
            if (op == "remove") { ZoneSystem.instance.RemoveGlobalKey(key); a.Put("ok", true); return null; }
            if (op == "has") { a.Put("has", ZoneSystem.instance.GetGlobalKey(key)); return null; }
            if (op == "allow-routed")
            {
                bool on = key == "true";
                s_allowRoutedKeyRpc = on;
                if (on) a.Put("hold", ServerFixtures.Hold("routed key RPC gate", new Release(() => s_allowRoutedKeyRpc = false)));
                a.Put("ok", true);
                return null;
            }
            return "unknown key-op: " + op;
        }

        private static string QueryLogSince(long mark, string substr, ServerAnswer a)
        {
            var since = s_log?.Since(mark) ?? new List<(long, double, LogLevel, string, string)>();
            var matches = string.IsNullOrEmpty(substr)
                ? since
                : since.Where(e => e.Text.Contains(substr, StringComparison.Ordinal)).ToList();
            var unexpected = s_log?.UnexpectedSince(mark) ?? new List<string>();
            a.Put("matchCount", matches.Count)
                .Put("unexpectedCount", unexpected.Count)
                .Put("unexpected", string.Join(" | ", unexpected.Take(5)))
                .Put("first", matches.Count > 0 ? matches[0].Text : "")
                .Put("last", matches.Count > 0 ? matches[matches.Count - 1].Text : "");
            return null;
        }

        // A harness reply reaches the client as one network message, which the game's Steam transport caps at 524,288
        // bytes. A larger reply is never sent, everything queued behind it waits, and the client times out after 30 s.
        // The server-side counts above already cover long lines, so a long line comes back as its head and its length.
        private const int ReplyLineMax = 4096;
        private static string ReplyLine(string line) =>
            line.Length <= ReplyLineMax ? line : line.Substring(0, 256) + " ... (" + line.Length + " chars)";

        private static string QueryLoadLog(ServerAnswer a)
        {
            var (count, chars, nonAscii, sample) = s_log.SnapshotRecordLines();
            var setAsideLines = sample.Where(l => l.Contains("set-aside object ", StringComparison.Ordinal)).ToList();
            var copiesLines = sample.Where(l => l.Contains(" copies of ", StringComparison.Ordinal)).ToList();
            var cutLines = sample.Where(l => l.EndsWith("Cut at the per-load limit.", StringComparison.Ordinal)).ToList();
            int full60kCount = 0;
            foreach (var line in setAsideLines)
            {
                if (TryExtractSetAsideBytes(line, out var decoded) && decoded.Length == 60000) full60kCount++;
            }
            int cutDecodedLen = -1;
            if (cutLines.Count > 0 && TryExtractSetAsideBytes(cutLines[0], out var cutBytes)) cutDecodedLen = cutBytes.Length;

            a.Put("count", count)
                .Put("chars", chars)
                .Put("nonAscii", nonAscii)
                .Put("first", sample.Count > 0 ? ReplyLine(sample[0]) : "")
                .Put("last", sample.Count > 0 ? ReplyLine(sample[sample.Count - 1]) : "")
                .Put("setAsideCount", setAsideLines.Count)
                .Put("copiesCount", copiesLines.Count)
                .Put("cutCount", cutLines.Count)
                .Put("cutLine", cutLines.Count > 0 ? ReplyLine(cutLines[0]) : "")
                .Put("cutDecodedLen", cutDecodedLen)
                .Put("full60kCount", full60kCount)
                .Put("hasMisplaced", sample.Any(l => l.Contains("misplaced or not persistent", StringComparison.Ordinal)))
                .Put("copiesJoined", string.Join("\n", copiesLines.Select(ReplyLine)));
            for (int i = 0; i < Math.Min(setAsideLines.Count, 10); i++)
                a.Put("sa" + i, ReplyLine(setAsideLines[i]));
            return null;
        }

        private static bool TryExtractSetAsideBytes(string line, out byte[] bytes)
        {
            bytes = null;
            const string marker = ", base64 ";
            int start = line.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return false;
            start += marker.Length;
            int dot = line.IndexOf('.', start);
            if (dot < start) return false;
            string b64 = line.Substring(start, dot - start);
            try { bytes = Convert.FromBase64String(b64); return true; }
            catch (FormatException) { return false; }
        }

        private static string QueryBuildLargeStart(long sender, string scopeName, int targetObjects, ServerAnswer a)
        {
            if (!HarnessMode.ThrowawayWorld)
                return "refused: save-cost grows the world to 1,000,000 objects and requires --throwaway-world";
            s_largeJob = new LargeWorldJob { ScopeName = scopeName, OwnerPeer = sender, TargetObjects = targetObjects };
            a.Put("started", true);
            return null;
        }

        private static string QueryBuildLargePoll(ServerAnswer a)
        {
            var job = s_largeJob;
            if (job == null) return "no large-world build running";
            a.Put("done", job.Done)
                .Put("stage", job.Stage)
                .Put("error", job.Error ?? "")
                .Put("objects", ZDOMan.instance.NrOfObjects())
                .Put("latches", job.LatchesCreated)
                .Put("records", job.RecordsCreated)
                .Put("samplePlayer", job.SamplePlayerId);
            return null;
        }

        private static string QueryFaultFilter(long sender, string which, ServerAnswer a)
        {
            if (which == "sync")
            {
                s_faultHarmony?.UnpatchSelf();
                s_faultHarmony = new Harmony(ScenarioPlugin.Guid + ".records.fault");
                s_faultSyncPeer = sender;
                s_faultSyncArmed = true;
                s_faultHarmony.Patch(CreateSyncListMethod,
                    prefix: new HarmonyMethod(typeof(ServerRecordsScenarios), nameof(FaultSyncPrefix)) { priority = Priority.First });
                // Force a send so CreateSyncList + FilterSync + EndSend run promptly on the next sync tick.
                var anyVehicle = VehiclesInStorage().FirstOrDefault();
                if (anyVehicle != null) ZDOMan.instance.ForceSendZDO(sender, anyVehicle.m_uid);
                a.Put("hold", ServerFixtures.Hold("fault sync patch", new Release(() =>
                {
                    s_faultSyncArmed = false;
                    s_faultHarmony?.UnpatchSelf();
                    s_faultHarmony = null;
                })));
                return null;
            }
            if (which == "destroy")
            {
                var origList = DestroySendListField.GetValue(ZDOMan.instance);
                try
                {
                    // Setting m_destroySendList to null makes Volund's FilterDestroyed throw NullReferenceException,
                    // catch it, log once, fault server-records, and return false (skipping SendDestroyed).
                    DestroySendListField.SetValue(ZDOMan.instance, null);
                    SendDestroyedMethod.Invoke(ZDOMan.instance, null);
                }
                finally
                {
                    DestroySendListField.SetValue(ZDOMan.instance, origList);
                }
                a.Put("triggered", true);
                return null;
            }
            if (which == "route")
            {
                // Passing null RoutedRPCData on a server-local route makes Volund's FilterRoute/FilterLocalRoute throw,
                // catch it, log once, fault server-records, and return false (dropping the route).
                RouteRpcMethod.Invoke(ZRoutedRpc.instance, new object[] { null });
                a.Put("triggered", true);
                return null;
            }
            return "unknown filter fault target: " + which;
        }

        private static string QueryCleanupTagged(string tag, ServerAnswer a)
        {
            int removed = 0;
            var ids = ZDOExtraData.GetAllZDOIDsWithHash(ZDOExtraData.Type.String, FixtureTag.GetStableHashCode());
            foreach (var id in ids)
            {
                var z = ZDOMan.instance.GetZDO(id);
                if (z == null) continue;
                string v = z.GetString(FixtureTag, "");
                if (string.IsNullOrEmpty(v)) continue;
                if (tag != "all" && v != tag) continue;
                z.SetOwner(ZDOMan.GetSessionID());
                ZDOMan.instance.DestroyZDO(z);
                removed++;
            }
            a.Put("removed", removed);
            return null;
        }

        // Read only: the objects carrying this exact fixture tag. ZDO IDs are not kept across a reload, the tag is.
        private static string QueryCountTagged(string tag, ServerAnswer a)
        {
            int count = 0;
            foreach (var id in ZDOExtraData.GetAllZDOIDsWithHash(ZDOExtraData.Type.String, FixtureTag.GetStableHashCode()))
            {
                var z = ZDOMan.instance.GetZDO(id);
                if (z != null && z.GetString(FixtureTag, "") == tag) count++;
            }
            a.Put("count", count);
            return null;
        }

        private static IEnumerator RecoverLeftovers(List<string> actions, Action<string> fatal)
        {
            s_allowRoutedKeyRpc = false;
            ClearPendingInjector();
            if (!HarnessMode.ClientOfServer || !ServerLink.Connected) yield break;
            ServerReply reply = null;
            yield return s_query.Send(new[] { "cleanup-tagged", "all" }, r => reply = r);
            if (reply != null && reply.Error == null && reply.Values.TryGetValue("removed", out string n) && n != "0")
                actions.Add($"records: removed {n} tagged test fixture(s) left on the server");
        }


        // ---------------------------------------------------------------- client side: shared helpers

        private static IEnumerator Ask(TestContext ctx, Action<ServerReply> got, params string[] args) =>
            s_query.Ask(ctx, args, got, 30f);

        private static IEnumerator AskPoll(TestContext ctx, string[] args, Func<ServerReply, bool> ready,
            string what, Action<ServerReply> got, float timeoutSeconds = 15f)
        {
            float deadline = Time.realtimeSinceStartup + timeoutSeconds;
            do
            {
                ServerReply reply = null;
                yield return s_query.Ask(ctx, args, r => reply = r, 10f);
                if (reply == null) yield break;
                if (ready(reply))
                {
                    got(reply);
                    yield break;
                }
                yield return ctx.WaitRealtime(0.25f);
            } while (Time.realtimeSinceStartup < deadline);
            ctx.Fail(what + $" was not observed within {timeoutSeconds:0.#} s");
        }

        private static IEnumerator ReleaseAll(TestContext ctx, List<string> held)
        {
            for (int i = held.Count - 1; i >= 0; i--)
                if (!string.IsNullOrEmpty(held[i])) yield return ServerFixtures.Release(ctx, held[i]);
            held.Clear();
        }

        private static IEnumerator RestartServer(TestContext ctx)
        {
            Run.ExpectDisconnect();
            ServerLink.Reply restart = null;
            yield return ServerLink.Query("restart", Array.Empty<string>(), r => restart = r, 15f);
            if (restart?.Ok != true)
            {
                ctx.Fail("server restart was refused: " + (restart?.Error ?? "no reply"));
                yield break;
            }
            string problem = null;
            yield return AutoLoader.RejoinAfterLoss(e => problem = e, 180f);
            if (problem != null)
            {
                ctx.Fail("rejoin after server restart failed: " + problem);
                yield break;
            }
            yield return Waits.Until(ctx, () => Peers.Ready.Count > 0, 15f, "restarted server is peer-ready");
        }

        private static IEnumerator RejoinServer(TestContext ctx)
        {
            string problem = null;
            yield return AutoLoader.Rejoin(e => problem = e);
            if (problem != null)
            {
                ctx.Fail("rejoin failed: " + problem);
                yield break;
            }
            yield return Waits.Until(ctx, () => Peers.Ready.Count > 0, 15f, "rejoined server is peer-ready");
        }

        /// <summary>
        /// Single-player host reload of the harness's local test world (BodyHoldScenarios.ReloadHost pattern;
        /// Game.cs:355-422, World.cs:184-206, FejdStartup.cs:1733-1738, 2945-2953). When <paramref name="saveOnLogout"/>
        /// is false, calls Game.Shutdown(false) + SystemResourceManager.FastLoadScene directly because Game.Logout
        /// overwrites its save parameter with EnoughDiskSpaceAvailable (Game.cs:360).
        /// </summary>
        private static IEnumerator ReloadLocalHost(TestContext ctx, bool saveOnLogout)
        {
            var oldNet = ZNet.instance;
            var world = ZNet.World;
            long uid = oldNet.GetWorldUID();
            ctx.Assert(world != null && world.m_name == HarnessMode.WorldName &&
                world.m_fileSource == FileHelpers.FileSource.Local &&
                ValheimGame.instance.GetPlayerProfile().GetFilename() == HarnessMode.CharacterName,
                "reload acts only on the harness's local test world and character");
            if (ctx.Failed) yield break;

            string worldName = world.m_name;
            Run.ExpectDisconnect();
            if (saveOnLogout)
            {
                oldNet.Save(sync: true);
                ValheimGame.instance.Logout();
            }
            else
            {
                // Game.ContinueLogout(save: false, shouldExit: true, changeToStartScene: true) calls Shutdown(false)
                // and FastLoadScene(m_startScene) without referencing SceneReference directly (Game.cs:372-390).
                GameContinueLogoutMethod.Invoke(ValheimGame.instance, new object[] { false, true, true });
            }

            yield return Waits.Until(ctx,
                () => !ValheimGame.instance && FejdStartup.instance && PlatformInitializer.SaveDataInitialized,
                60f, "returned to main menu");
            if (ctx.Failed) yield break;
            yield return ctx.WaitFrames(30);

            SaveSystem.InvalidateCache(SaveDataType.World);
            if (!SaveSystem.TryGetSaveByName(worldName, SaveDataType.World, out var save) || save.IsDeleted)
            {
                ctx.Fail($"local test world '{worldName}' could not be found after logout");
                yield break;
            }
            var reloaded = World.LoadWorld(save);
            ctx.Assert(reloaded != null && reloaded.m_uid == uid && reloaded.m_fileSource == FileHelpers.FileSource.Local,
                "reload resolved the same local test world");
            if (ctx.Failed) yield break;

            var menu = FejdStartup.instance;
            ValheimGame.SetProfile(HarnessMode.CharacterName, FileHelpers.FileSource.Local);
            ZNet.SetServer(server: true, openServer: false, publicServer: false, reloaded.m_name, "", reloaded);
            ZNet.ResetServerHost();
            var startup = Traverse.Create(menu);
            startup.Field("m_world").SetValue(reloaded);
            startup.Field("m_startingWorld").SetValue(true);
            startup.Method("TransitionToMainScene").GetValue();

            yield return Waits.Until(ctx,
                () => ZNet.instance && ZNet.instance != oldNet && Player.m_localPlayer &&
                    !Player.m_localPlayer.IsTeleporting() && ZoneSystem.instance,
                90f, "reloaded local test world in a new host session");
            if (ctx.Failed) yield break;
            ctx.SetTimeOfDay(0.375f);
            SpawnSystem.m_nospawn = true;
            ctx.AssertEqual(ZNet.instance.GetWorldUID(), uid, "world UID unchanged after local reload");
        }

        private static void CheckLocalLogsClean(TestContext ctx, long mark, bool allowVehicleMissing = false)
        {
            var issues = s_log.UnexpectedSince(mark, allowVehicleMissing);
            ctx.AssertEqual(issues.Count, 0, "no local Volund exception or missing vehicle prefab: " + string.Join(" | ", issues));
        }

        private static IEnumerator CheckServerLogsClean(TestContext ctx, long serverMark)
        {
            if (!ServerLink.Connected) yield break;
            ServerReply r = null;
            yield return Ask(ctx, x => r = x, "log-since", Observe.Text(serverMark), "");
            if (r == null) yield break;
            ctx.AssertEqual(r.Long("unexpectedCount"), 0L,
                "no server Volund exception or missing vehicle prefab: " + r.Text("unexpected"));
        }

        private static IEnumerator RequestOwnAsync(TestContext ctx, RecordScope scope, Action<RecordView?, int> got)
        {
            bool answered = false;
            RecordView? result = null;
            int frame = -1;
            scope.RequestOwn(v => { result = v; frame = Time.frameCount; answered = true; });
            yield return Waits.Until(ctx, () => answered, 10f, "RequestOwn answered");
            got(result, frame);
        }

        private static IEnumerator RequestWorldAsync(TestContext ctx, RecordScope scope, Action<RecordView?> got)
        {
            bool answered = false;
            RecordView? result = null;
            scope.RequestWorld(v => { result = v; answered = true; });
            yield return Waits.Until(ctx, () => answered, 10f, "RequestWorld answered");
            got(result);
        }

        private static IEnumerator RequestLatchAsync(TestContext ctx, RecordScope scope, string key, float ttl, Action<LatchAnswer> got)
        {
            bool answered = false;
            LatchAnswer ans = default;
            scope.RequestLatch(key, ttl, a => { ans = a; answered = true; });
            yield return Waits.Until(ctx, () => answered, 10f, $"RequestLatch('{key}', {ttl}) answered");
            got(ans);
        }

        private static IEnumerator CommitLatchAsync(TestContext ctx, RecordScope scope, string key, Action<LatchAnswer> got)
        {
            bool answered = false;
            LatchAnswer ans = default;
            scope.CommitLatch(key, a => { ans = a; answered = true; });
            yield return Waits.Until(ctx, () => answered, 10f, $"CommitLatch('{key}') answered");
            got(ans);
        }

        private static IEnumerator ReleaseLatchAsync(TestContext ctx, RecordScope scope, string key, Action<LatchAnswer> got)
        {
            bool answered = false;
            LatchAnswer ans = default;
            scope.ReleaseLatch(key, a => { ans = a; answered = true; });
            yield return Waits.Until(ctx, () => answered, 10f, $"ReleaseLatch('{key}') answered");
            got(ans);
        }

        private static IEnumerator OpenBoth(TestContext ctx, Scope scope, List<string> held, string scopeName,
            Action<RecordScope> gotClient, bool worldPublic = false, string keysCsv = "", string prefixesCsv = "")
        {
            ServerReply r = null;
            yield return Ask(ctx, x => r = x, "open", scopeName, worldPublic ? "true" : "false", keysCsv, prefixesCsv);
            if (r == null) yield break;
            if (r.Has("hold")) held.Add(r.Text("hold"));
            ctx.AssertEqual(r.Bool("ready"), true, $"server scope '{scopeName}' is ready");
            var clientScope = scope.Add("client scope " + scopeName, ServerRecords.Register(ScopeSource(scopeName), new RecordOptions
            {
                WorldRecordPublic = worldPublic,
                ClientLatchKeys = string.IsNullOrEmpty(keysCsv) ? Array.Empty<string>() : keysCsv.Split(','),
                ClientLatchPrefixes = string.IsNullOrEmpty(prefixesCsv) ? Array.Empty<string>() : prefixesCsv.Split(','),
            }));
            gotClient(clientScope);
        }

        // ---- Client scoped Harmony observers (installed only during one scenario, removed by Scope.Undo)

        private static Vector3? s_spoofRefPos;
        private static bool BeforeSendServerSyncPlayerData(ZNet __instance, ZNetPeer peer)
        {
            if (!s_spoofRefPos.HasValue || peer == null || peer.m_rpc == null) return true;
            // Send the exact same wire format as ZNet.SendServerSyncPlayerData (ZNet.cs:1581-1593) with the reported position.
            var pkg = new ZPackage();
            pkg.Write(s_spoofRefPos.Value);
            pkg.Write((bool)NetPublicRefPosField.GetValue(__instance));
            var map = (Dictionary<string, string>)NetSyncedPlayerDataField.GetValue(__instance);
            pkg.Write(map.Count);
            foreach (var kv in map)
            {
                pkg.Write(kv.Key);
                pkg.Write(kv.Value);
            }
            peer.m_rpc.Invoke("ServerSyncedPlayerData", pkg);
            return false;
        }

        private static List<ZDOID> s_seenZdoDataIds;
        private static void BeforeClientRpcZdoData(ZPackage pkg)
        {
            if (s_seenZdoDataIds == null || pkg == null) return;
            // Read from a copy so the game's RPC_ZDOData sees the original ZPackage untouched (ZDOMan.cs:1111-1175).
            var copy = new ZPackage(pkg.GetArray());
            int inv = copy.ReadInt();
            for (int i = 0; i < inv; i++) copy.ReadZDOID();
            var inner = new ZPackage();
            while (true)
            {
                var id = copy.ReadZDOID();
                if (id.IsNone()) break;
                s_seenZdoDataIds.Add(id);
                copy.ReadUShort();
                copy.ReadUInt();
                copy.ReadLong();
                copy.ReadVector3();
                copy.ReadPackage(ref inner);
            }
        }

        private static Dictionary<long, byte[]> s_oracleIntercepted;
        private static List<(int MethodHash, ZDOID Target, byte[] Params)> s_serverRoutedSeen;
        private static bool BeforeClientRpcRoutedRpc(ZPackage pkg)
        {
            if ((s_oracleIntercepted == null && s_serverRoutedSeen == null) || pkg == null) return true;
            var copy = new ZPackage(pkg.GetArray());
            var data = new ZRoutedRpc.RoutedRPCData();
            data.Deserialize(copy);
            byte[] paramBytes = data.m_parameters?.GetArray() ?? Array.Empty<byte>();
            if (s_oracleIntercepted != null && s_oracleIntercepted.ContainsKey(data.m_msgID))
            {
                s_oracleIntercepted[data.m_msgID] = paramBytes;
                // Do not execute the echoed self-targeted DestroyZDO on our own client objects.
                return false;
            }
            if (s_serverRoutedSeen != null)
                s_serverRoutedSeen.Add((data.m_methodHash, data.m_targetZDO, paramBytes));
            return true;
        }

        // ---------------------------------------------------------------- 1. records.local

        private static IEnumerator RecordsLocal(TestContext ctx)
        {
            long logMark = s_log.Mark();
            ctx.Assert(Api.GetStatus(ServiceNames.ServerRecords).IsUsable, "server-records usable before first write");
            if (ctx.Failed) yield break;

            long playerId = Player.m_localPlayer.GetPlayerID();
            var subject = RecordSubject.Character(playerId);
            string scopeName = "local-" + RunToken();
            var source = ScopeSource(scopeName);
            int vehiclesBefore = VehiclesInStorage().Count;

            using (var scope = Scope.Open(ctx))
            {
                var rec = scope.Add("local record scope", ServerRecords.Register(source));
                ctx.Assert(rec.Ready, "local scope is ready");

                var g1 = Guid.NewGuid();
                ctx.AssertEqual(rec.TryApply(subject, g1, _ => new byte[] { 7 }), RecordWrite.Applied, "first grant returns Applied");
                ctx.Assert(rec.TryRead(subject, out var view), "TryRead finds the record");
                ctx.Assert(BytesEqual(view.Bytes, new byte[] { 7 }), "TryRead bytes equal { 7 }");
                ctx.AssertEqual(view.Revision, 1L, "TryRead revision is 1");

                // RequestOwn must answer on a later frame than the call.
                int callFrame = Time.frameCount;
                bool answeredSync = false;
                RecordView? own = null;
                int answerFrame = -1;
                rec.RequestOwn(v => { own = v; answerFrame = Time.frameCount; answeredSync = true; });
                ctx.Assert(!answeredSync, "RequestOwn does not answer synchronously inside the call");
                yield return Waits.Until(ctx, () => answeredSync, 5f, "RequestOwn answers");
                ctx.Assert(answerFrame > callFrame, $"RequestOwn answered on a later frame ({answerFrame} > {callFrame})");
                ctx.Assert(own.HasValue, "RequestOwn returned a view");
                if (own.HasValue)
                {
                    ctx.Assert(BytesEqual(own.Value.Bytes, new byte[] { 7 }), "RequestOwn bytes equal { 7 }");
                    ctx.AssertEqual(own.Value.Revision, 1L, "RequestOwn revision is 1");
                    ctx.AssertEqual(own.Value.WorldUid, ZNet.instance.GetWorldUID(), "RequestOwn WorldUid matches ZNet.GetWorldUID()");
                }
            }

            // Save, logout to menu and reload the same world.
            yield return ReloadLocalHost(ctx, saveOnLogout: true);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                var rec = scope.Add("reloaded local record scope", ServerRecords.Register(source));
                yield return Waits.Until(ctx, () => rec.Ready, 10f, "reloaded scope is ready");
                ctx.Assert(rec.TryRead(subject, out var view), "TryRead finds the record after reload");
                ctx.Assert(BytesEqual(view.Bytes, new byte[] { 7 }), "reloaded bytes equal { 7 }");
                ctx.AssertEqual(view.Revision, 1L, "reloaded revision is 1");

                // Sector (255,255): vehicle count equals rows + latches (delta == 1); each persistent, at Storage, owned by session.
                var vehicles = VehiclesInStorage();
                ctx.AssertEqual(vehicles.Count, vehiclesBefore + 1, "vehicle count in sector (255,255) increased by 1 (rows + latches)");
                string encScope = EncodedScope(source);
                int mine = vehicles.Count(v => v.GetString(ScopeKey, "") == encScope);
                ctx.AssertEqual(mine, 1, "exactly 1 vehicle in sector (255,255) for this scope");
                long session = ZDOMan.GetSessionID();
                foreach (var v in vehicles)
                {
                    ctx.Assert(v.Persistent, "every vehicle in sector (255,255) is persistent");
                    ctx.AssertEqual(v.GetPosition(), Storage, "every vehicle is positioned exactly at Storage");
                    ctx.AssertEqual(v.GetOwner(), session, "every vehicle is owned by ZDOMan.GetSessionID() after reload");
                }

                // Steam host binding: saved binding equals Steam ID without the Steam_ prefix.
                string rawUser = LocalSteamUserRaw();
                ctx.Assert(rawUser.StartsWith("Steam_", StringComparison.Ordinal),
                    $"local host user '{rawUser}' is a Steam host with Steam_ prefix");
                if (rawUser.StartsWith("Steam_", StringComparison.Ordinal))
                {
                    string bareId = rawUser.Substring(6);
                    ctx.AssertEqual(rec.TryApply(subject, Guid.NewGuid(), _ => new byte[] { 8 }), RecordWrite.Applied,
                        "second subject grant succeeds against saved bare Steam ID binding");
                    ctx.Assert(rec.Rebind(playerId, "Steam_" + bareId), "Rebind to Steam_<id> returns true");
                    ctx.AssertEqual(rec.TryApply(subject, Guid.NewGuid(), _ => new byte[] { 9 }), RecordWrite.Refused,
                        "grant after Rebind to Steam_<id> returns Refused");
                }

                // Cleanup so vl_testworld stays clean.
                rec.Remove(subject);
                ZNet.instance.Save(sync: true);
            }

            CheckLocalLogsClean(ctx, logMark);
        }

        // ---------------------------------------------------------------- 2. records.local.no-save

        private static IEnumerator RecordsLocalNoSave(TestContext ctx)
        {
            long logMark = s_log.Mark();
            long playerId = Player.m_localPlayer.GetPlayerID();
            var subject = RecordSubject.Character(playerId);
            string scopeName = "nosave-" + RunToken();
            var source = ScopeSource(scopeName);
            string pieceMarker = "nosave-piece-" + RunToken();

            using (var scope = Scope.Open(ctx))
            {
                var rec = scope.Add("nosave scope", ServerRecords.Register(source));
                ctx.AssertEqual(rec.TryApply(subject, Guid.NewGuid(), _ => new byte[] { 1 }), RecordWrite.Applied, "rev 1 applied");
                ZNet.instance.Save(sync: true);

                // Grant revision 2 and place an ordinary piece AFTER the last save.
                ctx.AssertEqual(rec.TryApply(subject, Guid.NewGuid(), _ => new byte[] { 2 }), RecordWrite.Applied, "rev 2 applied");
                ctx.Assert(rec.TryRead(subject, out var v2) && v2.Revision == 2, "rev 2 readable in memory before unsaved quit");

                var pieceGo = ctx.SpawnPrefab(OrdinaryPiece, ctx.PointNearHome(5f, 45f));
                if (pieceGo == null) { ctx.Fail("could not spawn ordinary piece " + OrdinaryPiece); yield break; }
                var pieceView = pieceGo.GetComponent<ZNetView>();
                ctx.Assert(pieceView != null && pieceView.IsValid(), "placed piece has a valid ZNetView");
                if (pieceView == null || !pieceView.IsValid()) yield break;
                var pieceZdo = pieceView.GetZDO();
                pieceZdo.Persistent = true;
                pieceZdo.Set(FixtureTag, pieceMarker);
                ZDOMan.instance.SetDirtySector(pieceZdo);
            }

            // Quit to menu WITHOUT saving, then reload.
            yield return ReloadLocalHost(ctx, saveOnLogout: false);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                var rec = scope.Add("reloaded nosave scope", ServerRecords.Register(source));
                yield return Waits.Until(ctx, () => rec.Ready, 10f, "reloaded scope is ready");
                ctx.Assert(rec.TryRead(subject, out var view), "rev 1 still present after unsaved reload");
                ctx.AssertEqual(view.Revision, 1L, "TryRead returns revision 1 after unsaved quit");
                ctx.Assert(BytesEqual(view.Bytes, new byte[] { 1 }), "TryRead returns revision 1 bytes");

                var left = ZDOExtraData.GetAllZDOIDsWithHash(ZDOExtraData.Type.String, FixtureTag.GetStableHashCode())
                    .Select(id => ZDOMan.instance.GetZDO(id))
                    .Where(z => z != null && z.GetString(FixtureTag, "") == pieceMarker)
                    .ToList();
                ctx.AssertEqual(left.Count, 0, "ordinary piece placed after the last save is absent after reload");

                rec.Remove(subject);
                ZNet.instance.Save(sync: true);
            }

            CheckLocalLogsClean(ctx, logMark);
        }

        // ---------------------------------------------------------------- 3. records.local.host-connection

        private static IEnumerator RecordsLocalHostConnection(TestContext ctx)
        {
            long logMark = s_log.Mark();
            long playerId = Player.m_localPlayer.GetPlayerID();
            var subject = RecordSubject.Character(playerId);
            string token = RunToken();
            var eventId = Guid.NewGuid();

            using (var scope = Scope.Open(ctx))
            {
                var rec = scope.Add("host-conn record scope", ServerRecords.Register(ScopeSource("hostconn-" + token)));
                RecordWrite? handlerResult = null;
                var ch = scope.Add("host-conn channel", Channels.Open(ScopeSource("hostconn-ch-" + token), 32, msg =>
                {
                    if (msg.Payload != null && msg.Payload.Length == 16)
                        handlerResult = rec.TryApply(msg.Connection, new Guid(msg.Payload), _ => new byte[] { 11 });
                }));

                var sent = ch.ToServer(eventId.ToByteArray());
                ctx.Assert(sent == SendResult.Sent || sent == SendResult.Queued, $"host loopback send accepted ({sent})");
                yield return Waits.Until(ctx, () => handlerResult.HasValue, 5f, "host channel handler received 16-byte event ID");
                ctx.AssertEqual(handlerResult, RecordWrite.Applied, "TryApply(message.Connection, id, ...) returns Applied");
                ctx.Assert(rec.TryRead(subject, out var view) && view.Revision == 1 && BytesEqual(view.Bytes, new byte[] { 11 }),
                    "host character record has revision 1 and expected bytes");

                bool defaultCbRan = false;
                ctx.AssertEqual(rec.TryApply(default(PeerConnection), Guid.NewGuid(), _ => { defaultCbRan = true; return new byte[] { 12 }; }),
                    RecordWrite.Refused, "TryApply(default(PeerConnection), ...) returns Refused");
                ctx.Assert(!defaultCbRan, "default(PeerConnection) callback does not run");

                bool dupCbRan = false;
                ctx.AssertEqual(rec.TryApply(subject, eventId, _ => { dupCbRan = true; return new byte[] { 13 }; }),
                    RecordWrite.AlreadyApplied, "TryApply(RecordSubject.Character(localPlayerId), sameId, ...) returns AlreadyApplied");
                ctx.Assert(!dupCbRan, "AlreadyApplied callback does not run");

                rec.Remove(subject);
            }

            CheckLocalLogsClean(ctx, logMark);
        }

        // ---------------------------------------------------------------- 4. latch.local

        private static IEnumerator LatchLocal(TestContext ctx)
        {
            long logMark = s_log.Mark();
            long id = Player.m_localPlayer.GetPlayerID();
            long other = id + 1001L;
            // Committed latches have no removal API; a unique per-run scope avoids colliding across runs and leaves
            // one small vehicle in the local test world.
            var source = ScopeSource("latch-local-" + RunToken());

            using (var scope = Scope.Open(ctx))
            {
                var rec = scope.Add("local latch scope", ServerRecords.Register(source));
                var first = rec.TryLatch("k", id);
                ctx.AssertEqual(first.State, LatchState.Latched, "first TryLatch('k', id) returns Latched");
                ctx.AssertEqual(first.Holder, id, "first latch holder is id");

                var second = rec.TryLatch("k", other);
                ctx.AssertEqual(second.State, LatchState.AlreadyLatched, "second TryLatch('k', other) returns AlreadyLatched");
                ctx.AssertEqual(second.Holder, id, "second latch reports original holder id");
            }

            yield return ReloadLocalHost(ctx, saveOnLogout: true);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                var rec = scope.Add("reloaded local latch scope", ServerRecords.Register(source));
                yield return Waits.Until(ctx, () => rec.Ready, 10f, "reloaded latch scope is ready");
                var after = rec.TryLatch("k", other);
                ctx.AssertEqual(after.State, LatchState.AlreadyLatched, "after reload TryLatch('k', other) returns AlreadyLatched");
                ctx.AssertEqual(after.Holder, id, "after reload holder is still id");
            }

            CheckLocalLogsClean(ctx, logMark);
        }


        // ---------------------------------------------------------------- 5. server.records.exclusion (explicit)

        private static IEnumerator ServerExclusion(TestContext ctx)
        {
            if (!HarnessMode.ClientOfServer) { ctx.Skip("needs a dedicated server"); yield break; }
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "excl-" + token;
            string tag = "excl-tag-" + token;
            long playerId = Player.m_localPlayer.GetPlayerID();

            ServerReply st = null;
            yield return Ask(ctx, r => st = r, "status");
            if (st == null) yield break;
            long serverMark = st.Long("logMark") ?? 0L;
            long initialVehicles = st.Long("vehicles") ?? -1L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope clientScope = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => clientScope = s);
                if (clientScope == null) yield break;

                // Pass A: run once with exactly one record and no latch (Live with one private ID).
                ctx.AssertEqual(initialVehicles, 0L,
                    "world starts with 0 existing vehicles so the 1-private-ID pass runs with exactly 1 record and 0 latches (use a fresh throwaway world)");
                ServerReply applied = null;
                yield return Ask(ctx, r => applied = r, "apply", scopeName, Observe.Text(playerId),
                    Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 5 }));
                ctx.AssertEqual(applied?.Text("result"), "Applied", "Pass A: record created");
                yield return Ask(ctx, _ => { }, "save");

                ServerReply vehA = null;
                yield return Ask(ctx, r => vehA = r, "vehicles");
                if (initialVehicles == 0L) ctx.AssertEqual(vehA?.Long("totalCount"), 1L, "Pass A: exactly 1 private vehicle exists");
                yield return RunRefPosSweep(ctx, scope, "Pass A (1 record, 0 latches)", ZDOID.None);

                // Pass B: add 1 latch + control object next to start + control object adjacent to Storage + link to private ID.
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("state"), "Latched", "Pass B: latch created"),
                    "latch", scopeName, "k", Observe.Text(playerId));
                yield return Ask(ctx, _ => { }, "save");
                yield return VerifyExclusionPass(ctx, scope, tag, "before restart");

                // Check Harmony CreateSyncList postfix ordering on the server.
                ServerReply order = null;
                yield return Ask(ctx, r => order = r, "sync-order");
                if (order != null)
                {
                    ctx.AssertEqual(order.Bool("foundVolund"), true, "Volund CreateSyncList postfix is installed");
                    ctx.AssertEqual(order.Long("volundPriority"), (long)Priority.Last, "Volund CreateSyncList postfix has Priority.Last");
                    ctx.AssertEqual(order.Bool("volundIsLast"), true,
                        $"Volund CreateSyncList postfix runs last (others: '{order.Text("others")}')");
                }

                yield return ReleaseAll(ctx, held);
            }

            // Repeat everything after a server restart.
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            ServerReply stAfter = null;
            yield return Ask(ctx, r => stAfter = r, "status");
            long serverMarkAfter = stAfter?.Long("logMark") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope clientScope = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => clientScope = s);
                if (clientScope != null)
                {
                    yield return VerifyExclusionPass(ctx, scope, tag + "-r", "after restart");
                    yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(playerId));
                    yield return Ask(ctx, _ => { }, "cleanup-tagged", "all");
                    yield return Ask(ctx, _ => { }, "save");
                }
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, serverMarkAfter);
            CheckLocalLogsClean(ctx, localMark);

            if (!HarnessMode.Pack)
                ctx.Fail("supported mod set is not installed (HarnessMode.Pack is false); CreateSyncList postfix ordering against third-party mods that add candidates is unchecked");
        }

        private static IEnumerator VerifyExclusionPass(TestContext ctx, Scope scope, string tag, string label)
        {
            ServerReply veh = null;
            yield return Ask(ctx, r => veh = r, "vehicles");
            if (veh == null) yield break;
            var ids = (veh.Text("ids") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            ctx.Assert(ids.Length >= 2, $"{label}: server has at least 2 private vehicles (record + latch)");
            if (ids.Length == 0) yield break;
            string privId = ids[0];

            // Control object in a zone next to the client's start (one 64 m zone east of home).
            Vector3 startAdj = ctx.HomePosition + new Vector3(64f, 0f, 0f);
            ServerReply c1 = null, c2 = null, lp = null, lc = null;
            yield return Ask(ctx, r => c1 = r, "create-obj", R(startAdj.x), R(startAdj.y), R(startAdj.z), tag);
            yield return Ask(ctx, r => c2 = r, "create-obj", R(NearStorage.x), R(NearStorage.y), R(NearStorage.z), tag);
            if (c1 == null || c2 == null || !TryParseZdoId(c1.Text("id"), out var ctrlStartId) || !TryParseZdoId(c2.Text("id"), out var ctrlStorageId))
                yield break;

            // Ordinary object near client with a connection to a private ID, plus a positive control linked to ctrlStartId.
            Vector3 nearHome = ctx.HomePosition + new Vector3(4f, 0f, 0f);
            yield return Ask(ctx, r => lp = r, "link-obj", R(nearHome.x), R(nearHome.y), R(nearHome.z), privId, tag);
            yield return Ask(ctx, r => lc = r, "link-obj", R(nearHome.x + 2f), R(nearHome.y), R(nearHome.z), c1.Text("id"), tag);
            if (lp == null || lc == null || !TryParseZdoId(lp.Text("id"), out var linkedPrivId) || !TryParseZdoId(lc.Text("id"), out var linkedCtrlId))
                yield break;

            yield return Waits.Until(ctx, () => ZDOMan.instance.GetZDO(ctrlStartId) != null, 10f,
                $"{label}: control object near start replicates to client");
            yield return Waits.Until(ctx, () => ZDOMan.instance.GetZDO(linkedCtrlId) != null && ZDOMan.instance.GetZDO(linkedPrivId) != null, 10f,
                $"{label}: linked ordinary objects replicate to client");

            var ctrlLinkZdo = ZDOMan.instance.GetZDO(linkedCtrlId);
            var privLinkZdo = ZDOMan.instance.GetZDO(linkedPrivId);
            if (ctrlLinkZdo != null)
                ctx.AssertEqual(ctrlLinkZdo.GetConnectionZDOID(ZDOExtraData.ConnectionType.Spawned), ctrlStartId,
                    $"{label}: positive control link target arrives intact");
            if (privLinkZdo != null)
                ctx.AssertEqual(privLinkZdo.GetConnectionZDOID(ZDOExtraData.ConnectionType.Spawned), ZDOID.None,
                    $"{label}: ordinary object connection to private ID arrives as ZDOID.None");

            yield return RunRefPosSweep(ctx, scope, label, ctrlStorageId);
            yield return Ask(ctx, _ => { }, "cleanup-tagged", tag);
        }

        private static IEnumerator RunRefPosSweep(TestContext ctx, Scope scope, string label, ZDOID nearStorageControlId)
        {
            var harmony = new Harmony(ScenarioPlugin.Guid + ".records.refpos");
            scope.Undo("remove refPos report patch (" + label + ")", () =>
            {
                s_spoofRefPos = null;
                harmony.UnpatchSelf();
                var sp = ZNet.instance?.GetServerPeer();
                if (sp != null) SendServerSyncPlayerDataMethod.Invoke(ZNet.instance, new object[] { sp });
            });
            harmony.Patch(SendServerSyncPlayerDataMethod,
                prefix: new HarmonyMethod(typeof(ServerRecordsScenarios), nameof(BeforeSendServerSyncPlayerData)));

            var steps = new[]
            {
                ("Storage #1", Storage),
                ("FarOutside (1000000,0,1000000)", FarOutside),
                ("Storage #2", Storage),
            };
            foreach (var (stepName, pos) in steps)
            {
                s_spoofRefPos = pos;
                var sp = ZNet.instance.GetServerPeer();
                if (sp != null) SendServerSyncPlayerDataMethod.Invoke(ZNet.instance, new object[] { sp });

                yield return AskPoll(ctx, new[] { "peer-check" },
                    r => Math.Abs((r.Double("refX") ?? double.NaN) - pos.x) < 1.0 &&
                         Math.Abs((r.Double("refZ") ?? double.NaN) - pos.z) < 1.0,
                    $"{label} {stepName}: server sees client-reported refPos {pos}", _ => { }, 10f);
                yield return ctx.WaitRealtime(6f);

                // Client ZDOMan checks: 0 vehicles and 0 objects with volund.records.scope.
                var clientZdos = ObjectsById().Values.ToList();
                int clientVehicles = clientZdos.Count(z => z != null && z.GetPrefab() == VehicleHash);
                int clientScoped = clientZdos.Count(z => z != null && !string.IsNullOrEmpty(z.GetString(ScopeKey, "")));
                ctx.AssertEqual(clientVehicles, 0, $"{label} {stepName}: client ZDOMan holds 0 vehicles");
                ctx.AssertEqual(clientScoped, 0, $"{label} {stepName}: client ZDOMan holds 0 objects with {ScopeKey}");

                // Server ZDOPeer checks: m_zdos, m_forceSend, m_invalidSector hold no private ID.
                ServerReply pc = null;
                yield return Ask(ctx, r => pc = r, "peer-check");
                if (pc != null)
                {
                    ctx.AssertEqual(pc.Long("leakedZdos"), 0L, $"{label} {stepName}: server peer m_zdos holds 0 private IDs");
                    ctx.AssertEqual(pc.Long("leakedForce"), 0L, $"{label} {stepName}: server peer m_forceSend holds 0 private IDs");
                    ctx.AssertEqual(pc.Long("leakedInvalid"), 0L, $"{label} {stepName}: server peer m_invalidSector holds 0 private IDs");
                }
                if (pos == Storage && !nearStorageControlId.IsNone())
                {
                    ctx.Assert(ZDOMan.instance.GetZDO(nearStorageControlId) != null,
                        $"{label} {stepName}: adjacent ordinary object near Storage replicated while reporting Storage");
                }
            }

            s_spoofRefPos = null;
            harmony.UnpatchSelf();
            var serverPeer = ZNet.instance.GetServerPeer();
            if (serverPeer != null) SendServerSyncPlayerDataMethod.Invoke(ZNet.instance, new object[] { serverPeer });
        }

        // ---------------------------------------------------------------- 6. server.records.request

        private static IEnumerator ServerRequest(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "req-" + token;
            string tag = "req-tag-" + token;
            long playerId = Player.m_localPlayer.GetPlayerID();

            ServerReply st = null;
            yield return Ask(ctx, r => st = r, "status");
            if (st == null) yield break;
            long serverMark = st.Long("logMark") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope clientScope = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => clientScope = s);
                if (clientScope == null) yield break;

                yield return Ask(ctx, _ => { }, "apply", scopeName, Observe.Text(playerId),
                    Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 15 }));
                yield return Ask(ctx, _ => { }, "latch", scopeName, "k", Observe.Text(playerId));
                yield return Ask(ctx, _ => { }, "save");

                // Control ordinary object outside active area so RequestZDO demonstrably brings it via ZDOData.
                Vector3 farCtrl = new Vector3(12000f, 0f, 12000f);
                ServerReply ctrl = null, veh = null;
                yield return Ask(ctx, r => ctrl = r, "create-obj", R(farCtrl.x), R(farCtrl.y), R(farCtrl.z), tag);
                yield return Ask(ctx, r => veh = r, "vehicles");
                if (ctrl == null || veh == null || !TryParseZdoId(ctrl.Text("id"), out var ctrlId)) yield break;

                var privateIds = new List<ZDOID>();
                foreach (string s in (veh.Text("ids") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    if (TryParseZdoId(s, out var id)) privateIds.Add(id);
                ctx.Assert(privateIds.Count >= 2, $"server handed client {privateIds.Count} private IDs (>= 2)");
                var privateSet = new HashSet<ZDOID>(privateIds);

                // Observe every incoming ZDOData entry on the client.
                var harmony = new Harmony(ScenarioPlugin.Guid + ".records.request");
                s_seenZdoDataIds = new List<ZDOID>();
                scope.Undo("remove client ZDOData observer", () =>
                {
                    harmony.UnpatchSelf();
                    s_seenZdoDataIds = null;
                });
                harmony.Patch(RpcZdoDataMethod,
                    prefix: new HarmonyMethod(typeof(ServerRecordsScenarios), nameof(BeforeClientRpcZdoData)));

                foreach (var id in privateIds) ZDOMan.instance.RequestZDO(id);
                ZDOMan.instance.RequestZDO(ctrlId);

                yield return Waits.Until(ctx, () => s_seenZdoDataIds.Contains(ctrlId), 6f,
                    "positive control: RequestZDO for ordinary distant object arrives in ZDOData");
                yield return Waits.Never(ctx, () => s_seenZdoDataIds.Any(id => privateSet.Contains(id)), 6f,
                    "no ZDOData entry arrives for any private ID within 6 s");
                foreach (var id in privateIds)
                    ctx.Assert(ZDOMan.instance.GetZDO(id) == null, $"client ZDOMan does not hold private ID {id}");

                yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(playerId));
                yield return Ask(ctx, _ => { }, "cleanup-tagged", tag);
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, serverMark);
            CheckLocalLogsClean(ctx, localMark);
        }

        // ---------------------------------------------------------------- 7. server.records.tamper

        private static IEnumerator ServerTamper(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "tamper-" + token;
            string encScope = EncodedScope(ScopeSource(scopeName));
            string sentinelTag = "tamper-sentinel-" + token;
            long playerA = Player.m_localPlayer.GetPlayerID();
            long playerB = 7200000000001L, playerC = 7200000000002L, playerD = 7200000000003L;
            byte[] bytesA = { 10, 11 }, bytesB = { 20, 21 }, bytesC = { 30, 31 }, bytesD = { 40, 41 };

            ServerReply st = null;
            yield return Ask(ctx, r => st = r, "status");
            if (st == null) yield break;
            long serverMark = st.Long("logMark") ?? 0L;
            long serverSession = st.Long("session") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope clientScope = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => clientScope = s);
                if (clientScope == null) yield break;

                yield return Ask(ctx, _ => { }, "apply", scopeName, Observe.Text(playerA), Guid.NewGuid().ToString("D"), Convert.ToBase64String(bytesA));
                yield return Ask(ctx, _ => { }, "apply-synth", scopeName, Observe.Text(playerB), Guid.NewGuid().ToString("D"), Convert.ToBase64String(bytesB));
                yield return Ask(ctx, _ => { }, "apply-synth", scopeName, Observe.Text(playerC), Guid.NewGuid().ToString("D"), Convert.ToBase64String(bytesC));
                yield return Ask(ctx, _ => { }, "apply-synth", scopeName, Observe.Text(playerD), Guid.NewGuid().ToString("D"), Convert.ToBase64String(bytesD));
                yield return Ask(ctx, _ => { }, "save");

                ServerReply veh0 = null;
                yield return Ask(ctx, r => veh0 = r, "vehicles", encScope);
                if (veh0 == null) yield break;
                var map0 = ParseVehicles(veh0, encScope);
                ctx.Assert(map0.ContainsKey(playerA) && map0.ContainsKey(playerB) && map0.ContainsKey(playerC) && map0.ContainsKey(playerD),
                    "all 4 record vehicles A, B, C, D exist in Storage before tamper");
                if (ctx.Failed) yield break;

                var vA = map0[playerA];
                var vB = map0[playerB];
                var vC = map0[playerC];
                var vD = map0[playerD];
                long dRevBefore = vD.DataRev;

                // Client sends: DestroyZDO for A; higher-revision ZDOData (other pos/owner/payload + foreign field) for B;
                // invalid-sector list naming C; plus a sentinel ordinary ZDO to prove server receipt.
                long serverPeer = ServerPeer();
                ZRoutedRpc.instance.InvokeRoutedRPC(serverPeer, "DestroyZDO", BuildDestroyPackage(new[] { vA.Id }));

                var forgedBBody = SerializeForgedZdo(vB.Id, VehicleHash, persistent: true, id =>
                {
                    ZDOExtraData.Set(id, ScopeKey.GetStableHashCode(), encScope);
                    ZDOExtraData.Set(id, PlayerKey.GetStableHashCode(), playerB);
                    ZDOExtraData.Set(id, LatchKey.GetStableHashCode(), "");
                    ZDOExtraData.Set(id, PayloadKey.GetStableHashCode(), new byte[] { 99, 99, 99 });
                    ZDOExtraData.Set(id, "forged_extra".GetStableHashCode(), 777);
                });
                var sentinelId = new ZDOID(ZNet.GetUID(), 0xEE000001u);
                var sentinelBody = SerializeForgedZdo(sentinelId, OrdinaryPiece.GetStableHashCode(), persistent: false, id =>
                {
                    ZDOExtraData.Set(id, FixtureTag.GetStableHashCode(), sentinelTag);
                });
                var zdoPkg = BuildZdoDataPacket(
                    new[] { vC.Id },
                    new[]
                    {
                        (vB.Id, (ushort)10, (uint)(vB.DataRev + 100), ZNet.GetUID(), new Vector3(100f, 0f, 100f), forgedBBody),
                        (sentinelId, (ushort)1, 1u, ZNet.GetUID(), new Vector3(200f, 0f, 200f), sentinelBody),
                    });
                ZNet.instance.GetServerPeer().m_rpc.Invoke("ZDOData", zdoPkg);

                // Wait until server processed the destroy for A and the ZDOData packet (sentinel present or A absent).
                yield return AskPoll(ctx, new[] { "vehicles", encScope }, r =>
                {
                    var cur = ParseVehicles(r, encScope);
                    return !cur.ContainsKey(playerA);
                }, "server received client DestroyZDO for A", _ => { }, 10f);
                yield return ctx.WaitRealtime(0.5f);

                // At once: TryRead for A, B, C, D returns original bytes and revisions; D keeps DataRevision.
                yield return AssertServerRead(ctx, scopeName, playerA, 1L, bytesA, "at once A");
                yield return AssertServerRead(ctx, scopeName, playerB, 1L, bytesB, "at once B");
                yield return AssertServerRead(ctx, scopeName, playerC, 1L, bytesC, "at once C");
                yield return AssertServerRead(ctx, scopeName, playerD, 1L, bytesD, "at once D");
                ServerReply vehPreSave = null;
                yield return Ask(ctx, r => vehPreSave = r, "vehicles", encScope);
                if (vehPreSave != null)
                {
                    var pre = ParseVehicles(vehPreSave, encScope);
                    ctx.Assert(pre.TryGetValue(playerD, out var dPre) && dPre.DataRev == dRevBefore,
                        "before save, untouched record D keeps its DataRevision");
                }

                // Save: repairs A, B, C; leaves D untouched.
                yield return Ask(ctx, _ => { }, "save");
                ServerReply vehPost = null;
                yield return Ask(ctx, r => vehPost = r, "vehicles", encScope);
                if (vehPost != null)
                {
                    ctx.AssertEqual(vehPost.Long("sector0VehicleCount"), 0L, "after save, no vehicle is in sector 0");
                    var counts = CountVehiclesPerPlayer(vehPost, encScope);
                    var post = ParseVehicles(vehPost, encScope);
                    foreach (var (p, name, expectedBytes) in new[] { (playerA, "A", bytesA), (playerB, "B", bytesB), (playerC, "C", bytesC), (playerD, "D", bytesD) })
                    {
                        ctx.AssertEqual(counts.TryGetValue(p, out int c) ? c : 0, 1, $"after save, {name} exists exactly once in Storage");
                        if (!post.TryGetValue(p, out var info)) continue;
                        ctx.AssertEqual(info.Pos, Storage, $"after save, {name} is at Storage");
                        ctx.Assert(info.Persistent && !info.Outside && !info.InSector0, $"after save, {name} is persistent and not in sector 0");
                        ctx.AssertEqual(info.Owner, serverSession, $"after save, {name} is owned by the server");
                        ctx.Assert(info.OnlyFourFields, $"after save, {name} has only the four record fields");
                        ctx.Assert(info.PayloadBlob.Length > expectedBytes.Length &&
                            info.PayloadBlob.Skip(info.PayloadBlob.Length - expectedBytes.Length).SequenceEqual(expectedBytes),
                            $"after save, {name}'s stored payload ends with the memory bytes");
                    }
                    if (post.TryGetValue(playerD, out var dPost))
                        ctx.AssertEqual(dPost.DataRev, dRevBefore, "after save, untouched record D still keeps its DataRevision");
                }

                // A second unchanged save proves D's chunk is not in m_dirtyChunks when nothing in that chunk changed.
                ServerReply m2 = null;
                yield return Ask(ctx, r => m2 = r, "save-measured");
                if (m2 != null)
                {
                    ctx.AssertEqual(m2.Long("writes"), 0L, "unchanged save writes 0 vehicles");
                    ctx.AssertEqual(m2.Bool("storageDirty"), false, "unchanged save does not put Storage chunk in dirty list");
                }
                ServerReply vehPost2 = null;
                yield return Ask(ctx, r => vehPost2 = r, "vehicles", encScope);
                if (vehPost2 != null && ParseVehicles(vehPost2, encScope).TryGetValue(playerD, out var dPost2))
                    ctx.AssertEqual(dPost2.DataRev, dRevBefore, "after second unchanged save, D still keeps its DataRevision");

                yield return Ask(ctx, _ => { }, "cleanup-tagged", sentinelTag);
                yield return ReleaseAll(ctx, held);
            }

            // After a restart: TryRead returns the same bytes and revisions.
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope clientScope = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => clientScope = s);
                if (clientScope != null)
                {
                    yield return AssertServerRead(ctx, scopeName, playerA, 1L, bytesA, "after restart A");
                    yield return AssertServerRead(ctx, scopeName, playerB, 1L, bytesB, "after restart B");
                    yield return AssertServerRead(ctx, scopeName, playerC, 1L, bytesC, "after restart C");
                    yield return AssertServerRead(ctx, scopeName, playerD, 1L, bytesD, "after restart D");
                    foreach (long p in new[] { playerA, playerB, playerC, playerD })
                        yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(p));
                    yield return Ask(ctx, _ => { }, "save");
                }
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, 0L);
            CheckLocalLogsClean(ctx, localMark);
        }

        private sealed class VehicleInfo
        {
            internal ZDOID Id;
            internal string Scope;
            internal long Player;
            internal string Latch;
            internal Vector3 Pos;
            internal bool Persistent, Outside, OnlyFourFields, InSector0;
            internal long Owner, DataRev;
            internal byte[] PayloadBlob;
        }

        private static List<VehicleInfo> ParseAllVehicles(ServerReply reply)
        {
            var list = new List<VehicleInfo>();
            for (int i = 0; i < 40; i++)
            {
                if (!reply.Has("v" + i)) break;
                var parts = reply.Text("v" + i).Split('|');
                if (parts.Length < 14 || !TryParseZdoId(parts[0], out var id)) continue;
                list.Add(new VehicleInfo
                {
                    Id = id,
                    Scope = parts[1],
                    Player = L(parts[2]),
                    Latch = parts[3],
                    Pos = new Vector3(F(parts[4]), F(parts[5]), F(parts[6])),
                    Persistent = parts[7] == "1",
                    Outside = parts[8] == "1",
                    Owner = L(parts[9]),
                    DataRev = L(parts[10]),
                    OnlyFourFields = parts[11] == "1",
                    InSector0 = parts[12] == "1",
                    PayloadBlob = Convert.FromBase64String(parts[13]),
                });
            }
            return list;
        }

        private static Dictionary<long, VehicleInfo> ParseVehicles(ServerReply reply, string encodedScope)
        {
            var map = new Dictionary<long, VehicleInfo>();
            foreach (var v in ParseAllVehicles(reply))
                if (v.Scope == encodedScope && v.Latch == "") map[v.Player] = v;
            return map;
        }

        private static Dictionary<long, int> CountVehiclesPerPlayer(ServerReply reply, string encodedScope)
        {
            var map = new Dictionary<long, int>();
            foreach (var v in ParseAllVehicles(reply))
                if (v.Scope == encodedScope && v.Latch == "")
                    map[v.Player] = (map.TryGetValue(v.Player, out int c) ? c : 0) + 1;
            return map;
        }

        private static IEnumerator AssertServerRead(TestContext ctx, string scopeName, long playerId, long expectedRev, byte[] expectedBytes, string label)
        {
            ServerReply r = null;
            yield return Ask(ctx, x => r = x, "read", scopeName, Observe.Text(playerId));
            if (r == null) yield break;
            ctx.AssertEqual(r.Bool("found"), true, $"{label}: TryRead found");
            ctx.AssertEqual(r.Long("rev"), expectedRev, $"{label}: revision");
            ctx.Assert(BytesEqual(Convert.FromBase64String(r.Text("bytes") ?? ""), expectedBytes), $"{label}: bytes match");
        }

        // ---------------------------------------------------------------- 8. server.records.forged-vehicle (explicit)

        private static IEnumerator ServerForgedVehicle(TestContext ctx)
        {
            if (!HarnessMode.ClientOfServer) { ctx.Skip("needs a dedicated server"); yield break; }
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "forge-" + token;
            string encScope = EncodedScope(ScopeSource(scopeName));
            string otherScopeName = "forge-other-" + token;
            string conflictScopeName = "forge-conf-" + token;
            string forgeTag = "forge-tag-" + token;
            long playerId = Player.m_localPlayer.GetPlayerID();
            long serverHolder = 7300000000001L;

            ServerReply pc0 = null, st0 = null;
            yield return Ask(ctx, r => pc0 = r, "peer-check");
            yield return Ask(ctx, r => st0 = r, "status");
            if (pc0 == null || st0 == null) yield break;
            string account = !string.IsNullOrEmpty(pc0.Text("platform")) ? pc0.Text("platform") : pc0.Text("reportedPlatform");
            int portalHash = (int)(st0.Long("portalHash") ?? 0L);

            // ---- Sub-test 1: forged vehicle at Storage (rev 500) + invalid-sector -> sector 0; save & restart.
            var forged1 = new ZDOID(ZNet.GetUID(), 0xDD000001u);
            var blob500 = EncodeRecordBlob(account, 500L, new byte[] { 99, 88, 77 }, seed: 500);
            var body1 = SerializeForgedZdo(forged1, VehicleHash, persistent: true, id =>
            {
                ZDOExtraData.Set(id, ScopeKey.GetStableHashCode(), encScope);
                ZDOExtraData.Set(id, PlayerKey.GetStableHashCode(), playerId);
                ZDOExtraData.Set(id, LatchKey.GetStableHashCode(), "");
                ZDOExtraData.Set(id, PayloadKey.GetStableHashCode(), blob500);
            });
            ZNet.instance.GetServerPeer().m_rpc.Invoke("ZDOData",
                BuildZdoDataPacket(null, new[] { (forged1, (ushort)1, 500u, ZNet.GetUID(), Storage, body1) }));
            ZNet.instance.GetServerPeer().m_rpc.Invoke("ZDOData", BuildZdoDataPacket(new[] { forged1 }, null));

            yield return AskPoll(ctx, new[] { "vehicles" }, r => (r.Long("sector0VehicleCount") ?? 0L) >= 1L,
                "forged vehicle listed in server sector 0 before save", _ => { }, 10f);
            yield return Ask(ctx, _ => { }, "save");
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                ServerReply st1 = null, rd1 = null, ll1 = null;
                yield return Ask(ctx, r => st1 = r, "status");
                yield return Ask(ctx, r => rd1 = r, "read", scopeName, Observe.Text(playerId));
                yield return Ask(ctx, r => ll1 = r, "load-log");
                ctx.AssertEqual(st1?.Bool("usable"), true, "sub-test 1: server-records usable after restart");
                ctx.AssertEqual(rd1?.Bool("found"), false, "sub-test 1: forged vehicle not read");
                ctx.Assert(!(ll1?.Text("first") ?? "").Contains("set aside"), "sub-test 1: no 'set aside' line in load log");

                // ---- Sub-test 2: forged latch at Storage; save & restart; TryLatch returns Latched for server's holder.
                var forgedLatch = new ZDOID(ZNet.GetUID(), 0xDD000002u);
                var latchBody = SerializeForgedZdo(forgedLatch, VehicleHash, persistent: true, id =>
                {
                    ZDOExtraData.Set(id, ScopeKey.GetStableHashCode(), encScope);
                    ZDOExtraData.Set(id, PlayerKey.GetStableHashCode(), playerId);
                    ZDOExtraData.Set(id, LatchKey.GetStableHashCode(), "forged_latch");
                    ZDOExtraData.Set(id, PayloadKey.GetStableHashCode(), Array.Empty<byte>());
                });
                ZNet.instance.GetServerPeer().m_rpc.Invoke("ZDOData",
                    BuildZdoDataPacket(null, new[] { (forgedLatch, (ushort)1, 5u, ZNet.GetUID(), Storage, latchBody) }));
                yield return ctx.WaitRealtime(0.5f);
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }

            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                ServerReply lr = null;
                yield return Ask(ctx, r => lr = r, "latch", scopeName, "forged_latch", Observe.Text(serverHolder));
                ctx.AssertEqual(lr?.Text("state"), "Latched", "sub-test 2: TryLatch returns Latched for server's holder");
                ctx.AssertEqual(lr?.Long("holder"), serverHolder, "sub-test 2: latch holder is server's holder");

                // ---- Sub-test 3: real record + forged copy + undecodable copy + vehicle at (100,0,100) + ordinary prefab at Storage + portal at Storage.
                yield return Ask(ctx, _ => { }, "apply", scopeName, Observe.Text(playerId),
                    Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 42 }));
                var fCopy = new ZDOID(ZNet.GetUID(), 0xDD000003u);
                var fBad = new ZDOID(ZNet.GetUID(), 0xDD000004u);
                var fMoved = new ZDOID(ZNet.GetUID(), 0xDD000005u);
                var fOrd = new ZDOID(ZNet.GetUID(), 0xDD000006u);
                var fPortal = new ZDOID(ZNet.GetUID(), 0xDD000007u);
                var entries = new List<(ZDOID, ushort, uint, long, Vector3, ZPackage)>
                {
                    (fCopy, 1, 500, ZNet.GetUID(), Storage, SerializeForgedZdo(fCopy, VehicleHash, true, id =>
                    {
                        ZDOExtraData.Set(id, ScopeKey.GetStableHashCode(), encScope);
                        ZDOExtraData.Set(id, PlayerKey.GetStableHashCode(), playerId);
                        ZDOExtraData.Set(id, LatchKey.GetStableHashCode(), "");
                        ZDOExtraData.Set(id, PayloadKey.GetStableHashCode(), blob500);
                        ZDOExtraData.Set(id, FixtureTag.GetStableHashCode(), forgeTag);
                    })),
                    (fBad, 1, 500, ZNet.GetUID(), Storage, SerializeForgedZdo(fBad, VehicleHash, true, id =>
                    {
                        ZDOExtraData.Set(id, ScopeKey.GetStableHashCode(), encScope);
                        ZDOExtraData.Set(id, PlayerKey.GetStableHashCode(), playerId);
                        ZDOExtraData.Set(id, LatchKey.GetStableHashCode(), "");
                        ZDOExtraData.Set(id, PayloadKey.GetStableHashCode(), new byte[] { 255, 9, 8, 7 });
                        ZDOExtraData.Set(id, FixtureTag.GetStableHashCode(), forgeTag);
                    })),
                    (fMoved, 1, 5, ZNet.GetUID(), new Vector3(100f, 0f, 100f), SerializeForgedZdo(fMoved, VehicleHash, true, id =>
                    {
                        ZDOExtraData.Set(id, FixtureTag.GetStableHashCode(), forgeTag);
                    })),
                    (fOrd, 1, 5, ZNet.GetUID(), Storage, SerializeForgedZdo(fOrd, OrdinaryPiece.GetStableHashCode(), true, id =>
                    {
                        ZDOExtraData.Set(id, FixtureTag.GetStableHashCode(), forgeTag);
                    })),
                };
                if (portalHash != 0)
                {
                    entries.Add((fPortal, 1, 5, ZNet.GetUID(), Storage, SerializeForgedZdo(fPortal, portalHash, true, id =>
                    {
                        ZDOExtraData.Set(id, FixtureTag.GetStableHashCode(), forgeTag);
                    })));
                }
                ZNet.instance.GetServerPeer().m_rpc.Invoke("ZDOData", BuildZdoDataPacket(null, entries));
                ZNet.instance.GetServerPeer().m_rpc.Invoke("ZDOData", BuildZdoDataPacket(new[] { fCopy }, null));
                yield return ctx.WaitRealtime(0.5f);
                yield return Ask(ctx, _ => { }, "save");

                // Check sector-0 chunk file and portal chunk file hold no removed object after the save.
                ServerReply ci = null;
                yield return Ask(ctx, r => ci = r, "chunk-inspect", forgeTag);
                if (ci != null)
                {
                    ctx.AssertEqual(ci.Long("sector0Matches"), 0L, "sub-test 3: sector-0 chunk file holds no removed forgery");
                    ctx.AssertEqual(ci.Long("portalMatches"), 0L, "sub-test 3: portal chunk file holds no removed forgery");
                }
                yield return ReleaseAll(ctx, held);
            }

            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                yield return AssertServerRead(ctx, scopeName, playerId, 1L, new byte[] { 42 }, "sub-test 3: real record intact after restart");
                yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(playerId));

                // ---- Sub-test 4: misplaced vehicle at (16300, 0, 16300) saved bypassing sweep -> logged 'misplaced or not persistent', removed next save.
                yield return ReleaseAll(ctx, held);
            }
            yield return Ask(ctx, _ => { }, "arm-inject", "misplaced", conflictScopeName, Observe.Text(7300000000010L), account);
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, conflictScopeName, s => cs = s);
                ServerReply rdMis = null, llMis = null;
                yield return Ask(ctx, r => rdMis = r, "read", conflictScopeName, Observe.Text(7300000000010L));
                yield return Ask(ctx, r => llMis = r, "load-log");
                ctx.AssertEqual(rdMis?.Bool("found"), false, "sub-test 4: misplaced vehicle at (16300,0,16300) is not read");
                ctx.AssertEqual(llMis?.Bool("hasMisplaced"), true, "sub-test 4: load log names misplaced vehicle 'misplaced or not persistent'");
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;
            ServerReply llMisClean = null;
            yield return Ask(ctx, r => llMisClean = r, "load-log");
            ctx.AssertEqual(llMisClean?.Long("count"), 0L, "sub-test 4: next save removed the misplaced vehicle");

            // ---- Sub-test 5: duplicates & undecodable (forward order, then reverse order) + other scope loads.
            long basePlayer = 7300000000020L;
            using (var scope = Scope.Open(ctx))
            {
                RecordScope other = null;
                yield return OpenBoth(ctx, scope, held, otherScopeName, s => other = s);
                yield return Ask(ctx, _ => { }, "apply", otherScopeName, "0", Guid.NewGuid().ToString("D"),
                    Convert.ToBase64String(new byte[] { 88 }));
                yield return ReleaseAll(ctx, held);
            }
            foreach (string orderMode in new[] { "conflicts-fwd", "conflicts-rev" })
            {
                yield return Ask(ctx, _ => { }, "arm-inject", orderMode, conflictScopeName, Observe.Text(basePlayer), account);
                yield return RestartServer(ctx);
                if (ctx.Failed) yield break;

                using (var scope = Scope.Open(ctx))
                {
                    RecordScope c1 = null, c2 = null;
                    yield return OpenBoth(ctx, scope, held, otherScopeName, s => c1 = s);
                    yield return OpenBoth(ctx, scope, held, conflictScopeName, s => c2 = s);
                    yield return AssertServerRead(ctx, otherScopeName, 0L, 1L, new byte[] { 88 }, $"{orderMode}: other scope loaded");
                    yield return AssertServerRead(ctx, conflictScopeName, basePlayer, 3L, new byte[] { 3 }, $"{orderMode}: subject 1 reads rev 3");
                    yield return AssertServerRead(ctx, conflictScopeName, basePlayer + 1, 4L, new byte[] { 44 }, $"{orderMode}: subject 2 reads rev 4");
                    ServerReply rd3 = null, ll = null;
                    yield return Ask(ctx, r => rd3 = r, "read", conflictScopeName, Observe.Text(basePlayer + 2));
                    yield return Ask(ctx, r => ll = r, "load-log");
                    ctx.AssertEqual(rd3?.Bool("found"), false, $"{orderMode}: subject 3 with differing copies has no record");
                    if (ll != null)
                    {
                        ctx.Assert((ll.Text("first") ?? "").Contains("set aside 5 saved objects"),
                            $"{orderMode}: first line reads 'set aside 5 saved objects' (got '{ll.Text("first")}')");
                        string copies = ll.Text("copiesJoined") ?? "";
                        ctx.Assert(copies.Contains("kept revision 3"), $"{orderMode}: copies line names 'kept revision 3'");
                        ctx.Assert(copies.Contains("kept one of 2 identical copies at revision 4"),
                            $"{orderMode}: copies line names 'kept one of 2 identical copies at revision 4'");
                        ctx.Assert(copies.Contains("2 differing copies share revision 5, so none is used"),
                            $"{orderMode}: copies line names '2 differing copies share revision 5, so none is used'");
                        ctx.AssertEqual(ll.Long("setAsideCount"), 5L, $"{orderMode}: five set-aside object lines");
                        var expectedBlobs = new[]
                        {
                            EncodeRecordBlob(account, 2, new byte[] { 2 }, seed: 21),
                            EncodeRecordBlob(account, 4, new byte[] { 44 }, seed: 23),
                            EncodeRecordBlob(account, 5, new byte[] { 55 }, seed: 24),
                            EncodeRecordBlob(account, 5, new byte[] { 56 }, seed: 25),
                            new byte[] { 255, 1, 2, 3 },
                        }.Select(Convert.ToBase64String).OrderBy(x => x, StringComparer.Ordinal).ToList();
                        var actualBlobs = new List<string>();
                        for (int i = 0; i < 5; i++)
                        {
                            if (ll.Has("sa" + i) && TryExtractSetAsideBytes(ll.Text("sa" + i), out var decoded))
                                actualBlobs.Add(Convert.ToBase64String(decoded));
                        }
                        actualBlobs.Sort(StringComparer.Ordinal);
                        ctx.Assert(actualBlobs.SequenceEqual(expectedBlobs),
                            $"{orderMode}: five set-aside base64 lines decode to the exact 5 saved byte arrays");
                    }
                    // Save removes the 5 set-aside objects; remove kept records before reverse-order repeat.
                    yield return Ask(ctx, _ => { }, "save");
                    yield return ReleaseAll(ctx, held);
                }

                yield return RestartServer(ctx);
                if (ctx.Failed) yield break;
                ServerReply llAfter = null;
                yield return Ask(ctx, r => llAfter = r, "load-log");
                ctx.AssertEqual(llAfter?.Long("count"), 0L, $"{orderMode}: restart after save logs no set-aside lines");

                // Clean kept subjects 1 & 2 before the reverse-order pass or final cleanup.
                using (var scope = Scope.Open(ctx))
                {
                    RecordScope c2 = null;
                    yield return OpenBoth(ctx, scope, held, conflictScopeName, s => c2 = s);
                    yield return Ask(ctx, _ => { }, "remove", conflictScopeName, Observe.Text(basePlayer));
                    yield return Ask(ctx, _ => { }, "remove", conflictScopeName, Observe.Text(basePlayer + 1));
                    if (orderMode == "conflicts-rev")
                    {
                        RecordScope c1 = null;
                        yield return OpenBoth(ctx, scope, held, otherScopeName, s => c1 = s);
                        yield return Ask(ctx, _ => { }, "remove", otherScopeName, "0");
                    }
                    yield return Ask(ctx, _ => { }, "save");
                    yield return ReleaseAll(ctx, held);
                }
            }

            yield return CheckServerLogsClean(ctx, 0L);
            CheckLocalLogsClean(ctx, localMark);

            ctx.Fail("non-persistent vehicle at Storage (bullet 7): Valheim 1.0.32 ZDOMan.AddObjectsPerChunk skips non-persistent ZDOs (server ZDOMan.cs:1607, client ZDOMan.cs:1624), so a save made through the game cannot write a non-persistent vehicle without editing a save file");
        }

        // ---------------------------------------------------------------- 9. server.records.restart

        // ---------------------------------------------------------------- server.records.remove-last and update-loaded

        // Write the world record, save and restart; remove it, save and restart; it stays removed. When the removal
        // leaves no other record object in storage, this is the case where the storage chunk would otherwise not be
        // written. With other records present the row cannot show that case, and ends skipped with the count.
        private static IEnumerator ServerRemoveLast(TestContext ctx)
        {
            var held = new List<string>();
            string scopeName = "remove-last-" + RunToken();
            byte[] payload = { 41, 42 };
            using (var scope = Scope.Open(ctx))
            {
                yield return OpenBoth(ctx, scope, held, scopeName, _ => { });
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("result"), "Applied", "world record written"),
                    "apply", scopeName, "0", Guid.NewGuid().ToString("D"), Convert.ToBase64String(payload));
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }
            if (ctx.Failed) yield break;
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            long others = -1;
            using (var scope = Scope.Open(ctx))
            {
                yield return OpenBoth(ctx, scope, held, scopeName, _ => { });
                yield return AssertServerRead(ctx, scopeName, 0, 1L, payload, "loaded after the first restart");
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Bool("removed"), true, "world record removed"), "remove", scopeName, "0");
                yield return Ask(ctx, r =>
                {
                    ctx.AssertEqual(r?.Bool("ready"), true, "the scope is ready straight after the removal");
                    ctx.AssertEqual(r?.Bool("found"), false, "absent straight after the removal");
                }, "read", scopeName, "0");
                // The occupants are counted and the world saved in one server call, so nothing can slip in between.
                yield return Ask(ctx, r =>
                {
                    others = r?.Long("others") ?? -1;
                    ctx.AssertEqual(r?.Long("keepersAfter"), 1L, "exactly one keeper in storage after the save");
                }, "save-storage");
                yield return ReleaseAll(ctx, held);
            }
            if (ctx.Failed) yield break;
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                yield return OpenBoth(ctx, scope, held, scopeName, _ => { });
                // Readiness and the read come back together: a false read from a scope that is not ready says nothing.
                yield return Ask(ctx, r =>
                {
                    ctx.AssertEqual(r?.Bool("ready"), true, "the scope is ready at the decisive read");
                    ctx.AssertEqual(r?.Bool("found"), false, "still absent after the second restart: the removal was saved");
                }, "read", scopeName, "0");
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Long("keeperCount"), 1L, "one keeper after the restart"), "vehicles");
                yield return ReleaseAll(ctx, held);
            }
            // A resurrected row has already failed above. Only a passing run can be unobservable.
            if (!ctx.Failed && others != 0)
                ctx.Skip($"not observable: {others} other persistent objects shared the storage chunk at the save, so it never emptied");
        }

        // Write, save and restart; change the loaded record, save and restart; the change is there.
        private static IEnumerator ServerUpdateLoaded(TestContext ctx)
        {
            var held = new List<string>();
            string scopeName = "update-loaded-" + RunToken();
            byte[] first = { 51 }, second = { 52, 53 };
            using (var scope = Scope.Open(ctx))
            {
                yield return OpenBoth(ctx, scope, held, scopeName, _ => { });
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("result"), "Applied", "world record written"),
                    "apply", scopeName, "0", Guid.NewGuid().ToString("D"), Convert.ToBase64String(first));
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }
            if (ctx.Failed) yield break;
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;
            using (var scope = Scope.Open(ctx))
            {
                yield return OpenBoth(ctx, scope, held, scopeName, _ => { });
                yield return AssertServerRead(ctx, scopeName, 0, 1L, first, "loaded after the first restart");
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("result"), "Applied", "loaded record changed"),
                    "apply", scopeName, "0", Guid.NewGuid().ToString("D"), Convert.ToBase64String(second));
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }
            if (ctx.Failed) yield break;
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;
            using (var scope = Scope.Open(ctx))
            {
                yield return OpenBoth(ctx, scope, held, scopeName, _ => { });
                yield return AssertServerRead(ctx, scopeName, 0, 2L, second, "the change survived the second restart");
                yield return Ask(ctx, _ => { }, "remove", scopeName, "0");
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }
        }

        private static IEnumerator ServerRestart(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string scopeName = "restart-" + RunToken();
            long playerId = Player.m_localPlayer.GetPlayerID();
            byte[] payload = { 31, 32, 33 };

            ServerReply st0 = null;
            yield return Ask(ctx, r => st0 = r, "status");
            if (st0 == null) yield break;
            long oldSession = st0.Long("session") ?? 0L;
            long worldUid = st0.Long("worldUid") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                if (cs == null) yield break;
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("result"), "Applied", "grant applied before restart"),
                    "apply", scopeName, Observe.Text(playerId), Guid.NewGuid().ToString("D"), Convert.ToBase64String(payload));
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }

            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            ServerReply st1 = null;
            yield return Ask(ctx, r => st1 = r, "status");
            if (st1 == null) yield break;
            long newSession = st1.Long("session") ?? 0L;
            ctx.Assert(newSession != oldSession, $"server has a new session ID ({newSession} != {oldSession})");

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                if (cs != null)
                {
                    RecordView? own = null;
                    yield return RequestOwnAsync(ctx, cs, (v, _) => own = v);
                    ctx.Assert(own.HasValue, "RequestOwn returns a view after restart");
                    if (own.HasValue)
                    {
                        ctx.Assert(BytesEqual(own.Value.Bytes, payload), "RequestOwn returns saved bytes");
                        ctx.AssertEqual(own.Value.Revision, 1L, "RequestOwn returns saved revision 1");
                        ctx.AssertEqual(own.Value.WorldUid, worldUid, "WorldUid matches the world");
                        ctx.AssertEqual(own.Value.Session, newSession, "Session equals the server's new session ID");
                    }
                    yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(playerId));
                    yield return Ask(ctx, _ => { }, "save");
                }
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, 0L);
            CheckLocalLogsClean(ctx, localMark);
        }

        // ---------------------------------------------------------------- 10. server.records.crash

        // Grant revision 1 and place a piece, save; grant revision 2 and place a second piece; end the server with the
        // harness's quit_unsaved reopen (nothing saved from the request on), which game-test-server.sh carries out by
        // starting the server again on the same throwaway world. After the reopen, revision 1 is current, the saved piece
        // is there and the unsaved one is not. Runs only on the run's throwaway world (--throwaway-world).
        private static IEnumerator ServerCrash(TestContext ctx)
        {
            if (!HarnessMode.ClientOfServer) { ctx.Skip("needs a dedicated server"); yield break; }
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "crash-" + token;
            string savedTag = "crash-saved-" + token;
            string lostTag = "crash-lost-" + token;
            long playerId = Player.m_localPlayer.GetPlayerID();
            byte[] saved = { 1 }, lost = { 2 };

            ServerReply st0 = null;
            yield return Ask(ctx, r => st0 = r, "status");
            if (st0 == null) yield break;
            if (st0.Bool("throwaway") != true)
            {
                ctx.Skip("not observable here: the server's world is not this run's throwaway (game-test-server.sh --throwaway-world)");
                yield break;
            }
            long oldSession = st0.Long("session") ?? 0L;
            long worldUid = st0.Long("worldUid") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                if (cs != null)
                {
                    yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("result"), "Applied", "revision 1 applied"),
                        "apply", scopeName, Observe.Text(playerId), Guid.NewGuid().ToString("D"), Convert.ToBase64String(saved));
                    Vector3 p1 = ctx.PointNearHome(5f, 30f);
                    yield return Ask(ctx, _ => { }, "create-obj", R(p1.x), R(p1.y), R(p1.z), savedTag);
                    yield return Ask(ctx, r => ctx.AssertEqual(r?.Bool("saved"), true, "the server saved"), "save");

                    // After the last save: a second grant and a second piece.
                    yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("result"), "Applied", "revision 2 applied"),
                        "apply", scopeName, Observe.Text(playerId), Guid.NewGuid().ToString("D"), Convert.ToBase64String(lost));
                    Vector3 p2 = ctx.PointNearHome(5f, 60f);
                    yield return Ask(ctx, _ => { }, "create-obj", R(p2.x), R(p2.y), R(p2.z), lostTag);
                    yield return AssertServerRead(ctx, scopeName, playerId, 2L, lost, "before the unsaved quit");
                    yield return Ask(ctx, r => ctx.AssertEqual(r?.Long("count"), 1L, "the unsaved piece is on the server before the quit"),
                        "count-tagged", lostTag);
                }
                yield return ReleaseAll(ctx, held);
            }
            if (ctx.Failed) yield break;

            // The reply may not arrive: the server ends about a second after accepting (harness-api.md, quit_unsaved).
            Run.ExpectDisconnect();
            ServerLink.Reply quit = null;
            yield return ServerLink.Query("quit_unsaved", new[] { "reopen" }, r => quit = r, 15f);
            if (quit != null && !quit.Ok)
            {
                ctx.Fail("quit_unsaved reopen was refused: " + (quit.Error ?? "no message"));
                yield break;
            }
            ctx.Log("quit_unsaved reopen: " + (quit == null ? "no reply (the server ended first)" : "accepted"));
            string problem = null;
            yield return AutoLoader.RejoinAfterLoss(e => problem = e, 240f);
            if (problem != null)
            {
                ctx.Fail("rejoin after the reopen failed: " + problem);
                yield break;
            }
            yield return Waits.Until(ctx, () => Peers.Ready.Count > 0, 15f, "reopened server is peer-ready");
            if (ctx.Failed) yield break;

            ServerReply st1 = null;
            yield return Ask(ctx, r => st1 = r, "status");
            if (st1 == null) yield break;
            long newSession = st1.Long("session") ?? 0L;
            ctx.Assert(newSession != oldSession, $"the reopened server has a new session ID ({newSession} != {oldSession})");
            ctx.AssertEqual(st1.Long("worldUid"), worldUid, "the reopened server loaded the same world");
            ctx.AssertEqual(st1.Bool("usable"), true, "server-records usable after the reopen");

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                if (cs != null)
                {
                    yield return AssertServerRead(ctx, scopeName, playerId, 1L, saved, "after the reopen, the saved revision is current");
                    RecordView? own = null;
                    yield return RequestOwnAsync(ctx, cs, (v, _) => own = v);
                    ctx.Assert(own.HasValue, "RequestOwn returns a view after the reopen");
                    if (own.HasValue)
                    {
                        ctx.Assert(BytesEqual(own.Value.Bytes, saved), "RequestOwn returns the saved bytes");
                        ctx.AssertEqual(own.Value.Revision, 1L, "RequestOwn returns the saved revision 1");
                        ctx.AssertEqual(own.Value.WorldUid, worldUid, "WorldUid matches the world");
                        ctx.AssertEqual(own.Value.Session, newSession, "Session equals the reopened server's session ID");
                    }
                    yield return Ask(ctx, r => ctx.AssertEqual(r?.Long("count"), 1L, "the piece placed before the save is there after the reopen"),
                        "count-tagged", savedTag);
                    yield return Ask(ctx, r => ctx.AssertEqual(r?.Long("count"), 0L, "the piece placed after the save is absent after the reopen"),
                        "count-tagged", lostTag);
                    yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(playerId));
                }
                yield return Ask(ctx, _ => { }, "cleanup-tagged", savedTag);
                yield return Ask(ctx, _ => { }, "cleanup-tagged", lostTag);
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }

            // The reopened process's log, from its start; and this client's, across the whole row.
            yield return CheckServerLogsClean(ctx, 0L);
            CheckLocalLogsClean(ctx, localMark);
        }

        // ---------------------------------------------------------------- 11. server.records.backup (explicit)

        private static IEnumerator ServerBackup(TestContext ctx)
        {
            if (!HarnessMode.ClientOfServer) { ctx.Skip("needs a dedicated server"); yield break; }
            ctx.Fail("no harness backup/restore action (C0's restore action) exists on the throwaway world in Bench.Harness");
            yield break;
        }

        // ---------------------------------------------------------------- 12. server.records.own-read

        private static IEnumerator ServerOwnRead(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string pubName = "own-pub-" + token;
            string privName = "own-priv-" + token;
            long playerId = Player.m_localPlayer.GetPlayerID();

            ServerReply st = null;
            yield return Ask(ctx, r => st = r, "status");
            if (st == null) yield break;
            long serverMark = st.Long("logMark") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope pubScope = null, privScope = null;
                yield return OpenBoth(ctx, scope, held, pubName, s => pubScope = s, worldPublic: true);
                yield return OpenBoth(ctx, scope, held, privName, s => privScope = s, worldPublic: false);
                if (pubScope == null || privScope == null) yield break;

                yield return Ask(ctx, _ => { }, "apply", pubName, Observe.Text(playerId), Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 17 }));
                yield return Ask(ctx, _ => { }, "apply", pubName, "0", Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 21 }));
                yield return Ask(ctx, _ => { }, "apply", privName, "0", Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 22 }));

                RecordView? own = null, pubW = null, privW = null;
                yield return RequestOwnAsync(ctx, pubScope, (v, _) => own = v);
                ctx.Assert(own.HasValue && BytesEqual(own.Value.Bytes, new byte[] { 17 }), "RequestOwn returns character bytes");

                yield return RequestWorldAsync(ctx, pubScope, v => pubW = v);
                ctx.Assert(pubW.HasValue && BytesEqual(pubW.Value.Bytes, new byte[] { 21 }), "RequestWorld returns bytes for WorldRecordPublic=true");

                yield return RequestWorldAsync(ctx, privScope, v => privW = v);
                ctx.Assert(!privW.HasValue, "RequestWorld returns null for WorldRecordPublic=false");

                // Trigger binding refusal: on Steam PlatformUser comes from the socket, so Rebind triggers the same
                // Bound(row.Platform, Platform(identity)) refusal path (RecordScope.cs:95-104).
                ServerReply markReply = null;
                yield return Ask(ctx, r => markReply = r, "status");
                long warnMark = markReply?.Long("logMark") ?? serverMark;
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Bool("ok"), true, "Rebind to mismatched account succeeds"),
                    "rebind", pubName, Observe.Text(playerId), "volund-other-account");

                float t0 = Time.realtimeSinceStartup;
                for (int i = 0; i < 6; i++)
                {
                    RecordView? refused = new RecordView();
                    yield return RequestOwnAsync(ctx, pubScope, (v, _) => refused = v);
                    ctx.Assert(!refused.HasValue, $"refused read #{i + 1} returns null");
                }
                ctx.Assert(Time.realtimeSinceStartup - t0 < 10f, "all 6 refused reads completed within 10 s");

                ServerReply logReply = null;
                yield return Ask(ctx, r => logReply = r, "log-since", Observe.Text(warnMark), "refused character access");
                ctx.AssertEqual(logReply?.Long("matchCount"), 1L,
                    "six refused reads within 10 s produce exactly one 'refused character access' warning on the server");

                yield return Ask(ctx, _ => { }, "remove", pubName, Observe.Text(playerId));
                yield return Ask(ctx, _ => { }, "remove", pubName, "0");
                yield return Ask(ctx, _ => { }, "remove", privName, "0");
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, serverMark);
            CheckLocalLogsClean(ctx, localMark);
        }

        // ---------------------------------------------------------------- 13. server.records.forged-subject

        // The local character's player ID. Player.SetPlayerID writes it once (Player.cs:745-751); a client can write again.
        private static ZDO LocalCharacter() => Player.m_localPlayer ? Player.m_localPlayer.GetComponent<ZNetView>()?.GetZDO() : null;
        private static long CharacterPlayerId() => LocalCharacter()?.GetLong(ZDOVars.s_playerID) ?? 0L;
        private static void SetCharacterPlayerId(long playerId) => LocalCharacter()?.Set(ZDOVars.s_playerID, playerId);

        private static IEnumerator ServerForgedSubject(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "fsubj-" + token;
            string chName = "fsubj-ch-" + token;
            long realPlayerId = Player.m_localPlayer.GetPlayerID();
            long victimPlayerId = realPlayerId ^ 0x5A5A5A5AL;
            if (victimPlayerId == 0 || victimPlayerId == realPlayerId) victimPlayerId = 7400000000099L;
            byte[] victimBytes = { 51, 52 };

            ServerReply st = null, pc = null;
            yield return Ask(ctx, r => st = r, "status");
            yield return Ask(ctx, r => pc = r, "peer-check");
            if (st == null || pc == null) yield break;
            long serverMark = st.Long("logMark") ?? 0L;
            ctx.AssertEqual(pc.Text("backend"), PeerBackend.Steam.ToString(), "forged-subject check runs on Steam backend");

            using (var scope = Scope.Open(ctx))
            {
                // Always restore the real player ID on this client's character, which the server reads.
                scope.Undo("restore the character's player ID", () =>
                {
                    if (CharacterPlayerId() == victimPlayerId) SetCharacterPlayerId(realPlayerId);
                });

                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                ServerReply chOpen = null;
                yield return Ask(ctx, r => chOpen = r, "open-conn-channel", chName);
                if (chOpen != null && chOpen.Has("hold")) held.Add(chOpen.Text("hold"));
                var ch = scope.Add("client conn channel", Channels.Open(ScopeSource(chName), 64, _ => { }));
                if (cs == null) yield break;

                // Seed victim's record and bind it to another Steam account.
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("result"), "Applied", "victim record created"),
                    "apply-synth", scopeName, Observe.Text(victimPlayerId), Guid.NewGuid().ToString("D"), Convert.ToBase64String(victimBytes));
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Bool("ok"), true, "victim record bound to another account"),
                    "rebind", scopeName, Observe.Text(victimPlayerId), "76561199999999998");

                // A misbehaving client writes the victim's player ID on its own character; the server reads it there.
                SetCharacterPlayerId(victimPlayerId);
                yield return AskPoll(ctx, new[] { "peer-check" }, r => r.Long("reportedPlayer") == victimPlayerId,
                    "server sees client reporting victim player ID", _ => { }, 10f);

                // Send a frame on our channel so server captures the live PeerConnection handle.
                ch.ToServer(new byte[] { 1 });
                yield return AskPoll(ctx, new[] { "conn-seen" }, r => r.Bool("valid") == true,
                    "server captured live PeerConnection", _ => { }, 10f);

                // RequestOwn must return null.
                RecordView? own = new RecordView();
                yield return RequestOwnAsync(ctx, cs, (v, _) => own = v);
                ctx.Assert(!own.HasValue, "RequestOwn returns null when reporting another account's bound player ID");

                // TryApply(connection, ...) must return Refused and not run its callback.
                ServerReply appConn = null;
                yield return Ask(ctx, r => appConn = r, "apply-conn", scopeName,
                    Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 99 }));
                ctx.AssertEqual(appConn?.Text("result"), "Refused", "TryApply(connection, ...) returns Refused");
                ctx.AssertEqual(appConn?.Bool("ran"), false, "TryApply(connection, ...) callback does not run");

                // Bound record keeps its revision and bytes.
                yield return AssertServerRead(ctx, scopeName, victimPlayerId, 1L, victimBytes, "bound victim record unchanged");

                // Restore the real player ID and verify before removing victim record.
                SetCharacterPlayerId(realPlayerId);
                yield return AskPoll(ctx, new[] { "peer-check" }, r => r.Long("reportedPlayer") == realPlayerId,
                    "server sees restored client player ID", _ => { }, 10f);
                yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(victimPlayerId));
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, serverMark);
            CheckLocalLogsClean(ctx, localMark);
        }


        // ---------------------------------------------------------------- server.records.connection-grant

        // Nothing forged: the server grants to the character this connection reports, whose player ID it reads from the
        // client's own character (Player.SetPlayerID, Player.cs:745-751), and the client reads that record back.
        private static IEnumerator ServerConnectionGrant(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "cgrant-" + token;
            string chName = "cgrant-ch-" + token;
            long playerId = Player.m_localPlayer.GetPlayerID();
            byte[] bytes = { 61, 62 };

            ServerReply st = null;
            yield return Ask(ctx, r => st = r, "status");
            if (st == null) yield break;
            long serverMark = st.Long("logMark") ?? 0L;
            ctx.Assert(playerId != 0, "the client's character has a player ID");
            yield return AskPoll(ctx, new[] { "peer-check" }, r => r.Long("reportedPlayer") == playerId,
                "server reads this client's player ID from its character", _ => { }, 10f);

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                ServerReply chOpen = null;
                yield return Ask(ctx, r => chOpen = r, "open-conn-channel", chName);
                if (chOpen != null && chOpen.Has("hold")) held.Add(chOpen.Text("hold"));
                var ch = scope.Add("client conn channel", Channels.Open(ScopeSource(chName), 64, _ => { }));
                if (cs == null) yield break;

                ch.ToServer(new byte[] { 1 });
                yield return AskPoll(ctx, new[] { "conn-seen" }, r => r.Bool("valid") == true,
                    "server captured live PeerConnection", _ => { }, 10f);

                ServerReply grant = null;
                yield return Ask(ctx, r => grant = r, "apply-conn", scopeName,
                    Guid.NewGuid().ToString("D"), Convert.ToBase64String(bytes));
                ctx.AssertEqual(grant?.Text("result"), "Applied", "TryApply(connection, ...) returns Applied");
                ctx.AssertEqual(grant?.Bool("ran"), true, "TryApply(connection, ...) runs its callback");
                yield return AssertServerRead(ctx, scopeName, playerId, 1L, bytes, "the record is the client's own player ID's");

                RecordView? own = null;
                yield return RequestOwnAsync(ctx, cs, (v, _) => own = v);
                ctx.Assert(own.HasValue && BytesEqual(own.Value.Bytes, bytes) && own.Value.Subject.PlayerId == playerId,
                    "RequestOwn returns the granted record");

                yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(playerId));
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, serverMark);
            CheckLocalLogsClean(ctx, localMark);
        }

        // ---------------------------------------------------------------- 14. server.latch.once

        private static IEnumerator ServerLatchOnce(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string s1Name = "latch1-" + token;
            string s2Name = "latch2-" + token;
            string s3Name = "latch3-" + token;
            string key64 = new string('a', 64);
            string keys1 = "k,k2,k3,k5,k6,k6r,k7," + key64;
            long myPlayer = Player.m_localPlayer.GetPlayerID();

            ServerReply st = null;
            yield return Ask(ctx, r => st = r, "status");
            if (st == null) yield break;
            long serverMark = st.Long("logMark") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope s1 = null, s2 = null, s3 = null;
                yield return OpenBoth(ctx, scope, held, s1Name, s => s1 = s, keysCsv: keys1, prefixesCsv: "race.,hold.");
                yield return OpenBoth(ctx, scope, held, s2Name, s => s2 = s, prefixesCsv: "hold.");
                yield return OpenBoth(ctx, scope, held, s3Name, s => s3 = s, keysCsv: "cap1,cap2");
                if (s1 == null || s2 == null || s3 == null) yield break;

                // 1. Immediate latch "k" -> Latched, then AlreadyLatched with own player ID.
                LatchAnswer ans = default;
                yield return RequestLatchAsync(ctx, s1, "k", 0f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Latched, "RequestLatch('k', 0) returns Latched");
                ctx.AssertEqual(ans.Holder, myPlayer, "RequestLatch('k', 0) holder is client's player ID");
                yield return RequestLatchAsync(ctx, s1, "k", 0f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.AlreadyLatched, "second RequestLatch('k', 0) returns AlreadyLatched");
                ctx.AssertEqual(ans.Holder, myPlayer, "second RequestLatch('k', 0) reports client's player ID");

                // 2. Claim "k2" for 2 s -> Claimed (LatchAnswer exposes RemainingSeconds, not Until: RecordBook.cs:116), then Commit -> Latched.
                yield return RequestLatchAsync(ctx, s1, "k2", 2f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Claimed, "RequestLatch('k2', 2) returns Claimed");
                ctx.Assert(ans.RemainingSeconds > 0.5 && ans.RemainingSeconds <= 2.001,
                    $"k2 RemainingSeconds is near 2 s (got {R(ans.RemainingSeconds)})");
                yield return CommitLatchAsync(ctx, s1, "k2", a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Latched, "CommitLatch('k2') returns Latched");

                // 3. Claim "k3" for 0.5 s -> Claimed; Commit 1 s later -> Refused.
                yield return RequestLatchAsync(ctx, s1, "k3", 0.5f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Claimed, "RequestLatch('k3', 0.5f) returns Claimed");
                yield return ctx.WaitRealtime(1.1f);
                yield return CommitLatchAsync(ctx, s1, "k3", a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Refused, "CommitLatch('k3') after expiry returns Refused");

                // 4. Prefix, case sensitivity, unlisted key, 65-byte key, listed 64-byte key.
                yield return RequestLatchAsync(ctx, s1, "race.1", 0f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Latched, "RequestLatch('race.1', 0) returns Latched");
                yield return RequestLatchAsync(ctx, s1, "Race.1", 0f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Refused, "RequestLatch('Race.1', 0) returns Refused (case-sensitive)");
                yield return RequestLatchAsync(ctx, s1, "other", 0f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Refused, "RequestLatch('other', 0) returns Refused");
                yield return RequestLatchAsync(ctx, s1, new string('x', 65), 0f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Refused, "RequestLatch(65-byte key, 0) returns Refused");
                yield return RequestLatchAsync(ctx, s1, key64, 0f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Latched, "listed 64-byte key returns Latched");

                // 5. Claim cap at 60 s: RequestLatch("k5", 1e30f) -> Claimed with RemainingSeconds <= 60;
                //    server TryLatch("k5", 1) -> Busy at 59 s, Latched at 61 s.
                float k5At = Time.realtimeSinceStartup;
                yield return RequestLatchAsync(ctx, s1, "k5", 1e30f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Claimed, "RequestLatch('k5', 1e30f) returns Claimed");
                ctx.Assert(ans.RemainingSeconds > 55.0 && ans.RemainingSeconds <= 60.0,
                    $"k5 RemainingSeconds capped at 60 s (got {R(ans.RemainingSeconds)})");
                float wait59 = (k5At + 58.5f) - Time.realtimeSinceStartup;
                if (wait59 > 0f) yield return ctx.WaitRealtime(wait59);
                ServerReply k5Busy = null, k5Take = null;
                yield return Ask(ctx, r => k5Busy = r, "latch", s1Name, "k5", "1");
                ctx.AssertEqual(k5Busy?.Text("state"), "Busy", "server TryLatch('k5', 1) returns Busy at ~59 s");
                float wait61 = (k5At + 61.5f) - Time.realtimeSinceStartup;
                if (wait61 > 0f) yield return ctx.WaitRealtime(wait61);
                yield return Ask(ctx, r => k5Take = r, "latch", s1Name, "k5", "1");
                ctx.AssertEqual(k5Take?.Text("state"), "Latched", "server TryLatch('k5', 1) returns Latched at ~61 s");

                // 6. Server's reservation on k6: claim 5 s, server TryLatch -> Busy, client releases;
                //    10 s later RequestLatch("k6", 30) -> Busy with holder 0, server TryLatch -> Latched.
                //    A release ends the claim, so it shortens the reservation to the release plus 60 s; without that the
                //    reservation would run to the claim's own end plus 60 s. k6r tells the two apart: the same claim and
                //    release, then a client claim after the release plus 60 s and well before the claim's end plus 60 s
                //    gets Claimed. Its check runs during step 7's wait.
                yield return RequestLatchAsync(ctx, s1, "k6", 5f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Claimed, "k6 claimed for 5 s");
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("state"), "Busy", "server TryLatch('k6', 1) returns Busy"),
                    "latch", s1Name, "k6", "1");
                yield return ReleaseLatchAsync(ctx, s1, "k6", a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Released, "k6 released by client");
                yield return ctx.WaitRealtime(10.2f);
                yield return RequestLatchAsync(ctx, s1, "k6", 30f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Busy, "10 s after release, RequestLatch('k6', 30) returns Busy (reserved for server)");
                ctx.AssertEqual(ans.Holder, 0L, "k6 reservation Busy reports holder 0");
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("state"), "Latched", "server TryLatch('k6', 1) takes reserved k6"),
                    "latch", s1Name, "k6", "1");

                // Sent before the claim, so the claim's end is at least 5 s after this on every clock.
                float k6rAt = Time.realtimeSinceStartup;
                yield return RequestLatchAsync(ctx, s1, "k6r", 5f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Claimed, "k6r claimed for 5 s");
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("state"), "Busy", "server TryLatch('k6r', 1) returns Busy"),
                    "latch", s1Name, "k6r", "1");
                yield return ReleaseLatchAsync(ctx, s1, "k6r", a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Released, "k6r released by client");
                // Received after the server's release, so the shortened reservation ends at the latest 60 s after this.
                float k6rReleased = Time.realtimeSinceStartup;

                // 7. Server reservation expiry on k7: claim 5 s, server TryLatch -> Busy, server never asks again;
                //    66 s after claim, RequestLatch("k7", 30) -> Claimed, CommitLatch -> Latched.
                float k7At = Time.realtimeSinceStartup;
                yield return RequestLatchAsync(ctx, s1, "k7", 5f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Claimed, "k7 claimed for 5 s");
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("state"), "Busy", "server TryLatch('k7', 1) returns Busy"),
                    "latch", s1Name, "k7", "1");
                // k6r, from step 6: 60.5 s after the release the shortened reservation has lapsed, while the claim's own
                // end plus 60 s is still ahead (checked below, with the round trip): a client claim gets Claimed.
                float k6rCheck = k6rReleased + 60.5f;
                float waitK6r = k6rCheck - Time.realtimeSinceStartup;
                if (waitK6r > 0f) yield return ctx.WaitRealtime(waitK6r);
                float k6rAsked = Time.realtimeSinceStartup;
                yield return RequestLatchAsync(ctx, s1, "k6r", 30f, a => ans = a);
                float k6rAnswered = Time.realtimeSinceStartup;
                ctx.Assert(k6rAnswered < k6rAt + 64.5f,
                    $"the k6r check reached the server before the claim's own end plus 60 s (asked {R(k6rAsked - k6rAt)} s, " +
                    $"answered {R(k6rAnswered - k6rAt)} s after the claim; must be under 64.5 s to tell the two apart)");
                ctx.AssertEqual(ans.State, LatchState.Claimed,
                    "60.5 s after the release, RequestLatch('k6r', 30) returns Claimed: the release shortened the reservation");
                if (ans.State == LatchState.Claimed)
                {
                    yield return ReleaseLatchAsync(ctx, s1, "k6r", a => ans = a);
                    ctx.AssertEqual(ans.State, LatchState.Released, "k6r released after the check");
                }
                float wait66 = (k7At + 66.5f) - Time.realtimeSinceStartup;
                if (wait66 > 0f) yield return ctx.WaitRealtime(wait66);
                yield return RequestLatchAsync(ctx, s1, "k7", 30f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Claimed, "66 s after k7 claim, RequestLatch('k7', 30) returns Claimed");
                yield return CommitLatchAsync(ctx, s1, "k7", a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Latched, "CommitLatch('k7') returns Latched");

                // 8. Sixteen concurrent claims across s1 and s2 (8 each) -> Claimed; 17th -> Refused.
                for (int i = 0; i < 8; i++)
                {
                    yield return RequestLatchAsync(ctx, s1, "hold.a" + i, 30f, a => ans = a);
                    ctx.AssertEqual(ans.State, LatchState.Claimed, $"s1 claim #{i + 1} returns Claimed");
                }
                for (int i = 0; i < 8; i++)
                {
                    yield return RequestLatchAsync(ctx, s2, "hold.b" + i, 30f, a => ans = a);
                    ctx.AssertEqual(ans.State, LatchState.Claimed, $"s2 claim #{i + 1} returns Claimed");
                }
                yield return RequestLatchAsync(ctx, s1, "hold.a8", 30f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Refused, "17th concurrent claim across scopes returns Refused");

                // Disconnect and rejoin: all 16 claims released on disconnect, so 16 claims succeed again.
                s1.Dispose();
                s2.Dispose();
                yield return RejoinServer(ctx);
                if (ctx.Failed) yield break;
                var s1Re = scope.Add("rejoined s1", ServerRecords.Register(ScopeSource(s1Name), new RecordOptions
                {
                    ClientLatchKeys = keys1.Split(','),
                    ClientLatchPrefixes = new[] { "race.", "hold." },
                }));
                var s2Re = scope.Add("rejoined s2", ServerRecords.Register(ScopeSource(s2Name), new RecordOptions
                {
                    ClientLatchPrefixes = new[] { "hold." },
                }));
                for (int i = 0; i < 8; i++)
                {
                    yield return RequestLatchAsync(ctx, s1Re, "hold.a" + i, 30f, a => ans = a);
                    ctx.AssertEqual(ans.State, LatchState.Claimed, $"after rejoin, s1 claim #{i + 1} succeeds");
                }
                for (int i = 0; i < 8; i++)
                {
                    yield return RequestLatchAsync(ctx, s2Re, "hold.b" + i, 30f, a => ans = a);
                    ctx.AssertEqual(ans.State, LatchState.Claimed, $"after rejoin, s2 claim #{i + 1} succeeds");
                }

                // 9. 4095 latches in s3: one client latch succeeds, the next returns Refused.
                ServerReply bulk = null;
                yield return Ask(ctx, r => bulk = r, "latch-bulk", s3Name, "b.", "4095", "1");
                ctx.AssertEqual(bulk?.Long("latched"), 4095L, "server filled 4095 latches in s3");
                yield return RequestLatchAsync(ctx, s3, "cap1", 0f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Latched, "4096th latch (cap1) succeeds");
                yield return RequestLatchAsync(ctx, s3, "cap2", 0f, a => ans = a);
                ctx.AssertEqual(ans.State, LatchState.Refused, "4097th latch (cap2) returns Refused");

                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }

            // 10. After a restart, TryLatch("k", 9) and TryLatch("k2", 9) return AlreadyLatched with original holders.
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope s1 = null;
                yield return OpenBoth(ctx, scope, held, s1Name, s => s1 = s, keysCsv: keys1, prefixesCsv: "race.,hold.");
                ServerReply rk = null, rk2 = null;
                yield return Ask(ctx, r => rk = r, "latch", s1Name, "k", "9");
                yield return Ask(ctx, r => rk2 = r, "latch", s1Name, "k2", "9");
                ctx.AssertEqual(rk?.Text("state"), "AlreadyLatched", "after restart, TryLatch('k', 9) returns AlreadyLatched");
                ctx.AssertEqual(rk?.Long("holder"), myPlayer, "after restart, 'k' keeps original holder");
                ctx.AssertEqual(rk2?.Text("state"), "AlreadyLatched", "after restart, TryLatch('k2', 9) returns AlreadyLatched");
                ctx.AssertEqual(rk2?.Long("holder"), myPlayer, "after restart, 'k2' keeps original holder");
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, 0L);
            CheckLocalLogsClean(ctx, localMark);
        }

        // ---------------------------------------------------------------- 15. server.worldkeys.protect

        private static IEnumerator ServerWorldKeysProtect(TestContext ctx)
        {
            long localMark = s_log.Mark();

            if (!HarnessMode.ClientOfServer)
            {
                // Local host side: repeat the server-side changes with the host player making them.
                ctx.Assert(Observe.IsServer, "local host is the server");
                using (var scope = Scope.Open(ctx))
                {
                    scope.Add("host WorldKeys.Protect", WorldKeys.Protect(ScopeSource("wk-host"), "volundtest."));
                    scope.Undo("clean host test keys", () =>
                    {
                        if (ZoneSystem.instance == null) return;
                        ZoneSystem.instance.RemoveGlobalKey("volundtest.b");
                        ZoneSystem.instance.RemoveGlobalKey("plain.a");
                    });
                    ZoneSystem.instance.SetGlobalKey("volundtest.b");
                    yield return Waits.Until(ctx, () => ZoneSystem.instance.GetGlobalKey("volundtest.b"), 3f,
                        "host player SetGlobalKey('volundtest.b') succeeds under protection");
                    ZoneSystem.instance.RemoveGlobalKey("volundtest.b");
                    yield return Waits.Until(ctx, () => !ZoneSystem.instance.GetGlobalKey("volundtest.b"), 3f,
                        "host player RemoveGlobalKey('volundtest.b') succeeds under protection");
                }
                CheckLocalLogsClean(ctx, localMark);
                yield break;
            }

            var held = new List<string>();
            ServerReply st = null;
            yield return Ask(ctx, r => st = r, "status");
            if (st == null) yield break;
            long serverMark = st.Long("logMark") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                ServerReply pHold = null, rHold = null;
                yield return Ask(ctx, r => pHold = r, "protect-key", "volundtest.");
                yield return Ask(ctx, r => rHold = r, "key-op", "allow-routed", "true");
                if (pHold != null && pHold.Has("hold")) held.Add(pHold.Text("hold"));
                if (rHold != null && rHold.Has("hold")) held.Add(rHold.Text("hold"));

                // Client SetGlobalKey("VolundTest.a 1") is absent on both server and client after 2 s.
                ZoneSystem.instance.SetGlobalKey("VolundTest.a 1");
                yield return ctx.WaitRealtime(2.2f);
                ctx.Assert(!ZoneSystem.instance.GetGlobalKey("volundtest.a"), "client protected key 'VolundTest.a 1' absent on client");
                ServerReply hasA = null;
                yield return Ask(ctx, r => hasA = r, "key-op", "has", "volundtest.a");
                ctx.AssertEqual(hasA?.Bool("has"), false, "client protected key 'VolundTest.a 1' absent on server");

                // Client SetGlobalKey("plain.a") is present on both.
                ZoneSystem.instance.SetGlobalKey("plain.a");
                yield return Waits.Until(ctx, () => ZoneSystem.instance.GetGlobalKey("plain.a"), 5f,
                    "client unprotected key 'plain.a' present on client");
                yield return AskPoll(ctx, new[] { "key-op", "has", "plain.a" }, r => r.Bool("has") == true,
                    "client unprotected key 'plain.a' present on server", _ => { }, 5f);

                // Server's own SetGlobalKey("volundtest.b") is present on both.
                yield return Ask(ctx, _ => { }, "key-op", "set", "volundtest.b");
                yield return Waits.Until(ctx, () => ZoneSystem.instance.GetGlobalKey("volundtest.b"), 5f,
                    "server SetGlobalKey('volundtest.b') present on client");
                yield return AskPoll(ctx, new[] { "key-op", "has", "volundtest.b" }, r => r.Bool("has") == true,
                    "server SetGlobalKey('volundtest.b') present on server", _ => { }, 5f);

                // Server SetGlobalKey inside a routed call handler triggered by the client (tests EnterLocalRoute).
                ZRoutedRpc.instance.InvokeRoutedRPC(RoutedKeyRpc, "volundtest.c");
                yield return Waits.Until(ctx, () => ZoneSystem.instance.GetGlobalKey("volundtest.c"), 5f,
                    "server SetGlobalKey('volundtest.c') inside client-triggered routed RPC present on client");
                yield return AskPoll(ctx, new[] { "key-op", "has", "volundtest.c" }, r => r.Bool("has") == true,
                    "server SetGlobalKey('volundtest.c') inside client-triggered routed RPC present on server", _ => { }, 5f);

                // Client RemoveGlobalKey("volundtest.b") leaves it present.
                ZoneSystem.instance.RemoveGlobalKey("volundtest.b");
                yield return ctx.WaitRealtime(2.2f);
                ctx.Assert(ZoneSystem.instance.GetGlobalKey("volundtest.b"), "client RemoveGlobalKey('volundtest.b') leaves it present on client");
                ServerReply stillB = null;
                yield return Ask(ctx, r => stillB = r, "key-op", "has", "volundtest.b");
                ctx.AssertEqual(stillB?.Bool("has"), true, "client RemoveGlobalKey('volundtest.b') leaves it present on server");

                // Server's removal removes it.
                yield return Ask(ctx, _ => { }, "key-op", "remove", "volundtest.b");
                yield return Waits.Until(ctx, () => !ZoneSystem.instance.GetGlobalKey("volundtest.b"), 5f,
                    "server RemoveGlobalKey('volundtest.b') removes it on client");
                yield return AskPoll(ctx, new[] { "key-op", "has", "volundtest.b" }, r => r.Bool("has") == false,
                    "server RemoveGlobalKey('volundtest.b') removes it on server", _ => { }, 5f);

                // Clean up remaining keys.
                yield return Ask(ctx, _ => { }, "key-op", "remove", "plain.a");
                yield return Ask(ctx, _ => { }, "key-op", "remove", "volundtest.c");
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, serverMark);
            CheckLocalLogsClean(ctx, localMark);
        }

        // ---------------------------------------------------------------- 16. server.records.oracle

        private static IEnumerator ServerOracle(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "oracle-" + token;
            string encScope = EncodedScope(ScopeSource(scopeName));
            string tag = "oracle-tag-" + token;
            long playerA = Player.m_localPlayer.GetPlayerID();
            long playerB = 7500000000001L;

            ServerReply st = null;
            yield return Ask(ctx, r => st = r, "status");
            if (st == null) yield break;
            long serverMark = st.Long("logMark") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                if (cs == null) yield break;

                yield return Ask(ctx, _ => { }, "apply", scopeName, Observe.Text(playerA), Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 1 }));
                yield return Ask(ctx, _ => { }, "apply-synth", scopeName, Observe.Text(playerB), Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 2 }));
                yield return Ask(ctx, _ => { }, "save");

                Vector3 near = ctx.HomePosition + new Vector3(6f, 0f, 0f);
                ServerReply ordReply = null, ord2Reply = null, veh = null;
                yield return Ask(ctx, r => ordReply = r, "create-obj", R(near.x), R(near.y), R(near.z), tag);
                yield return Ask(ctx, r => ord2Reply = r, "create-obj", R(near.x + 2f), R(near.y), R(near.z), tag);
                yield return Ask(ctx, r => veh = r, "vehicles");
                if (ordReply == null || ord2Reply == null || veh == null) yield break;
                if (!TryParseZdoId(ordReply.Text("id"), out var ordId) || !TryParseZdoId(ord2Reply.Text("id"), out var ord2Id)) yield break;

                var map = ParseVehicles(veh, encScope);
                ctx.Assert(map.ContainsKey(playerA) && map.ContainsKey(playerB), "server has both private vehicles A and B");
                if (ctx.Failed) yield break;
                var privA = map[playerA].Id;
                var privB = map[playerB].Id;
                var allPrivate = (veh.Text("ids") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => TryParseZdoId(s, out var id) ? id : ZDOID.None).Where(id => !id.IsNone()).ToList();
                var unusedId = new ZDOID(9999999L, 77777u);

                // Install scoped client observer on ZRoutedRpc.RPC_RoutedRPC.
                var harmony = new Harmony(ScenarioPlugin.Guid + ".records.oracle");
                var expected = new Dictionary<long, byte[]>();
                s_oracleIntercepted = new Dictionary<long, byte[]>();
                s_serverRoutedSeen = new List<(int, ZDOID, byte[])>();
                scope.Undo("remove client oracle RPC observer", () =>
                {
                    harmony.UnpatchSelf();
                    s_oracleIntercepted = null;
                    s_serverRoutedSeen = null;
                });
                harmony.Patch(RpcRoutedRpcMethod,
                    prefix: new HarmonyMethod(typeof(ServerRecordsScenarios), nameof(BeforeClientRpcRoutedRpc)));

                long myPeer = Peers.Local;
                long msgBase = 880000000L + (DateTime.UtcNow.Ticks & 0xFFFF);
                int oracleHash = OracleRpc.GetStableHashCode();
                int destroyHash = "DestroyZDO".GetStableHashCode();
                int requestHash = "RequestZDO".GetStableHashCode();
                int pingHash = PingRpc.GetStableHashCode();

                // Part 1: 3 routed calls targeted at itself (private ID, ordinary ID, unused ID).
                var targets = new[] { (privA, new byte[] { 1, 2, 3, 4 }), (ordId, new byte[] { 5, 6, 7, 8 }), (unusedId, new byte[] { 9, 10, 11, 12 }) };
                for (int i = 0; i < targets.Length; i++)
                {
                    long msgId = msgBase + i;
                    var p = new ZPackage();
                    p.Write(targets[i].Item2);
                    expected[msgId] = p.GetArray();
                    s_oracleIntercepted[msgId] = null;
                    SendRawRoutedRpc(msgId, myPeer, myPeer, targets[i].Item1, oracleHash, p);
                }

                // Part 2: 3 DestroyZDO lists targeted at itself, each naming 1000 candidate IDs including every private ID.
                for (int k = 0; k < 3; k++)
                {
                    long msgId = msgBase + 10 + k;
                    var candidates = new List<ZDOID>(1000);
                    candidates.AddRange(allPrivate);
                    candidates.Add(ordId);
                    uint pad = (uint)(10000 + k * 2000);
                    while (candidates.Count < 1000) candidates.Add(new ZDOID(8888888L + k, pad++));
                    var innerDestroy = BuildDestroyPackage(candidates);
                    var outerParams = new ZPackage();
                    ZRpc.Serialize(new object[] { innerDestroy }, ref outerParams);
                    expected[msgId] = outerParams.GetArray();
                    s_oracleIntercepted[msgId] = null;
                    SendRawRoutedRpc(msgId, myPeer, myPeer, ZDOID.None, destroyHash, outerParams);
                }

                yield return Waits.Until(ctx, () => expected.Keys.All(id => s_oracleIntercepted[id] != null), 10f,
                    "all 6 self-targeted routed calls returned from the server");
                foreach (var kv in expected)
                    ctx.Assert(BytesEqual(s_oracleIntercepted[kv.Key], kv.Value),
                        $"forwarded routed call msgId={kv.Key} returned byte-for-byte identical parameters");

                // Part 3a: server-originated DestroyZDO via ZDOMan.DestroyZDO on record A + control ordinary object.
                s_serverRoutedSeen.Clear();
                yield return Ask(ctx, _ => { }, "destroy-zdo", FormatZdoId(privA));
                yield return Ask(ctx, _ => { }, "destroy-zdo", FormatZdoId(ord2Id));
                yield return Waits.Until(ctx, () => s_serverRoutedSeen.Any(e => e.MethodHash == destroyHash && DestroyParamsContain(e.Params, ord2Id)),
                    6f, "positive control: server DestroyZDO for ordinary object reached client");
                yield return Waits.Never(ctx, () => s_serverRoutedSeen.Any(e => e.MethodHash == destroyHash && DestroyParamsContain(e.Params, privA)),
                    3f, "server-originated DestroyZDO for private record A never reaches client");

                // Part 3b: direct server-originated DestroyZDO (zeroes privateB), routed target privateB (dropped), RequestZDO privateB (dropped).
                s_serverRoutedSeen.Clear();
                yield return Ask(ctx, _ => { }, "send-server-routes", FormatZdoId(privB), FormatZdoId(ordId));
                yield return Waits.Until(ctx, () =>
                    s_serverRoutedSeen.Any(e => e.MethodHash == destroyHash && DestroyParamsContain(e.Params, ordId)) &&
                    s_serverRoutedSeen.Any(e => e.MethodHash == pingHash && e.Target == ordId) &&
                    s_serverRoutedSeen.Any(e => e.MethodHash == requestHash && RequestParamEquals(e.Params, ordId)),
                    6f, "positive controls: server-originated DestroyZDO, Ping and RequestZDO for ordinary object arrived");
                yield return Waits.Never(ctx, () =>
                    s_serverRoutedSeen.Any(e => e.MethodHash == destroyHash && DestroyParamsContain(e.Params, privB)) ||
                    s_serverRoutedSeen.Any(e => e.MethodHash == pingHash && e.Target == privB) ||
                    s_serverRoutedSeen.Any(e => e.MethodHash == requestHash && RequestParamEquals(e.Params, privB)),
                    3f, "server-originated DestroyZDO zeroes privateB, and server routed call / RequestZDO for privateB are dropped");

                // Verify the direct DestroyZDO packet specifically contained ZDOID.None where privB was placed.
                var directDestroy = s_serverRoutedSeen.FirstOrDefault(e => e.MethodHash == destroyHash && DestroyParamsContain(e.Params, ordId));
                ctx.Assert(directDestroy.Params != null && DestroyParamsContain(directDestroy.Params, ZDOID.None),
                    "server-originated DestroyZDO replaced private ID with ZDOID.None");

                // Repair A via save, then clean up A, B and ordinary fixtures.
                yield return Ask(ctx, _ => { }, "save");
                yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(playerA));
                yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(playerB));
                yield return Ask(ctx, _ => { }, "cleanup-tagged", tag);
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, serverMark);
            CheckLocalLogsClean(ctx, localMark);
        }

        private static bool DestroyParamsContain(byte[] rawParams, ZDOID target)
        {
            if (rawParams == null || rawParams.Length < 8) return false;
            try
            {
                var outer = new ZPackage(rawParams);
                var inner = outer.ReadPackage();
                int count = inner.ReadInt();
                for (int i = 0; i < count; i++)
                    if (inner.ReadZDOID() == target) return true;
            }
            catch { }
            return false;
        }

        private static bool RequestParamEquals(byte[] rawParams, ZDOID target)
        {
            if (rawParams == null || rawParams.Length < 12) return false;
            try
            {
                var pkg = new ZPackage(rawParams);
                return pkg.ReadZDOID() == target;
            }
            catch { return false; }
        }

        // ---------------------------------------------------------------- 17. server.records.save-cost (explicit)

        private static IEnumerator ServerSaveCost(TestContext ctx)
        {
            if (!HarnessMode.ClientOfServer) { ctx.Skip("needs a dedicated server"); yield break; }
            long localMark = s_log.Mark();
            var held = new List<string>();
            string scopeName = "cost-" + RunToken();
            string encScope = EncodedScope(ScopeSource(scopeName));

            ServerReply st = null;
            yield return Ask(ctx, r => st = r, "status");
            if (st == null) yield break;
            if (st.Bool("throwaway") != true)
            {
                ctx.Fail("save-cost grows the world to 1,000,000 objects and 128 MB of records; run on a throwaway server world (--throwaway-world)");
                yield break;
            }
            long serverMark = st.Long("logMark") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                if (cs == null) yield break;

                yield return Ask(ctx, _ => { }, "build-large-start", scopeName, "1000000");
                ServerReply built = null;
                yield return AskPoll(ctx, new[] { "build-large-poll" }, r => r.Bool("done") == true,
                    "large world (1,000,000 objects, 4,096 x 16 KB records with 1,024 grants, 4,096 latches) built",
                    r => built = r, 600f);
                if (built == null) yield break;
                ctx.AssertEqual(built.Text("error"), "", "large-world builder completed without error");
                ctx.Assert((built.Long("objects") ?? 0L) >= 1000000L, $"world holds >= 1,000,000 objects ({built.Long("objects")})");
                ctx.AssertEqual(built.Long("records"), 4096L, "4,096 records created");
                ctx.AssertEqual(built.Long("latches"), 4096L, "4,096 latches created");
                if (ctx.Failed) yield break;
                long samplePlayer = built.Long("samplePlayer") ?? 0L;

                // 1. First save.
                ServerReply sFirst = null;
                yield return Ask(ctx, r => sFirst = r, "save-measured");
                if (sFirst != null)
                    ctx.Log($"save-cost first save: {sFirst.Double("ms"):F2} ms, writes={sFirst.Long("writes")}, chunkBytes={sFirst.Long("chunkBytes")}");

                // 2. Unchanged save -> writes 0 vehicles.
                ServerReply sUnchanged = null;
                yield return Ask(ctx, r => sUnchanged = r, "save-measured");
                if (sUnchanged != null)
                {
                    ctx.Log($"save-cost unchanged save: {sUnchanged.Double("ms"):F2} ms, writes={sUnchanged.Long("writes")}, chunkBytes={sUnchanged.Long("chunkBytes")}");
                    ctx.AssertEqual(sUnchanged.Long("writes"), 0L, "unchanged save writes no vehicle");
                }

                // 3. One-grant save -> writes exactly 1 vehicle.
                var updated = new byte[16384];
                updated[0] = 0xAB;
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("result"), "Applied", "one-grant applied"),
                    "apply", scopeName, Observe.Text(samplePlayer), Guid.NewGuid().ToString("D"), Convert.ToBase64String(updated));
                ServerReply sOneGrant = null;
                yield return Ask(ctx, r => sOneGrant = r, "save-measured");
                if (sOneGrant != null)
                {
                    ctx.Log($"save-cost one-grant save: {sOneGrant.Double("ms"):F2} ms, writes={sOneGrant.Long("writes")}, chunkBytes={sOneGrant.Long("chunkBytes")}");
                    ctx.AssertEqual(sOneGrant.Long("writes"), 1L, "one-grant save writes exactly one vehicle");
                }

                // 4. One-tamper save (DestroyZDO from scenario 7) -> writes 1 vehicle and repairs it.
                ServerReply veh = null;
                yield return Ask(ctx, r => veh = r, "vehicles", encScope, Observe.Text(samplePlayer));
                var map = veh != null ? ParseVehicles(veh, encScope) : new Dictionary<long, VehicleInfo>();
                if (map.TryGetValue(samplePlayer, out var sampleVeh))
                {
                    ZRoutedRpc.instance.InvokeRoutedRPC(ServerPeer(), "DestroyZDO", BuildDestroyPackage(new[] { sampleVeh.Id }));
                    yield return ctx.WaitRealtime(0.5f);
                    ServerReply sTamper = null;
                    yield return Ask(ctx, r => sTamper = r, "save-measured");
                    if (sTamper != null)
                    {
                        ctx.Log($"save-cost one-tamper save: {sTamper.Double("ms"):F2} ms, writes={sTamper.Long("writes")}, chunkBytes={sTamper.Long("chunkBytes")}");
                        ctx.AssertEqual(sTamper.Long("writes"), 1L, "one-tamper save rewrites the tampered vehicle");
                    }
                    yield return AssertServerRead(ctx, scopeName, samplePlayer, 1025L, updated, "tampered record intact after repair");
                }
                else
                {
                    ctx.Fail($"could not locate sample record vehicle for player {samplePlayer} in Storage");
                }

                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, serverMark);
            CheckLocalLogsClean(ctx, localMark);
        }

        // ---------------------------------------------------------------- 18. server.records.fail-closed (explicit)

        private static IEnumerator ServerFailClosed(TestContext ctx)
        {
            if (!HarnessMode.ClientOfServer) { ctx.Skip("needs a dedicated server"); yield break; }
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "fail-" + token;
            string encScope = EncodedScope(ScopeSource(scopeName));
            long playerId = Player.m_localPlayer.GetPlayerID();

            // Exercise the 3 server filters that can be made to throw without library reflection (each in its own restart).
            foreach (string filter in new[] { "sync", "destroy", "route" })
            {
                using (var scope = Scope.Open(ctx))
                {
                    RecordScope cs = null;
                    yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                    if (cs == null) yield break;

                    yield return Ask(ctx, _ => { }, "apply", scopeName, Observe.Text(playerId),
                        Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 61 }));
                    yield return Ask(ctx, _ => { }, "save");

                    ServerReply stBefore = null, veh = null;
                    yield return Ask(ctx, r => stBefore = r, "status");
                    yield return Ask(ctx, r => veh = r, "vehicles", encScope, Observe.Text(playerId));
                    long faultMark = stBefore?.Long("logMark") ?? 0L;
                    var map = veh != null ? ParseVehicles(veh, encScope) : new Dictionary<long, VehicleInfo>();

                    ServerReply faulted = null;
                    yield return Ask(ctx, r => faulted = r, "fault-filter", filter);
                    if (faulted != null && faulted.Has("hold")) held.Add(faulted.Text("hold"));

                    // Wait for status to report Disabled.
                    yield return AskPoll(ctx, new[] { "status" }, r => r.Bool("usable") == false,
                        $"filter '{filter}' fault disables server-records", _ => { }, 10f);

                    ServerReply stAfter = null, logAfter = null;
                    yield return Ask(ctx, r => stAfter = r, "status");
                    yield return Ask(ctx, r => logAfter = r, "log-since", Observe.Text(faultMark), "replication filter fault");
                    if (stAfter != null)
                    {
                        ctx.AssertEqual(stAfter.Text("state"), ServiceState.Disabled.ToString(), $"filter '{filter}': status is Disabled");
                        ctx.AssertEqual(stAfter.Bool("peerUsable"), true, $"filter '{filter}': peer-channel stays usable");
                        ctx.AssertEqual(stAfter.Bool("clockUsable"), true, $"filter '{filter}': world-clock stays usable");
                    }
                    ctx.AssertEqual(logAfter?.Long("matchCount"), 1L, $"filter '{filter}': fault is logged once");

                    // Client must still hold 0 vehicles, and next peer send still works (control object replicates).
                    int clientVehicles = ObjectsById().Values.Count(z => z != null && z.GetPrefab() == VehicleHash);
                    ctx.AssertEqual(clientVehicles, 0, $"filter '{filter}': affected send omitted every private ID");
                    Vector3 near = ctx.HomePosition + new Vector3(5f, 0f, 0f);
                    ServerReply ctrl = null;
                    yield return Ask(ctx, r => ctrl = r, "create-obj", R(near.x), R(near.y), R(near.z), "fail-ctrl-" + filter);
                    if (ctrl != null && TryParseZdoId(ctrl.Text("id"), out var ctrlId))
                        yield return Waits.Until(ctx, () => ZDOMan.instance.GetZDO(ctrlId) != null, 10f,
                            $"filter '{filter}': next peer send runs normally");

                    // Even after the filter fault, the next save still repairs a tampered record (RecordService.cs:221-222).
                    if (map.TryGetValue(playerId, out var vInfo))
                    {
                        ZRoutedRpc.instance.InvokeRoutedRPC(ServerPeer(), "DestroyZDO", BuildDestroyPackage(new[] { vInfo.Id }));
                        yield return ctx.WaitRealtime(0.5f);
                        yield return Ask(ctx, _ => { }, "save");
                        ServerReply vehRepaired = null;
                        yield return Ask(ctx, r => vehRepaired = r, "vehicles", encScope, Observe.Text(playerId));
                        var repairedMap = vehRepaired != null ? ParseVehicles(vehRepaired, encScope) : new Dictionary<long, VehicleInfo>();
                        ctx.Assert(repairedMap.ContainsKey(playerId), $"filter '{filter}': next save still repairs a tampered record");
                    }

                    yield return Ask(ctx, _ => { }, "cleanup-tagged", "fail-ctrl-" + filter);
                    yield return ReleaseAll(ctx, held);
                }

                // Restart to restore healthy server-records before the next filter or cleanup.
                yield return RestartServer(ctx);
                if (ctx.Failed) yield break;
            }

            // Clean up test record in the healthy restarted server.
            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(playerId));
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }

            CheckLocalLogsClean(ctx, localMark);

            ctx.Fail("unmakeable parts of server.records.fail-closed: (1) Volund has no startup test flag to fail one filter hook installation; " +
                "(2) AllowDeserialize and FilterConnection cannot be made to throw without library reflection; " +
                "(3) no listen host with a remote client exists in Bench.Harness for bullets 3-4; " +
                "(4) bench.toml has no [names] second_world for host world switching (bullet 5)");
        }

        // ---------------------------------------------------------------- 19. server.records.log-flood

        private static IEnumerator ServerLogFlood(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string floodScope = "flood-" + token;
            string otherScope = "flood-other-" + token;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope os = null;
                yield return OpenBoth(ctx, scope, held, otherScope, s => os = s);
                if (os == null) yield break;
                yield return Ask(ctx, _ => { }, "apply", otherScope, "0", Guid.NewGuid().ToString("D"),
                    Convert.ToBase64String(new byte[] { 77 }));
                yield return ReleaseAll(ctx, held);
            }

            // Part 1: 20,000 empty vehicles + 20 x 60,000-byte undecodable + 3 pairs (6) conflicting latches = 20,026 set aside.
            yield return Ask(ctx, _ => { }, "arm-inject", "flood-full", floodScope, "0", "");
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope os = null;
                yield return OpenBoth(ctx, scope, held, otherScope, s => os = s);
                ServerReply ll = null;
                yield return Ask(ctx, r => ll = r, "load-log");
                if (ll != null)
                {
                    ctx.AssertEqual(ll.Bool("nonAscii"), false, "Part 1: every Volund load line is printable ASCII");
                    ctx.Assert((ll.Long("count") ?? 9999L) <= 1000L, $"Part 1: at most 1000 lines (got {ll.Long("count")})");
                    ctx.Assert((ll.Long("chars") ?? long.MaxValue) <= 1048576L, $"Part 1: total length <= 1,048,576 chars (got {ll.Long("chars")})");
                    ctx.Assert((ll.Text("first") ?? "").Contains("set aside 20026 saved objects"),
                        $"Part 1: first line names 20026 saved objects (got '{ll.Text("first")}')");
                    ctx.Assert((ll.Text("last") ?? "").Contains("the log limit of 1048576 bytes and 1000 lines per world load was reached"),
                        $"Part 1: last line is the log limit line (got '{ll.Text("last")}')");
                    ctx.AssertEqual(ll.Long("cutCount"), 0L, "Part 1: no line is cut by the byte limit");
                }
                yield return AssertServerRead(ctx, otherScope, 0L, 1L, new byte[] { 77 }, "Part 1: record in other scope loaded");
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }

            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;
            ServerReply llClean1 = null;
            yield return Ask(ctx, r => llClean1 = r, "load-log");
            ctx.AssertEqual(llClean1?.Long("count"), 0L, "Part 1: next save removed all 20,026 set-aside objects");

            // Part 2: only the 20 vehicles with 60,000-byte undecodable payloads -> hits byte limit.
            yield return Ask(ctx, _ => { }, "arm-inject", "flood-20x60k", floodScope, "0", "");
            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope os = null;
                yield return OpenBoth(ctx, scope, held, otherScope, s => os = s);
                ServerReply ll = null;
                yield return Ask(ctx, r => ll = r, "load-log");
                if (ll != null)
                {
                    ctx.AssertEqual(ll.Bool("nonAscii"), false, "Part 2: every Volund load line is printable ASCII");
                    ctx.Assert((ll.Long("count") ?? 9999L) <= 1000L, $"Part 2: at most 1000 lines (got {ll.Long("count")})");
                    ctx.Assert((ll.Long("chars") ?? long.MaxValue) <= 1048576L, $"Part 2: total length <= 1,048,576 chars (got {ll.Long("chars")})");
                    ctx.Assert((ll.Text("first") ?? "").Contains("set aside 20 saved objects"),
                        $"Part 2: first line names 20 saved objects (got '{ll.Text("first")}')");
                    ctx.Assert((ll.Long("full60kCount") ?? 0L) >= 1L,
                        $"Part 2: whole lines carry full 60,000-byte payload (count={ll.Long("full60kCount")})");
                    ctx.AssertEqual(ll.Long("cutCount"), 1L, "Part 2: next line ends with 'Cut at the per-load limit.'");
                    long cutLen = ll.Long("cutDecodedLen") ?? -1L;
                    ctx.Assert(cutLen > 0L && cutLen < 60000L, $"Part 2: cut line carries a proper prefix of its payload ({cutLen} bytes)");
                    ctx.Assert((ll.Text("last") ?? "").Contains("the log limit of 1048576 bytes and 1000 lines per world load was reached"),
                        $"Part 2: last line is the log limit line (got '{ll.Text("last")}')");
                }
                yield return AssertServerRead(ctx, otherScope, 0L, 1L, new byte[] { 77 }, "Part 2: record in other scope loaded");
                yield return Ask(ctx, _ => { }, "remove", otherScope, "0");
                yield return Ask(ctx, _ => { }, "save");
                yield return ReleaseAll(ctx, held);
            }

            yield return RestartServer(ctx);
            if (ctx.Failed) yield break;
            ServerReply llClean2 = null;
            yield return Ask(ctx, r => llClean2 = r, "load-log");
            ctx.AssertEqual(llClean2?.Long("count"), 0L, "Part 2: next save removed all 20 set-aside objects");

            yield return CheckServerLogsClean(ctx, 0L);
            CheckLocalLogsClean(ctx, localMark);
        }

        // ---------------------------------------------------------------- 20. server.records.world-version (explicit)

        private static IEnumerator ServerWorldVersion(TestContext ctx)
        {
            if (!HarnessMode.ClientOfServer) { ctx.Skip("needs a dedicated server"); yield break; }
            ctx.Fail("Valheim 1.0.32 ZDOMan.SaveChunk (server ZDOMan.cs:287) always writes world version 42; producing a save whose chunk header carries an earlier Version.World requires a prepared save or editing a save file, which the harness does not support");
            yield break;
        }

        // ---------------------------------------------------------------- 26. server.records.offline-grant

        private static IEnumerator ServerOfflineGrant(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "offline-" + token;
            string chName = "offline-ch-" + token;
            long myPlayer = Player.m_localPlayer.GetPlayerID();
            long unboundPlayer = myPlayer ^ 0x3C3C3C3CL;
            if (unboundPlayer == 0 || unboundPlayer == myPlayer) unboundPlayer = 7600000000077L;

            ServerReply st = null;
            yield return Ask(ctx, r => st = r, "status");
            if (st == null) yield break;
            long serverMark = st.Long("logMark") ?? 0L;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope cs = null;
                yield return OpenBoth(ctx, scope, held, scopeName, s => cs = s);
                ServerReply chOpen = null;
                yield return Ask(ctx, r => chOpen = r, "open-conn-channel", chName);
                if (chOpen != null && chOpen.Has("hold")) held.Add(chOpen.Text("hold"));
                var ch = scope.Add("offline conn channel", Channels.Open(ScopeSource(chName), 64, _ => { }));
                if (cs == null) yield break;

                // Write { 7 } at revision 1 and verify client can read it.
                yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("result"), "Applied", "rev 1 applied"),
                    "apply", scopeName, Observe.Text(myPlayer), Guid.NewGuid().ToString("D"), Convert.ToBase64String(new byte[] { 7 }));
                RecordView? own1 = null;
                yield return RequestOwnAsync(ctx, cs, (v, _) => own1 = v);
                ctx.Assert(own1.HasValue && own1.Value.Exists && own1.Value.Revision == 1 && BytesEqual(own1.Value.Bytes, new byte[] { 7 }),
                    "connected client reads { 7 } at revision 1");

                // Send a frame so server captures this connection's PeerConnection handle, then arm offline-grant job.
                ch.ToServer(new byte[] { 1 });
                yield return AskPoll(ctx, new[] { "conn-seen" }, r => r.Bool("valid") == true,
                    "server captured PeerConnection before disconnect", _ => { }, 10f);
                yield return Ask(ctx, _ => { }, "arm-offline", scopeName, Observe.Text(myPlayer), Observe.Text(unboundPlayer),
                    Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));

                // Disconnect and rejoin: server drops old peer and executes the offline grants while client is at the menu.
                cs.Dispose();
                ch.Dispose();
                yield return RejoinServer(ctx);
                if (ctx.Failed) yield break;

                // Poll offline job completion on the server.
                ServerReply off = null;
                yield return AskPoll(ctx, new[] { "offline-result" }, r => r.Bool("done") == true,
                    "server executed offline grants after peer disconnected", r => off = r, 15f);
                if (off != null)
                {
                    ctx.AssertEqual(off.Text("error"), "", "offline-grant job had no error");
                    ctx.AssertEqual(off.Bool("ranWhileOffline"), true, "offline grants ran only after the server dropped the connection");
                    ctx.AssertEqual(off.Text("subjectResult"), "Applied", "offline subject grant returned Applied");
                    ctx.AssertEqual(off.Long("rev"), 2L, "offline subject grant advanced record to revision 2");
                    ctx.Assert(BytesEqual(Convert.FromBase64String(off.Text("bytes") ?? ""), new byte[] { 8 }),
                        "offline subject grant wrote { 8 }");
                    ctx.AssertEqual(off.Text("oldConnResult"), "Refused", "old PeerConnection handle returned Refused");
                    ctx.AssertEqual(off.Bool("oldConnCallbackRan"), false, "old PeerConnection callback did not run");
                    ctx.AssertEqual(off.Text("unboundResult"), "Refused", "first grant for unbound offline character returned Refused");
                    ctx.AssertEqual(off.Bool("unboundCallbackRan"), false, "unbound offline character callback did not run");
                }

                // Reconnected with same account & character: RequestOwn returns Exists==true, { 8 }, rev 2.
                var cs2 = scope.Add("rejoined offline scope", ServerRecords.Register(ScopeSource(scopeName)));
                RecordView? own2 = null;
                yield return RequestOwnAsync(ctx, cs2, (v, _) => own2 = v);
                ctx.Assert(own2.HasValue && own2.Value.Exists, "after reconnect RequestOwn returns Exists == true");
                if (own2.HasValue)
                {
                    ctx.AssertEqual(own2.Value.Revision, 2L, "after reconnect RequestOwn returns revision 2");
                    ctx.Assert(BytesEqual(own2.Value.Bytes, new byte[] { 8 }), "after reconnect RequestOwn returns { 8 }");
                }

                yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(myPlayer));
                yield return ReleaseAll(ctx, held);
            }

            yield return CheckServerLogsClean(ctx, serverMark);
            CheckLocalLogsClean(ctx, localMark);
        }

        // ---------------------------------------------------------------- 27. server.records.remove (explicit)

        private static IEnumerator ServerRemove(TestContext ctx)
        {
            long localMark = s_log.Mark();
            var held = new List<string>();
            string token = RunToken();
            string scopeName = "remove-" + token;
            string encScope = EncodedScope(ScopeSource(scopeName));
            long myPlayer = Player.m_localPlayer.GetPlayerID();
            long otherHolder = myPlayer + 555L;
            var subject = RecordSubject.Character(myPlayer);
            bool dedicated = HarnessMode.ClientOfServer;

            long worldUid = ZNet.instance.GetWorldUID();
            long session = dedicated ? ServerPeer() : ZDOMan.GetSessionID();

            // ---- Part 1: save rev 2 + latch; Remove twice -> true, false; OwnChanged once; RequestOwn null; save & restart.
            using (var scope = Scope.Open(ctx))
            {
                RecordScope clientScope = null;
                if (dedicated)
                {
                    yield return OpenBoth(ctx, scope, held, scopeName, s => clientScope = s);
                }
                else
                {
                    clientScope = scope.Add("host remove scope", ServerRecords.Register(ScopeSource(scopeName)));
                }
                if (clientScope == null) yield break;

                var g1 = Guid.NewGuid();
                var g2 = Guid.NewGuid();
                if (dedicated)
                {
                    yield return Ask(ctx, _ => { }, "apply", scopeName, Observe.Text(myPlayer), g1.ToString("D"), Convert.ToBase64String(new byte[] { 1 }));
                    yield return Ask(ctx, _ => { }, "apply", scopeName, Observe.Text(myPlayer), g2.ToString("D"), Convert.ToBase64String(new byte[] { 2 }));
                    yield return Ask(ctx, r => ctx.AssertEqual(r?.Text("state"), "Latched", "latch committed"),
                        "latch", scopeName, "rem_latch", Observe.Text(myPlayer));
                    yield return Ask(ctx, _ => { }, "save");
                }
                else
                {
                    ctx.AssertEqual(clientScope.TryApply(subject, g1, _ => new byte[] { 1 }), RecordWrite.Applied, "host rev 1");
                    ctx.AssertEqual(clientScope.TryApply(subject, g2, _ => new byte[] { 2 }), RecordWrite.Applied, "host rev 2");
                    ctx.AssertEqual(clientScope.TryLatch("rem_latch", myPlayer).State, LatchState.Latched, "host latch committed");
                    ZNet.instance.Save(sync: true);
                }

                // Wait until client's OwnChanged settles past rev 2 before subscribing for the removal check.
                yield return ctx.WaitRealtime(0.5f);
                var changes = new List<RecordView>();
                scope.Subscribe("OwnChanged listener",
                    () => clientScope.OwnChanged += changes.Add,
                    () => clientScope.OwnChanged -= changes.Add);

                if (dedicated)
                {
                    ServerReply r1 = null, r2 = null, rd = null;
                    yield return Ask(ctx, r => r1 = r, "remove", scopeName, Observe.Text(myPlayer));
                    yield return Ask(ctx, r => r2 = r, "remove", scopeName, Observe.Text(myPlayer));
                    yield return Ask(ctx, r => rd = r, "read", scopeName, Observe.Text(myPlayer));
                    ctx.AssertEqual(r1?.Bool("removed"), true, "first Remove returns true");
                    ctx.AssertEqual(r2?.Bool("removed"), false, "second Remove returns false");
                    ctx.AssertEqual(rd?.Bool("found"), false, "TryRead returns false immediately on server");
                }
                else
                {
                    ctx.AssertEqual(clientScope.Remove(subject), true, "first Remove returns true");
                    ctx.AssertEqual(clientScope.Remove(subject), false, "second Remove returns false");
                    ctx.Assert(!clientScope.TryRead(subject, out _), "TryRead returns false immediately on host");
                }

                yield return Waits.Until(ctx, () => changes.Count >= 1, 5f, "OwnChanged receives removal notification");
                yield return Waits.Never(ctx, () => changes.Count > 1, 1f, "OwnChanged receives exactly one removal notification");
                if (changes.Count == 1)
                {
                    var rem = changes[0];
                    ctx.AssertEqual(rem.Subject, subject, "removal Subject matches");
                    ctx.AssertEqual(rem.WorldUid, worldUid, "removal WorldUid matches");
                    ctx.AssertEqual(rem.Session, session, "removal Session matches");
                    ctx.AssertEqual(rem.Exists, false, "removal Exists == false");
                    ctx.AssertEqual(rem.Revision, 0L, "removal Revision == 0");
                    ctx.AssertEqual(rem.Bytes.Length, 0, "removal Bytes is empty");
                }

                RecordView? nextOwn = new RecordView();
                yield return RequestOwnAsync(ctx, clientScope, (v, _) => nextOwn = v);
                ctx.Assert(!nextOwn.HasValue, "next RequestOwn after removal returns null");

                if (dedicated)
                {
                    yield return Ask(ctx, _ => { }, "save");
                    yield return ReleaseAll(ctx, held);
                }
            }

            // Save and restart / reload the world.
            if (dedicated) yield return RestartServer(ctx);
            else yield return ReloadLocalHost(ctx, saveOnLogout: true);
            if (ctx.Failed) yield break;

            using (var scope = Scope.Open(ctx))
            {
                RecordScope clientScope = null;
                if (dedicated) yield return OpenBoth(ctx, scope, held, scopeName, s => clientScope = s);
                else clientScope = scope.Add("reloaded host remove scope", ServerRecords.Register(ScopeSource(scopeName)));
                if (clientScope == null) yield break;
                if (!dedicated) yield return Waits.Until(ctx, () => clientScope.Ready, 10f, "reloaded host scope ready");

                if (dedicated)
                {
                    ServerReply rd = null, veh = null, lat = null;
                    yield return Ask(ctx, r => rd = r, "read", scopeName, Observe.Text(myPlayer));
                    yield return Ask(ctx, r => veh = r, "vehicles", encScope, Observe.Text(myPlayer));
                    yield return Ask(ctx, r => lat = r, "latch", scopeName, "rem_latch", Observe.Text(otherHolder));
                    ctx.AssertEqual(rd?.Bool("found"), false, "after restart TryRead still returns false");
                    ctx.Assert(veh != null && !ParseVehicles(veh, encScope).ContainsKey(myPlayer),
                        "after restart character backing object is absent from Storage sector");
                    ctx.AssertEqual(lat?.Text("state"), "AlreadyLatched", "after restart latch is still committed");
                    ctx.AssertEqual(lat?.Long("holder"), myPlayer, "after restart latch holder is unchanged");
                }
                else
                {
                    ctx.Assert(!clientScope.TryRead(subject, out _), "after reload TryRead still returns false");
                    int backing = VehiclesInStorage().Count(v =>
                        v.GetString(ScopeKey, "") == encScope && v.GetString(LatchKey, "") == "" && v.GetLong(PlayerKey, 0L) == myPlayer);
                    ctx.AssertEqual(backing, 0, "after reload character backing object is absent from Storage sector");
                    var lat = clientScope.TryLatch("rem_latch", otherHolder);
                    ctx.AssertEqual(lat.State, LatchState.AlreadyLatched, "after reload latch is still committed");
                    ctx.AssertEqual(lat.Holder, myPlayer, "after reload latch holder is unchanged");
                }

                // ---- Part 2: remove rev 2 record and reapply one of its old grant IDs before the next update.
                var oldGrant = Guid.NewGuid();
                var secondGrant = Guid.NewGuid();
                if (dedicated)
                {
                    yield return Ask(ctx, _ => { }, "apply", scopeName, Observe.Text(myPlayer), oldGrant.ToString("D"), Convert.ToBase64String(new byte[] { 10 }));
                    yield return Ask(ctx, _ => { }, "apply", scopeName, Observe.Text(myPlayer), secondGrant.ToString("D"), Convert.ToBase64String(new byte[] { 20 }));
                }
                else
                {
                    clientScope.TryApply(subject, oldGrant, _ => new byte[] { 10 });
                    clientScope.TryApply(subject, secondGrant, _ => new byte[] { 20 });
                }
                yield return ctx.WaitRealtime(0.5f);

                var events = new List<RecordView>();
                scope.Subscribe("OwnChanged remove+reapply",
                    () => clientScope.OwnChanged += events.Add,
                    () => clientScope.OwnChanged -= events.Add);

                if (dedicated)
                {
                    ServerReply rr = null;
                    yield return Ask(ctx, r => rr = r, "remove-and-reapply", scopeName, Observe.Text(myPlayer),
                        oldGrant.ToString("D"), Convert.ToBase64String(new byte[] { 30 }));
                    ctx.AssertEqual(rr?.Bool("removed"), true, "same-frame Remove returned true");
                    ctx.AssertEqual(rr?.Text("result"), "Applied", "same-frame reapply of old grant ID returned Applied");
                }
                else
                {
                    ctx.AssertEqual(clientScope.Remove(subject), true, "same-frame Remove returned true");
                    ctx.AssertEqual(clientScope.TryApply(subject, oldGrant, _ => new byte[] { 30 }), RecordWrite.Applied,
                        "same-frame reapply of old grant ID returned Applied");
                }

                yield return Waits.Until(ctx, () => events.Count >= 2, 5f,
                    "OwnChanged received removal then replacement rev 1");
                yield return Waits.Never(ctx, () => events.Count > 2, 1f, "no extra OwnChanged event");
                if (events.Count == 2)
                {
                    ctx.AssertEqual(events[0].Exists, false, "first event is removal (Exists == false)");
                    ctx.AssertEqual(events[0].Revision, 0L, "first event has revision 0");
                    ctx.AssertEqual(events[0].Bytes.Length, 0, "first event has empty bytes");
                    ctx.AssertEqual(events[1].Exists, true, "second event is replacement (Exists == true)");
                    ctx.AssertEqual(events[1].Revision, 1L, "second event has revision 1");
                    ctx.Assert(BytesEqual(events[1].Bytes, new byte[] { 30 }), "second event carries new bytes { 30 }");
                }

                if (dedicated)
                {
                    yield return Ask(ctx, _ => { }, "remove", scopeName, Observe.Text(myPlayer));
                    yield return Ask(ctx, _ => { }, "save");
                    yield return ReleaseAll(ctx, held);
                }
                else
                {
                    clientScope.Remove(subject);
                    ZNet.instance.Save(sync: true);
                }
            }

            if (dedicated) yield return CheckServerLogsClean(ctx, 0L);
            CheckLocalLogsClean(ctx, localMark);

            ctx.Fail("restoring the save made before removal to verify revision 2 returns requires a harness backup/restore action on the throwaway world, which Bench.Harness does not offer");
        }
    }
}
