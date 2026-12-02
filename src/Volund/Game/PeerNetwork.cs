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
        /// <summary>Look up the socket identity and client reports for a live remote connection on the server.</summary>
        public static bool TryIdentify(long peer, out PeerIdentity who)
        {
            PeerIdentity value = default;
            bool found = ServiceGate.Run(ServiceNames.PeerChannel, "reading peer identity",
                () => Game.PeerNetwork.Instance.Identify(peer, out value), false);
            who = value;
            return found;
        }
        /// <summary>Use the game's admin check. On backends that take the list ID from the client, this answer has the same assurance as the game's own admin system.</summary>
        public static bool IsAdmin(long peer) => Game.PeerNetwork.Instance.Admin(peer);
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
    internal sealed class PeerNetwork : IPeerTransport
    {
        internal static PeerNetwork Instance { get; private set; } = new PeerNetwork();
        internal readonly PeerProtocol Protocol;
        private const string Rpc = "Volund.PeerChannel";
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Dictionary<long, ZRpc> connected = new Dictionary<long, ZRpc>();
        private ZNet world;
        private double reportAfter;
        private readonly GameStaticGetter<ZNet> net = Bind.StaticGetter<ZNet>(PresentationDependencies.Net);
        private readonly GameMethod<Func<ZNet, bool>> server = Bind.Method<Func<ZNet, bool>>(D.Server);
        private readonly GameMethod<Func<ZNet, List<ZNetPeer>>> peers = Bind.Method<Func<ZNet, List<ZNetPeer>>>(BodyDependencies.Peers);
        private readonly GameMethod<Func<ZNetPeer, bool>> ready = Bind.Method<Func<ZNetPeer, bool>>(D.Ready);
        private readonly GameField<ZNetPeer, ZRpc> rpc = Bind.Field<ZNetPeer, ZRpc>(BodyDependencies.Connection);
        private readonly GameField<ZNetPeer, long> id = Bind.Field<ZNetPeer, long>(BodyDependencies.PeerId);
        private readonly GameStaticField<OnlineBackendType> backend = Bind.StaticField<OnlineBackendType>(D.Backend);
        private readonly GameField<ZNetPeer, ISocket> socket = Bind.Field<ZNetPeer, ISocket>(D.Socket);
        private readonly GameField<ZNetPeer, long> player = Bind.Field<ZNetPeer, long>(D.Player);
        private readonly GameField<ZNetPeer, ZDOID> character = Bind.Field<ZNetPeer, ZDOID>(BodyDependencies.PeerCharacter);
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

        private PeerNetwork() => Protocol = new PeerProtocol(this, Callbacks.Guard);
        public double Now => clock.Elapsed.TotalSeconds;
        public bool Available => ReferenceEquals(this, Instance) && Api.IsUsable(ServiceNames.PeerChannel);
        public void Warn(string error) => VolundPlugin.Warn("peer-channel: " + error);

        internal static void Install()
        {
            Instance.register = Bind.GenericMethod<Action<ZRpc, string, Action<ZRpc, ZPackage>>, ZPackage>(D.RpcRegister).Call;
            Instance.package = Bind.Constructor<byte[], ZPackage>(D.Package);
            Hooks.Prefix(ServiceCatalog.PeerChannel, D.AdminList, typeof(PeerNetwork).GetMethod(nameof(AllowList), BindingFlags.NonPublic | BindingFlags.Static));
        }

        private static bool AllowList(ZNet __instance) => ServiceGate.Run(ServiceNames.PeerChannel,
            "checking incoming admin list", () => !Instance.server.Call(__instance), true);

        internal static void Stop()
        {
            var old = Instance;
            Instance = new PeerNetwork();
            old.ReportDrops(force: true);
            old.Protocol.Shutdown();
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
                foreach (long peer in connected.Keys.ToArray())
                {
                    if (list.Any(p => id.Get(p) == peer && ReferenceEquals(rpc.Get(p), connected[peer]))) continue;
                    connected.Remove(peer);
                    Protocol.Disconnect(peer);
                }
                foreach (var peer in list)
                {
                    if (!ready.Call(peer)) continue;
                    long number = id.Get(peer);
                    if ((!isServer && number != Protocol.Server) || connected.ContainsKey(number)) continue;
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
            if (check?.Report != null && check.Report.PeerRateDrops != Protocol.RateDrops && (force || Now >= reportAfter))
            {
                check.Report.PeerRateDrops = Protocol.RateDrops;
                check.Write();
                reportAfter = Now + 1;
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

        internal bool SupportsClock(ZNet current, ZNetPeer peer) => Available && ReferenceEquals(world, current) &&
            connected.TryGetValue(Protocol.Server, out var connection) && ReferenceEquals(connection, rpc.Get(peer)) &&
            Protocol.Supports(Protocol.Server);

        internal bool Identify(long peer, out PeerIdentity identity)
        {
            identity = default;
            var p = FindReady(peer);
            if (p == null) return false;
            var transport = socket.Get(p);
            string gameUser = host.Call(transport);
            bool steam = transport is ZSteamSocket;
            bool ticketAccepted = steam && backend.Get() == OnlineBackendType.Steamworks;
            identity = new PeerIdentity(peer, steam ? gameUser : "", gameUser, ticketAccepted, player.Get(p), Key(character.Get(p)));
            return true;
        }

        private bool InServerWorld => Protocol.IsServer && world != null && ReferenceEquals(net.Get(), world);

        private ZNetPeer FindReady(long number) => InServerWorld
            ? peers.Call(world).Find(candidate => id.Get(candidate) == number && ready.Call(candidate))
            : null;

        public bool Admin(long peer) => ServiceGate.Run(ServiceNames.PeerChannel, "checking peer admin", () =>
        {
            if (InServerWorld && peer == Protocol.Local) return true;
            var connection = FindReady(peer);
            return connection != null && admin.Call(world, host.Call(socket.Get(connection)));
        }, false);

        private static ObjectKey Key(ZDOID key) => new ObjectKey(KeyUser.Get(key), KeyId.Get(key));
        internal static ObjectKey KeyOf(Character c) => c == null ? default : KeyOf(CharacterView.Get(c));
        internal static ObjectKey KeyOf(ItemDrop drop) => drop == null ? default : KeyOf(DropView.Get(drop));
        internal static ObjectKey KeyOf(ZNetView view)
        {
            var data = view == null ? null : ViewRecord.Call(view);
            return data == null ? default : Key(RecordId.Get(data));
        }
    }
}
