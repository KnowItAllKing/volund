using System;
using Volund.Contracts;
using Volund.Control;

namespace Volund
{
    /// <summary>Network backend for a live connection.</summary>
    public enum PeerBackend
    {
        /// <summary>Other or unknown socket.</summary>
        Other,
        /// <summary>Steamworks socket.</summary>
        Steam,
        /// <summary>PlayFab crossplay socket.</summary>
        PlayFab
    }

    /// <summary>A direct connection generation local to this endpoint.</summary>
    public readonly struct PeerConnection
    {
        internal PeerConnection(long peer, long generation, object scope) { Peer = peer; Generation = generation; Scope = scope; }
        internal object Scope { get; }
        /// <summary>Peer-selected ID, reusable after departure.</summary>
        public long Peer { get; }
        /// <summary>Local generation distinguishing successive connections.</summary>
        public long Generation { get; }
    }

    /// <summary>Identity fields for one connection on the server.</summary>
    public readonly struct PeerIdentity
    {
        internal PeerIdentity(long peer, string socketUser, string gameUser, PeerBackend backend, long player, ObjectKey character)
        {
            Peer = peer;
            platformUser = socketUser ?? "";
            ReportedPlatformUser = gameUser ?? "";
            Backend = backend;
            ReportedPlayerId = player;
            ReportedCharacter = character;
        }
        /// <summary>Peer ID of the live connection.</summary>
        public long Peer { get; }
        /// <summary>Platform ID bound to the socket, or empty when unavailable.</summary>
        public string PlatformUser => platformUser ?? "";
        private readonly string platformUser;
        /// <summary>ID used by the game's lists. Crossplay clients report this ID.</summary>
        public string ReportedPlatformUser { get; }
        /// <summary>Transport backend. A refused Steam ticket-check request sends game error 8 before readiness; PlayFab authentication can still be pending.</summary>
        public PeerBackend Backend { get; }
        /// <summary>Last player ID reported by this client.</summary>
        public long ReportedPlayerId { get; }
        /// <summary>Last character key reported by this client.</summary>
        public ObjectKey ReportedCharacter { get; }
    }

    /// <summary>The result of submitting a message to the local transport.</summary>
    public enum SendResult
    {
        /// <summary>Submitted to the connection.</summary>
        Sent,
        /// <summary>Scheduled for the next update.</summary>
        Queued,
        /// <summary>No connection to the destination.</summary>
        NotConnected,
        /// <summary>The peer has not announced a matching version.</summary>
        NoPeerSupport,
        /// <summary>The channel limit was exceeded.</summary>
        TooLarge,
        /// <summary>The sender's budget was exhausted.</summary>
        RateLimited,
        /// <summary>The channel or requested operation is unavailable.</summary>
        Unavailable,
        /// <summary>Some broadcast destinations accepted the frame and others failed.</summary>
        Partial
    }

    /// <summary>A delivered application message.</summary>
    public readonly struct ChannelMessage
    {
        internal ChannelMessage(long sender, bool server, byte[] payload)
        { Sender = sender; FromServer = server; Payload = payload; }
        /// <summary>Original sender, stamped by the server for relayed messages.</summary>
        public long Sender { get; }
        /// <summary>True when the server originated the message.</summary>
        public bool FromServer { get; }
        /// <summary>Bytes owned by the recipient.</summary>
        public byte[] Payload { get; }
    }

    /// <summary>A source-keyed registration. Use on the game thread.</summary>
    public sealed class Channel : IDisposable
    {
        internal readonly Net.PeerProtocol Protocol;
        internal readonly string Key;
        internal readonly int Maximum;
        internal readonly ConsumerAction<ChannelMessage> Handler;
        internal Channel(Net.PeerProtocol protocol, string key, int maximum, Action<ChannelMessage> handler)
        {
            Protocol = protocol; Key = key; Maximum = maximum;
            Handler = new ConsumerAction<ChannelMessage>(handler);
        }
        /// <summary>Send to the world server.</summary>
        public SendResult ToServer(byte[] payload) => Protocol.Send(this, Protocol.Server, payload);
        /// <summary>Send to a peer through the world server.</summary>
        public SendResult ToPeer(long peer, byte[] payload) => Protocol.Send(this, peer, payload);
        /// <summary>Send only if the observed connection generation is still live on this endpoint.</summary>
        public SendResult ToPeer(PeerConnection connection, byte[] payload) =>
            Protocol.IsCurrent(connection) ? ToPeer(connection.Peer, payload) : SendResult.NotConnected;
        /// <summary>Send from the server to each matching remote connection.</summary>
        public SendResult ToAll(byte[] payload) => Protocol.Broadcast(this, payload);
        /// <summary>Attempt all ready destinations and return each local submission result keyed by peer ID.</summary>
        public SendResult ToAll(byte[] payload, out System.Collections.Generic.IReadOnlyDictionary<long, SendResult> destinations)
        {
            var results = new System.Collections.Generic.Dictionary<long, SendResult>();
            destinations = new System.Collections.ObjectModel.ReadOnlyDictionary<long, SendResult>(results);
            return Protocol.Broadcast(this, payload, results);
        }
        /// <summary>Close this registration.</summary>
        public void Dispose() => Protocol.Close(this);
    }
}
