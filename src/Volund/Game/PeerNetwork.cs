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
        /// <summary>True on the world server, including a local host. False while the peer channel is unavailable.</summary>
        public static bool IsServer => Game.PeerNetwork.Instance.Available && Game.PeerNetwork.Instance.Protocol.IsServer;
        /// <summary>Local session ID, or zero outside a world or while the peer channel is unavailable.</summary>
        public static long Local => Game.PeerNetwork.Instance.Available ? Game.PeerNetwork.Instance.Protocol.Local : 0;
        /// <summary>Direct connections that announced the matching channel protocol. One whose socket has closed stays listed until
        /// <see cref="Left"/>. Empty while the peer channel is unavailable.</summary>
        public static IReadOnlyList<long> Ready => Game.PeerNetwork.Instance.Available ? Game.PeerNetwork.Instance.Protocol.Ready : Array.Empty<long>();
        /// <summary>True when this machine may send to <paramref name="peer"/> now, with its current connection: itself (on a
        /// client, once its server connection is ready); a direct connection that announced the matching protocol; on a
        /// client, another client only once the server has told this client that client joined, a round trip after both are
        /// ready on the server. A send to that client before then returns <see cref="SendResult.NoPeerSupport"/>, or
        /// <see cref="SendResult.NotConnected"/> while this client has no server connection. A connection whose socket has
        /// closed answers true until <see cref="Left"/>, but a send to it returns <see cref="SendResult.NotConnected"/>.
        /// False, with a default connection, when the peer channel is unavailable.</summary>
        public static bool TryConnection(long peer, out PeerConnection connection)
        {
            connection = default;
            return Game.PeerNetwork.Instance.Available && Game.PeerNetwork.Instance.Protocol.TryConnection(peer, out connection);
        }
        /// <summary>A connection became available for channels: a direct connection, or on a client another client the
        /// server announced. Delivered during Volund Update, so the connection may have left already; a send on it then
        /// returns <see cref="SendResult.NotConnected"/>. When the peer ID of a live connection changes, the new ID joins
        /// a second after the old one left.</summary>
        public static event Action<PeerConnection> Joined
        {
            add => Game.PeerNetwork.Instance.Protocol.Listen(true, value, true);
            remove => Game.PeerNetwork.Instance.Protocol.Listen(true, value, false);
        }
        /// <summary>A matching connection left, including another client the server reported gone, or its peer ID changed.
        /// Delivered during Volund Update. A connection whose socket has closed leaves once the game has removed it; until
        /// then sends to it return <see cref="SendResult.NotConnected"/>.</summary>
        public static event Action<PeerConnection> Left
        {
            add => Game.PeerNetwork.Instance.Protocol.Listen(false, value, true);
            remove => Game.PeerNetwork.Instance.Protocol.Listen(false, value, false);
        }
        /// <summary>On the server, a ready remote connection's identity changed: the values <see cref="TryIdentify(PeerConnection, out PeerIdentity)"/>
        /// gives now differ from the last ones raised for that connection, in practice <see cref="PeerIdentity.ReportedPlayerId"/>
        /// and <see cref="PeerIdentity.ReportedCharacter"/> on a join, a death, a respawn or a relog. Delivered during Volund
        /// Update. Each ready connection is read once a second, so a change that lasts less than a second can be missed and
        /// only the latest identity is reported. A connection raises nothing until a reading has a non-zero
        /// <c>ReportedPlayerId</c>; from then on every change a reading finds is raised, including to 0 and back. So the first emission per
        /// connection carries a non-zero sampled ID. A 0 means no character that the connection created and owns is
        /// currently reporting a non-zero ID: usually the player is between characters, but it also happens without a
        /// respawn when the character's ownership moves to another connection. While the ID is 0 the event can fire more
        /// than once, because the character's key can arrive before its ID; treat every event with ID 0 the same way.
        /// Nothing is raised on a client, at <see cref="Left"/>, or for a connection that has left. A subscriber sees
        /// nothing for a connection already ready when it subscribed until that connection's next change, so when
        /// subscribing read <see cref="TryIdentify(PeerConnection, out PeerIdentity)"/> once for each connection in
        /// <see cref="Ready"/> and take those with a non-zero <c>ReportedPlayerId</c>. That read can overlap an emission,
        /// so a subscriber can see the same identity twice: make the handling safe to repeat. A subscriber that joins
        /// after a connection's first emission can get a 0 as its first event for that connection.</summary>
        public static event Action<PeerConnection, PeerIdentity> IdentityChanged
        {
            add => Game.PeerNetwork.Instance.Protocol.ListenIdentity(value, true);
            remove => Game.PeerNetwork.Instance.Protocol.ListenIdentity(value, false);
        }
        /// <summary>This machine's peer-channel counters since Volund loaded, read live with no allocation: the values the
        /// self-check report records (which it writes at most once a minute when only they change, and once more when Volund unloads). On a client, that
        /// client's own counts.</summary>
        public static PeerChannelCounters Counters => Game.PeerNetwork.Instance.Protocol.Counters;
        /// <summary>Look up the socket identity and client reports for a live remote connection on the server. False on a
        /// client, for this machine's own ID, until the game has finished the connection's handshake, and once the
        /// connection's socket has closed, even before <see cref="Left"/>.</summary>
        public static bool TryIdentify(long peer, out PeerIdentity who)
        {
            PeerIdentity value = default;
            bool found = ServiceGate.Run(ServiceNames.PeerChannel, "reading peer identity",
                () => Game.PeerNetwork.Instance.Identify(peer, out value), false);
            who = value;
            return found;
        }
        /// <summary>Read identity only while this observed server-side connection still owns its route and its socket is
        /// open.</summary>
        public static bool TryIdentify(PeerConnection connection, out PeerIdentity who)
        {
            who = default;
            var network = Game.PeerNetwork.Instance;
            return network.Protocol.IsCurrent(connection) && network.HasRoute(connection.Peer) && TryIdentify(connection.Peer, out who);
        }
        /// <summary>Use the game's admin check. On backends that take the list ID from the client, this answer has the same assurance as the game's own admin system.
        /// While the <c>admin-list-guard</c> service is unavailable, remote answers are false. A connection whose socket
        /// has closed answers false. This machine's own ID
        /// answers true only on a server with a local player. Use a Volund ID from <see cref="ChannelMessage.Sender"/>
        /// or <see cref="PeerConnection"/>. Never pass a routed call's sender because the game forwards it unchecked.
        /// The <see cref="IsAdmin(PeerConnection)"/> overload is safe against peer ID reuse.</summary>
        public static bool IsAdmin(long peer) => Game.PeerNetwork.Instance.IsAdmin(peer);
        /// <summary>The admin answer for this connection while it is current on this machine: the server's own handle
        /// answers true, also on a dedicated server, where <see cref="IsAdmin(long)"/> answers false for its own ID; a
        /// remote handle answers for that connection only.</summary>
        public static bool IsAdmin(PeerConnection connection) => Game.PeerNetwork.Instance.IsAdmin(connection);
        /// <summary>Ask the server whether this machine is an admin. The callback runs on a later Volund update with the
        /// answer, or with null when none came within five real seconds, the session changed or Volund shut down. On the
        /// server the answer is true. <paramref name="answered"/> must not be null. Throws
        /// <see cref="ServiceUnavailableException"/> while the peer channel is unusable.</summary>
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
        /// <summary>Open one channel for this source. The channel is named by the source's GUID and name; priority is
        /// ignored. Throws <see cref="ServiceUnavailableException"/> while the peer channel is unusable,
        /// <see cref="System.ArgumentException"/> when that name is already open or too long for the
        /// 512-byte channel key, and <see cref="System.ArgumentOutOfRangeException"/> when <paramref name="maxBytes"/> is
        /// outside 0 to 8,192. Opened inside a Volund callback, it receives from when the callback returns. Dispose before
        /// reusing its name.</summary>
        public static Channel Open(Source owner, int maxBytes, Action<ChannelMessage> received)
        {
            Api.Require(ServiceNames.PeerChannel);
            return Game.PeerNetwork.Instance.Protocol.Open(owner, maxBytes, received);
        }
        /// <summary>Open one channel for this source with optional kept-send settings. The channel is named by the source's
        /// GUID and name; priority is ignored. Throws <see cref="ServiceUnavailableException"/> while the peer channel is
        /// unusable, <see cref="System.ArgumentException"/> when that name is already open or too long for the 512-byte
        /// channel key, and <see cref="System.ArgumentOutOfRangeException"/> when <paramref name="maxBytes"/> is outside 0 to
        /// 8,192. Opened inside a Volund callback, it receives from when the callback returns. Dispose before reusing its
        /// name.</summary>
        public static Channel Open(Source owner, int maxBytes, Action<ChannelMessage> received, ChannelOptions options)
        {
            Api.Require(ServiceNames.PeerChannel);
            return Game.PeerNetwork.Instance.Protocol.Open(owner, maxBytes, received, options);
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

    internal sealed class PeerQueryCancellation : UnityEngine.MonoBehaviour
    {
        internal PeerProtocol Protocol;
        private void Update()
        {
            Protocol.ExpireQueries();
            if (!Protocol.HasQueries) Destroy(gameObject);
        }
    }

    internal sealed class PeerNetwork : IPeerTransport, IPeerIdentities
    {
        internal static PeerNetwork Instance { get; private set; } = new PeerNetwork();
        internal readonly PeerProtocol Protocol;
        private const string Rpc = "Volund.PeerChannel";
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly PeerTable<ZNetPeer, ZRpc> connected;
        private ZNet world;
        private readonly GameStaticGetter<ZNet> net = Bind.StaticGetter<ZNet>(PresentationDependencies.Net);
        private readonly GameMethod<Func<ZNet, bool>> server = Bind.Method<Func<ZNet, bool>>(D.Server);
        private readonly GameMethod<Func<ZNet, List<ZNetPeer>>> peers = Bind.Method<Func<ZNet, List<ZNetPeer>>>(BodyDependencies.Peers);
        private readonly GameMethod<Func<ZNetPeer, bool>> ready = Bind.Method<Func<ZNetPeer, bool>>(D.Ready);
        private readonly GameMethod<Func<ZRpc, bool>> open = Bind.Method<Func<ZRpc, bool>>(D.RpcConnected);
        private readonly GameField<ZNetPeer, ZRpc> rpc = Bind.Field<ZNetPeer, ZRpc>(BodyDependencies.Connection);
        private readonly GameField<ZNetPeer, long> id = Bind.Field<ZNetPeer, long>(BodyDependencies.PeerId);
        private readonly GameStaticField<Player> localPlayer = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private readonly GameStaticField<OnlineBackendType> backend = Bind.StaticField<OnlineBackendType>(D.Backend);
        private readonly GameStaticField<OnlineBackendType> steamBackend = Bind.StaticField<OnlineBackendType>(D.SteamBackend);
        private readonly GameMethod<Func<ZSteamSocket, string>> steamHost = Bind.Method<Func<ZSteamSocket, string>>(D.SteamHost);
        private readonly GameField<ZNetPeer, ISocket> socket = Bind.Field<ZNetPeer, ISocket>(D.Socket);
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
            connected = new PeerTable<ZNetPeer, ZRpc>(p => ready.Call(p), c => open.Call(c), p => id.Get(p), p => rpc.Get(p), Link);
        }
        public double Now => clock.Elapsed.TotalSeconds;
        public bool Available => ReferenceEquals(this, Instance) && Api.IsUsable(ServiceNames.PeerChannel);
        public void Warn(string error) => VolundPlugin.Warn("peer-channel: " + error);

        internal static void Install()
        {
            Instance.register = Bind.GenericMethod<Action<ZRpc, string, Action<ZRpc, ZPackage>>, ZPackage>(D.RpcRegister).Call;
            Instance.package = Bind.Constructor<byte[], ZPackage>(D.Package);
            SyncPeer.Resolve();
            SyncPeerId.Resolve();
            Hooks.Prefix(ServiceCatalog.PeerChannel, D.ObjectSync,
                typeof(PeerNetwork).GetMethod(nameof(BeforeObjectSync), BindingFlags.NonPublic | BindingFlags.Static));
        }

        private static readonly GameField<ZDOMan.ZDOPeer, ZNetPeer> SyncPeer = Bind.Field<ZDOMan.ZDOPeer, ZNetPeer>(D.SyncPeer);
        private static readonly GameField<ZNetPeer, long> SyncPeerId = Bind.Field<ZNetPeer, long>(BodyDependencies.PeerId);
        private static readonly Func<ZDOMan.ZDOPeer, long> PeerOf = p => SyncPeerId.Get(SyncPeer.Get(p));
        private static readonly ObjectSyncFlush SyncFlush = new ObjectSyncFlush(ServiceGate.Degrader(ServiceNames.PeerChannel, D.ObjectSync.Id));
        private static void BeforeObjectSync(ZDOMan.ZDOPeer __0) => SyncFlush.Before(Instance.Protocol, PeerOf, __0);

        internal static void Stop(bool quitting)
        {
            var old = Instance;
            Instance = new PeerNetwork();
            old.Protocol.Shutdown(notifyDrops: true);
            old.ReportDrops(force: true);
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
                Protocol.Server = Protocol.ServerNumber(BodyPeers.Server(world, isServer), isServer);
                connected.Reconcile(peers.Call(world), isServer, Protocol);
            }
            Protocol.Update();
            ReportDrops(force: false);
        }

        private void Link(long number, ZRpc connection) =>
            register(connection, Rpc, (actual, pkg) => ServiceGate.TryRun(ServiceNames.PeerChannel, "receiving frame", () =>
            {
                if (Available && connected.TryGet(number, out var live) && ReferenceEquals(live, actual) &&
                    ReferenceEquals(net.Get(), world) && ReferenceEquals(BodyPeers.Route(world, number), actual) &&
                    Protocol.Admit(number, size.Call(pkg))) Protocol.Receive(number, bytes.Call(pkg));
            }));

        private void ReportDrops(bool force)
        {
            var check = VolundPlugin.Check;
            check?.PeerCounters(Protocol.Counters, Now, force);
        }

        public bool Transmit(long peer, byte[] frame)
        {
            return ServiceGate.Run(ServiceNames.PeerChannel, "sending frame", () =>
            {
                if (world == null || !ReferenceEquals(net.Get(), world) || !connected.TryGetOpen(peer, out var connection) ||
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
            identity = Identify(p);
            return true;
        }

        bool IPeerIdentities.Identify(long peer, out PeerIdentity who) => Peers.TryIdentify(peer, out who);

        internal PeerIdentity[] ConnectedCharacters() =>
            ServiceGate.Run(ServiceNames.PeerChannel, "reading connected character identities", () =>
            {
                var current = net.Get();
                return current != null && server.Call(current)
                    ? peers.Call(current).Where(p => connected.IsReadyAndOpen(p)).Select(Identify).ToArray()
                    : null;
            }, null);

        private PeerIdentity Identify(ZNetPeer p)
        {
            var transport = socket.Get(p);
            string gameUser = transport is ZPlayFabSocket crossplay ? playFabHost.Call(crossplay) : host.Call(transport);
            var steam = transport as ZSteamSocket;
            var kind = steam != null && backend.Get() == steamBackend.Get() ? PeerBackend.Steam :
                transport is ZPlayFabSocket ? PeerBackend.PlayFab : PeerBackend.Other;
            BodyPeers.Identify(net.Get(), id.Get(p), out _, out long reported);
            return new PeerIdentity(id.Get(p), steam == null ? "" : steamHost.Call(steam), gameUser, kind, reported, Key(character.Get(p)));
        }

        private bool InServerWorld => Protocol.IsServer && world != null && ReferenceEquals(net.Get(), world);

        private ZNetPeer FindReady(long number) => InServerWorld
            ? peers.Call(world).Find(candidate => id.Get(candidate) == number && connected.IsReadyAndOpen(candidate))
            : null;

        internal bool HasRoute(long number) => ServiceGate.Run(ServiceNames.PeerChannel, "checking connection generation", () =>
            world != null && connected.TryGetOpen(number, out var actual) && ReferenceEquals(BodyPeers.Route(world, number), actual), false);

        public int QueuedBytes(long peer) => ServiceGate.Run(ServiceNames.PeerChannel, "checking outbound socket queue", () =>
        {
            var connection = FindReady(peer);
            return connection == null ? 0 : queueSize.Call(socket.Get(connection));
        }, int.MaxValue);

        public bool Admin(long peer) => ServiceGate.Run(ServiceNames.PeerChannel, "checking peer admin", () =>
        {
            var connection = FindReady(peer);
            return AdminAnswers.Decide(false, Api.IsUsable(ServiceNames.AdminListGuard),
                connection != null && admin.Call(world, host.Call(socket.Get(connection))));
        }, false);

        public bool HostAdmin() => ServiceGate.Run(ServiceNames.PeerChannel, "checking host admin", () => InServerWorld, false);

        internal bool IsAdmin(long peer) => ServiceGate.Run(ServiceNames.PeerChannel, "checking peer admin", () =>
            peer == Protocol.Local
                ? InServerWorld && MotionDependencies.LocalPlayer.Resolved != null && localPlayer.Get() != null
                : Admin(peer), false);

        internal bool IsAdmin(PeerConnection connection) =>
            Protocol.IsLocalHandle(connection) ? HostAdmin() : Protocol.IsCurrent(connection) && HasRoute(connection.Peer) && Admin(connection.Peer);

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
