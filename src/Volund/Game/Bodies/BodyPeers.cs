using System;
using D = Volund.Registry.Dependencies.BodyDependencies;

namespace Volund.Game
{
    /// <summary>Experimental. Connection identities for a protocol coordinating owned bodies.
    /// All lookups are scoped to the caller's current network session.</summary>
    public static class BodyPeers
    {
        private static readonly GameMethod<Func<ZNet, long, ZNetPeer>> Peer = Bind.Method<Func<ZNet, long, ZNetPeer>>(D.Peer);
        private static readonly GameMethod<Func<ZNet, System.Collections.Generic.List<ZNetPeer>>> Peers = Bind.Method<Func<ZNet, System.Collections.Generic.List<ZNetPeer>>>(D.Peers);
        private static readonly GameMethod<Func<ZNet, ZNetPeer>> ServerPeer = Bind.Method<Func<ZNet, ZNetPeer>>(D.ServerPeer);
        private static readonly GameMethod<Func<long>> LocalPeer = Bind.Method<Func<long>>(D.LocalPeer);
        private static readonly GameField<ZNetPeer, long> PeerId = Bind.Field<ZNetPeer, long>(D.PeerId);
        private static readonly GameField<ZNetPeer, ZRpc> Connection = Bind.Field<ZNetPeer, ZRpc>(D.Connection);
        private static readonly GameField<ZNetPeer, ZDOID> PeerCharacter = Bind.Field<ZNetPeer, ZDOID>(D.PeerCharacter);
        private static readonly GameAccessor<ZNet, ZDOID> LocalCharacter = Bind.Accessor<ZNet, ZDOID>(D.LocalCharacter);
        private static readonly GameProperty<long> Creator = Bind.Property<long>(Registry.Dependencies.NetDependencies.KeyUser);

        /// <summary>The current local authority id.</summary>
        public static long Local => LocalPeer.Call();

        /// <summary>The server connection id, or zero before the connection is ready.</summary>
        public static long Server(ZNet net, bool localServer)
        {
            if (localServer) return Local;
            var peer = ServerPeer.Call(net);
            return peer == null ? 0 : PeerId.Get(peer);
        }

        /// <summary>Number of connections, including peers still completing their handshake.</summary>
        public static int Count(ZNet net) => Peers.Call(net).Count;

        /// <summary>Identifies the connection at this index. Zero means that the peer is still joining.</summary>
        public static long At(ZNet net, int index, out ZRpc rpc)
        {
            var peer = Peers.Call(net)[index];
            rpc = Connection.Get(peer);
            return PeerId.Get(peer);
        }

        /// <summary>Returns the current direct connection to the named peer, or null after disconnection.</summary>
        public static ZRpc Route(ZNet net, long id)
        {
            var peer = Peer.Call(net, id);
            return peer == null ? null : Connection.Get(peer);
        }

        /// <summary>Look up the character reported by the connection currently using this Volund peer ID. The player ID is
        /// read only from a character that this connection both created and owns now; a character it took over through
        /// replicated ownership gives 0.
        /// Use an ID from <see cref="ChannelMessage.Sender"/> or <see cref="PeerConnection"/>.
        /// Never pass a routed call's sender because the game forwards it unchecked.
        /// Use <see cref="Volund.Peers.TryIdentify(PeerConnection, out PeerIdentity)"/> for a safe lookup
        /// that rejects a replacement connection.</summary>
        public static bool Identify(ZNet net, long sender, out ZDOID character, out long playerId)
        {
            var peer = Peer.Call(net, sender);
            character = sender == Local ? LocalCharacter.Get(net) : peer == null ? default : PeerCharacter.Get(peer);
            // A client's session ID creates every object it spawns, so its own character's creator is this sender.
            playerId = Creator.Get(character) == sender && BodyWorld.CurrentOwner(character) == sender
                ? BodyWorld.CharacterIdentity(character) : 0;
            return playerId != 0;
        }
    }
}
