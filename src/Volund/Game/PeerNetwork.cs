using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;
using Volund.Registry;
using Volund.Registry.Dependencies;
using D = Volund.Registry.Dependencies.NetDependencies;

namespace Volund
{
    /// <summary>Connections in the current world. All operations run on the game thread.</summary>
    public static class Peers
    {
        /// <summary>True on the world server, including a local host.</summary>
        public static bool IsServer => Game.PeerNetwork.Instance.Available && Game.PeerNetwork.Instance.Protocol.IsServer;
        /// <summary>Local session ID, or zero outside a world.</summary>
        public static long Local => Game.PeerNetwork.Instance.Available ? Game.PeerNetwork.Instance.Protocol.Local : 0;
        /// <summary>Direct connections that announced the matching channel protocol.</summary>
        public static IReadOnlyList<long> Ready => Game.PeerNetwork.Instance.Available ? Game.PeerNetwork.Instance.Protocol.Ready : Array.Empty<long>();
        /// <summary>A connection became available for channels. Delivered during Volund Update.</summary>
        public static event Action<PeerConnection> Joined
        {
            add => Game.PeerNetwork.Instance.Protocol.Listen(true, value, true);
            remove => Game.PeerNetwork.Instance.Protocol.Listen(true, value, false);
        }
        /// <summary>A matching connection left.</summary>
        public static event Action<PeerConnection> Left
        {
            add => Game.PeerNetwork.Instance.Protocol.Listen(false, value, true);
            remove => Game.PeerNetwork.Instance.Protocol.Listen(false, value, false);
        }
        /// <summary>Look up the socket identity and client reports for a live remote connection on the server.</summary>
        public static bool TryIdentify(long peer, out PeerIdentity who)
        {
            PeerIdentity value = default;
            bool found = ServiceGate.Run(ServiceNames.PeerChannel, "reading peer identity",
                () => Game.PeerNetwork.Instance.Identify(peer, out value), false);
            who = value;
            return found;
        }
        /// <summary>Read identity only while this observed server-side connection still owns its route.</summary>
        public static bool TryIdentify(PeerConnection connection, out PeerIdentity who)
        {
            who = default;
            var network = Game.PeerNetwork.Instance;
            return network.Protocol.IsCurrent(connection) && network.HasRoute(connection.Peer) && TryIdentify(connection.Peer, out who);
        }
        /// <summary>Use the game's admin check. On backends that take the list ID from the client, this answer has the same assurance as the game's own admin system.
        /// While the <c>admin-list-guard</c> service is not usable, every remote peer's answer is false; the host's own stays true.
        /// A number that names a live remote connection is that connection's answer, never the host's; a number two live
        /// connections share answers false.</summary>
        public static bool IsAdmin(long peer) => Game.PeerNetwork.Instance.IsAdmin(peer);
        /// <summary>The admin answer for this connection while it is current on this machine: the host's own handle answers
        /// for the host, a remote handle for that connection only.</summary>
        public static bool IsAdmin(PeerConnection connection) => Game.PeerNetwork.Instance.IsAdmin(connection);
        /// <summary>Ask about this connection. The callback receives null after five real seconds without a reply.</summary>
        public static void AskAdmin(Action<bool?> answered)
        {
            Api.Require(ServiceNames.PeerChannel);
            Game.PeerNetwork.Instance.Protocol.AskAdmin(answered);
        }
        /// <summary>Get a session-scoped key, or an empty key when unavailable.</summary>
        public static ObjectKey KeyOf(ZNetView view) => ServiceGate.Run(ServiceNames.PeerChannel, "reading view key", () => Game.PeerNetwork.KeyOf(view), default);
        /// <inheritdoc cref="KeyOf(ZNetView)"/>
        public static ObjectKey KeyOf(Character character) => ServiceGate.Run(ServiceNames.PeerChannel, "reading character key", () => Game.PeerNetwork.KeyOf(character), default);
        /// <inheritdoc cref="KeyOf(ZNetView)"/>
        public static ObjectKey KeyOf(ItemDrop drop) => ServiceGate.Run(ServiceNames.PeerChannel, "reading item key", () => Game.PeerNetwork.KeyOf(drop), default);
    }

    /// <summary>Named byte channels. Register the same source and size on each participating machine.</summary>
    public static class Channels
    {
        /// <summary>Open one channel for this source. Dispose before reusing its name.</summary>
        public static Channel Open(Source owner, int maxBytes, Action<ChannelMessage> received)
        {
            Api.Require(ServiceNames.PeerChannel);
            return Game.PeerNetwork.Instance.Protocol.Open(owner, maxBytes, received);
        }
    }
}

namespace Volund.Game
{
    internal static class AdminListGuard
    {
        private static readonly GameMethod<Func<ZNet, bool>> Server = Bind.Method<Func<ZNet, bool>>(D.Server);
        internal static void Install()
        {
            Hooks.Prefix(ServiceCatalog.AdminListGuard, D.AdminList, typeof(AdminListGuard).GetMethod(nameof(AllowList), BindingFlags.NonPublic | BindingFlags.Static));
        }

        private static bool AllowList(ZNet __instance) => ServiceGate.Run(ServiceNames.AdminListGuard,
            "checking incoming admin list", () => !Server.Call(__instance), true);

    }

    // A hot unload can remove the plugin component before its next Update.
    internal sealed class PeerQueryCancellation : UnityEngine.MonoBehaviour
    {
        internal PeerProtocol Protocol;
        private void Update()
        {
            Protocol.ExpireQueries();
            if (!Protocol.HasQueries) Destroy(gameObject);
        }
    }

    internal sealed class PeerNetwork : IPeerTransport
    {
        internal static PeerNetwork Instance { get; private set; } = new PeerNetwork();
        internal readonly PeerProtocol Protocol;
        private const string Rpc = "Volund.PeerChannel";
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Dictionary<long, ZRpc> connected = new Dictionary<long, ZRpc>();
        private readonly List<long> departed = new List<long>();
        private ZNet world;
        private double reportAfter;
        private readonly GameStaticGetter<ZNet> net = Bind.StaticGetter<ZNet>(PresentationDependencies.Net);
        private readonly GameMethod<Func<ZNet, bool>> server = Bind.Method<Func<ZNet, bool>>(D.Server);
        private readonly GameMethod<Func<ZNet, List<ZNetPeer>>> peers = Bind.Method<Func<ZNet, List<ZNetPeer>>>(BodyDependencies.Peers);
        private readonly GameMethod<Func<ZNetPeer, bool>> ready = Bind.Method<Func<ZNetPeer, bool>>(D.Ready);
        private readonly GameField<ZNetPeer, ZRpc> rpc = Bind.Field<ZNetPeer, ZRpc>(BodyDependencies.Connection);
        private readonly GameField<ZNetPeer, long> id = Bind.Field<ZNetPeer, long>(BodyDependencies.PeerId);
        private readonly GameStaticField<OnlineBackendType> backend = Bind.StaticField<OnlineBackendType>(D.Backend);
        private readonly GameStaticField<OnlineBackendType> steamBackend = Bind.StaticField<OnlineBackendType>(D.SteamBackend);
        private readonly GameMethod<Func<ZSteamSocket, string>> steamHost = Bind.Method<Func<ZSteamSocket, string>>(D.SteamHost);
        private readonly GameField<ZNetPeer, ISocket> socket = Bind.Field<ZNetPeer, ISocket>(D.Socket);
        private readonly GameField<ZNetPeer, long> player = Bind.Field<ZNetPeer, long>(D.Player);
        private readonly GameField<ZNetPeer, ZDOID> character = Bind.Field<ZNetPeer, ZDOID>(BodyDependencies.PeerCharacter);
        private readonly GameMethod<Func<ISocket, int>> queueSize = Bind.Method<Func<ISocket, int>>(D.QueueSize);
        private readonly GameMethod<Func<ZPlayFabSocket, string>> playFabHost = Bind.Method<Func<ZPlayFabSocket, string>>(D.PlayFabHost);
        private readonly GameMethod<Func<ISocket, string>> host = Bind.Method<Func<ISocket, string>>(D.Host);
        private readonly GameMethod<Func<ZNet, string, bool>> admin = Bind.Method<Func<ZNet, string, bool>>(D.Admin);
        private readonly GameMethod<Action<ZRpc, string, object[]>> invoke = Bind.Method<Action<ZRpc, string, object[]>>(D.Invoke);
        private readonly GameMethod<Func<ZPackage, byte[]>> bytes = Bind.Method<Func<ZPackage, byte[]>>(D.Bytes);
        private readonly GameMethod<Func<ZPackage, int>> size = Bind.Method<Func<ZPackage, int>>(D.Size);
        private static readonly GameProperty<long> KeyUser = Bind.Property<long>(D.KeyUser);
        private static readonly GameProperty<uint> KeyId = Bind.Property<uint>(D.KeyId);
        private static readonly GameField<Character, ZNetView> CharacterView = Bind.Field<Character, ZNetView>(MotionDependencies.NView);
        private static readonly GameField<ItemDrop, ZNetView> DropView = Bind.Field<ItemDrop, ZNetView>(D.DropView);
        private static readonly GameMethod<Func<ZNetView, ZDO>> ViewRecord = Bind.Method<Func<ZNetView, ZDO>>(BodyDependencies.ViewData);
        private static readonly GameField<ZDO, ZDOID> RecordId = Bind.Field<ZDO, ZDOID>(LooseDependencies.Identity);
        private Action<ZRpc, string, Action<ZRpc, ZPackage>> register;
        private Func<byte[], ZPackage> package;

        private PeerNetwork()
        {
            Protocol = new PeerProtocol(this, Callbacks.Guard);
            readyId = p => id.Get(p);
            isReady = p => ready.Call(p);
        }
        public double Now => clock.Elapsed.TotalSeconds;
        public bool Available => ReferenceEquals(this, Instance) && Api.IsUsable(ServiceNames.PeerChannel);
        public void Warn(string error) => VolundPlugin.Warn("peer-channel: " + error);

        internal static void Install()
        {
            Instance.register = Bind.GenericMethod<Action<ZRpc, string, Action<ZRpc, ZPackage>>, ZPackage>(D.RpcRegister).Call;
            Instance.package = Bind.Constructor<byte[], ZPackage>(D.Package);
        }

        internal static void Stop(bool quitting)
        {
            var old = Instance;
            Instance = new PeerNetwork();
            old.ReportDrops(force: true);
            old.Protocol.Shutdown();
            if (!quitting && old.Protocol.HasQueries)
            {
                var pending = new UnityEngine.GameObject("Volund peer query cancellation");
                UnityEngine.Object.DontDestroyOnLoad(pending);
                pending.AddComponent<PeerQueryCancellation>().Protocol = old.Protocol;
            }
        }

        internal void Tick()
        {
            var current = net.Get();
            if (!ReferenceEquals(world, current))
            {
                connected.Clear();
                Protocol.Reset();
                world = current;
            }
            if (world != null)
            {
                Protocol.Local = BodyPeers.Local;
                bool isServer = server.Call(world);
                Protocol.Server = BodyPeers.Server(world, isServer);
                var list = peers.Call(world);
                // No copy or closure per frame: only departed connections are collected.
                departed.Clear();
                foreach (var pair in connected)
                {
                    bool live = false;
                    foreach (var p in list)
                        if (id.Get(p) == pair.Key && ReferenceEquals(rpc.Get(p), pair.Value)) { live = true; break; }
                    if (!live) departed.Add(pair.Key);
                }
                foreach (long peer in departed)
                {
                    connected.Remove(peer);
                    Protocol.Disconnect(peer);
                }
                if (ambiguity.Count != 0) ambiguity.Keep(o => list.Contains((ZNetPeer)o) && ready.Call((ZNetPeer)o));
                foreach (var peer in list)
                {
                    if (!ready.Call(peer)) continue;
                    long number = id.Get(peer);
                    if ((!isServer && number != Protocol.Server) || connected.ContainsKey(number)) continue;
                    // The game refuses a joining peer that claims the server's own ID; the channel never makes one ready.
                    if (isServer && number == Protocol.Local) { Protocol.Connect(number); continue; }
                    var connection = rpc.Get(peer);
                    connected.Add(number, connection);
                    register(connection, Rpc, (actual, pkg) => ServiceGate.TryRun(ServiceNames.PeerChannel, "receiving frame", () =>
                    {
                        if (Available && connected.TryGetValue(number, out var live) && ReferenceEquals(live, actual) &&
                            ReferenceEquals(net.Get(), world) && ReferenceEquals(BodyPeers.Route(world, number), actual) &&
                            Protocol.Admit(number, size.Call(pkg))) Protocol.Receive(number, bytes.Call(pkg));
                    }));
                    Protocol.Connect(number);
                }
            }
            Protocol.Update();
            ReportDrops(force: false);
        }

        private void ReportDrops(bool force)
        {
            var check = VolundPlugin.Check;
            if (check?.Report != null && (check.Report.PeerRateDrops != Protocol.RateDrops || check.Report.RelayDrops != Protocol.RelayDrops || check.Report.SuppressedWarnings != Protocol.SuppressedWarnings) && (force || Now >= reportAfter))
            {
                check.Report.PeerRateDrops = Protocol.RateDrops;
                check.Report.RelayDrops = Protocol.RelayDrops;
                check.Report.SuppressedWarnings = Protocol.SuppressedWarnings;
                check.Write();
                reportAfter = Now + 10;
            }
        }

        public bool Transmit(long peer, byte[] frame)
        {
            return ServiceGate.Run(ServiceNames.PeerChannel, "sending frame", () =>
            {
                if (world == null || !ReferenceEquals(net.Get(), world) || !connected.TryGetValue(peer, out var connection) ||
                    !ReferenceEquals(BodyPeers.Route(world, peer), connection)) return false;
                invoke.Call(connection, Rpc, new object[] { package(frame) });
                return true;
            }, false);
        }

        internal bool Identify(long peer, out PeerIdentity identity)
        {
            identity = default;
            var p = FindReady(peer);
            if (p == null) return false;
            var transport = socket.Get(p);
            string gameUser = transport is ZPlayFabSocket crossplay ? playFabHost.Call(crossplay) : host.Call(transport);
            var steam = transport as ZSteamSocket;
            var kind = steam != null && backend.Get() == steamBackend.Get() ? PeerBackend.Steam :
                transport is ZPlayFabSocket ? PeerBackend.PlayFab : PeerBackend.Other;
            identity = new PeerIdentity(peer, steam == null ? "" : steamHost.Call(steam), gameUser, kind, player.Get(p), Key(character.Get(p)));
            return true;
        }

        private bool InServerWorld => Protocol.IsServer && world != null && ReferenceEquals(net.Get(), world);

        // The one ready connection holding this number; none while two hold it, which is named in the log once per pair.
        private ZNetPeer FindReady(long number)
        {
            if (!InServerWorld) return null;
            var unique = PeerIds.Unique(peers.Call(world), number, readyId, isReady, out var first, out var second);
            if (second != null && ambiguity.First(first, second))
                VolundPlugin.Warn(PeerIds.AmbiguityLine(number, Describe(first), Describe(second)));
            return unique;
        }
        private readonly AmbiguityLog ambiguity = new AmbiguityLog();
        private Func<ZNetPeer, long> readyId;
        private Func<ZNetPeer, bool> isReady;
        private string Describe(ZNetPeer p)
        {
            var transport = socket.Get(p);
            string list = transport is ZPlayFabSocket crossplay ? playFabHost.Call(crossplay) : host.Call(transport);
            return PeerIds.Identity(transport is ZSteamSocket steam ? steamHost.Call(steam) : "", list);
        }

        internal bool HasRoute(long number) => ServiceGate.Run(ServiceNames.PeerChannel, "checking connection generation", () =>
            world != null && connected.TryGetValue(number, out var actual) && ReferenceEquals(BodyPeers.Route(world, number), actual), false);

        public int QueuedBytes(long peer) => ServiceGate.Run(ServiceNames.PeerChannel, "checking outbound socket queue", () =>
        {
            var connection = FindReady(peer);
            return connection == null ? 0 : queueSize.Call(socket.Get(connection));
        }, int.MaxValue);

        // A remote connection's answer, behind Peers.IsAdmin and the server's reply to AskAdmin. Never the host's own.
        public bool Admin(long peer) => ServiceGate.Run(ServiceNames.PeerChannel, "checking peer admin", () =>
        {
            var connection = FindReady(peer);
            return AdminAnswers.Decide(false, Api.IsUsable(ServiceNames.AdminListGuard),
                connection != null && admin.Call(world, host.Call(socket.Get(connection))));
        }, false);

        // The host answers for itself only on its own server world.
        public bool HostAdmin() => ServiceGate.Run(ServiceNames.PeerChannel, "checking host admin", () => InServerWorld, false);

        // A number naming any live remote connection is answered for that connection; only a number naming none can be the host.
        internal bool IsAdmin(long peer) => ServiceGate.Run(ServiceNames.PeerChannel, "checking peer admin", () =>
            Protocol.HasLink(peer) || HasReady(peer) ? Admin(peer) : peer == Protocol.Local && HostAdmin(), false);

        internal bool IsAdmin(PeerConnection connection) =>
            Protocol.IsLocalHandle(connection) ? HostAdmin() : Protocol.IsCurrent(connection) && HasRoute(connection.Peer) && Admin(connection.Peer);

        private bool HasReady(long number)
        {
            if (!InServerWorld) return false;
            PeerIds.Unique(peers.Call(world), number, readyId, isReady, out var first, out _);
            return first != null;
        }

        internal PeerIdentity LocalIdentity()
        {
            ZDOID character = default;
            long player = 0;
            if (!UnityEngine.Application.isBatchMode && world != null) BodyPeers.Identify(world, Protocol.Local, out character, out player);
            return new PeerIdentity(Protocol.Local, "", "", PeerBackend.Other, player, Key(character));
        }
        internal static ObjectKey Key(ZDOID key) => new ObjectKey(KeyUser.Get(key), KeyId.Get(key));
        internal static ObjectKey KeyOf(Character c) => c == null ? default : KeyOf(CharacterView.Get(c));
        internal static ObjectKey KeyOf(ItemDrop drop) => drop == null ? default : KeyOf(DropView.Get(drop));
        internal static ObjectKey KeyOf(ZNetView view)
        {
            var data = view == null ? null : ViewRecord.Call(view);
            return data == null ? default : Key(RecordId.Get(data));
        }
    }
}
