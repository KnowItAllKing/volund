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

    /// <summary>Identifies one peer connection as observed by this endpoint.</summary>
    public readonly struct PeerConnection : IEquatable<PeerConnection>
    {
        internal PeerConnection(long peer, long generation, object scope) { Peer = peer; Generation = generation; Scope = scope; }
        internal object Scope { get; }
        /// <inheritdoc/>
        public bool Equals(PeerConnection other) => ReferenceEquals(Scope, other.Scope) && Peer == other.Peer && Generation == other.Generation;
        /// <inheritdoc/>
        public override bool Equals(object value) => value is PeerConnection other && Equals(other);
        /// <inheritdoc/>
        public override int GetHashCode() => HashCode.Combine(Scope, Peer, Generation);
        /// <summary>Compare scoped connection identities.</summary>
        public static bool operator ==(PeerConnection a, PeerConnection b) => a.Equals(b);
        /// <summary>Compare scoped connection identities.</summary>
        public static bool operator !=(PeerConnection a, PeerConnection b) => !a.Equals(b);
        /// <summary>Peer-selected ID, reusable after departure.</summary>
        public long Peer { get; }
        /// <summary>Local generation distinguishing successive connections.</summary>
        public long Generation { get; }
    }

    /// <summary>Identity fields for one connection on the server.</summary>
    public readonly struct PeerIdentity : IEquatable<PeerIdentity>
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
        /// <summary>Equal when every field is equal. Two identities of one peer differ once the client reports something new.</summary>
        public bool Equals(PeerIdentity other) => Peer == other.Peer && PlatformUser == other.PlatformUser &&
            (ReportedPlatformUser ?? "") == (other.ReportedPlatformUser ?? "") && Backend == other.Backend &&
            ReportedPlayerId == other.ReportedPlayerId && ReportedCharacter == other.ReportedCharacter;
        /// <inheritdoc/>
        public override bool Equals(object value) => value is PeerIdentity other && Equals(other);
        /// <inheritdoc/>
        public override int GetHashCode() => HashCode.Combine(Peer, PlatformUser, ReportedPlatformUser ?? "", Backend, ReportedPlayerId, ReportedCharacter);
        /// <summary>Compare two identities field by field.</summary>
        public static bool operator ==(PeerIdentity a, PeerIdentity b) => a.Equals(b);
        /// <summary>Compare two identities field by field.</summary>
        public static bool operator !=(PeerIdentity a, PeerIdentity b) => !a.Equals(b);
    }

    /// <summary>The result of submitting a message to the local transport.</summary>
    public enum SendResult
    {
        /// <summary>Submitted to the connection.</summary>
        Sent,
        /// <summary>Scheduled for the next update, or kept for transmission once outbound queue room returns.</summary>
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
        internal ChannelMessage(PeerConnection connection, bool server, byte[] payload)
        { Connection = connection; Sender = connection.Peer; FromServer = server; Payload = payload; }
        /// <summary>Connection handle of the original sender on the receiving endpoint.</summary>
        public PeerConnection Connection { get; }
        /// <summary>Original sender, stamped by the server for relayed messages.</summary>
        public long Sender { get; }
        /// <summary>True when the server originated the message.</summary>
        public bool FromServer { get; }
        /// <summary>Bytes owned by the recipient.</summary>
        public byte[] Payload { get; }
    }

    /// <summary>Reason a kept server-to-client frame was dropped before transmission.</summary>
    public enum KeptDropReason
    {
        /// <summary>The frame's deadline expired before the outbound socket queue had room.</summary>
        Expired,
        /// <summary>The destination connection left or was replaced before transmission.</summary>
        Disconnected,
        /// <summary>The channel was disposed before transmission.</summary>
        ChannelClosed,
        /// <summary>The server session reset or shut down before transmission.</summary>
        SessionEnded
    }

    /// <summary>A kept server-to-client frame that was dropped before transmission.</summary>
    public readonly struct KeptSendDrop
    {
        internal KeptSendDrop(PeerConnection connection, byte[] payload, KeptDropReason reason)
        { Connection = connection; Payload = payload; Reason = reason; }
        /// <summary>Destination connection generation the frame was bound to.</summary>
        public PeerConnection Connection { get; }
        /// <summary>Independent copy of the payload that was not sent.</summary>
        public byte[] Payload { get; }
        /// <summary>Why the kept frame was dropped.</summary>
        public KeptDropReason Reason { get; }
    }

    /// <summary>Optional settings when opening a channel.</summary>
    public sealed class ChannelOptions
    {
        /// <summary>Maximum allowed deadline in seconds for a kept server-to-client frame.</summary>
        public const double MaxKeepSeconds = 30;
        /// <summary>Maximum kept frames held per destination connection across consumer channels.</summary>
        public const int MaxKeptFramesPerConnection = 64;
        /// <summary>Maximum kept frame bytes held per destination connection across consumer channels.</summary>
        public const int MaxKeptBytesPerConnection = 65536;
        /// <summary>Keep direct server-to-client frames refused only for socket queue room for up to this many monotonic seconds.
        /// Zero (the default) disables keeping. A positive value must be finite and at most <see cref="MaxKeepSeconds"/>.</summary>
        public double KeepSeconds { get; set; }
        private ConsumerAction<KeptSendDrop> dropped;
        internal ConsumerAction<KeptSendDrop> Dropped => dropped;
        /// <summary>Optional callback invoked inside Volund's callback guard when a kept frame on this channel is dropped.
        /// Drop notifications run on a Volund update or during Volund unload.</summary>
        public Action<KeptSendDrop> OnDropped
        {
            get => dropped?.Delegate;
            set => dropped = value == null ? null : new ConsumerAction<KeptSendDrop>(value);
        }
    }

    /// <summary>A source-keyed registration. Use on the game thread.</summary>
    public sealed class Channel : IDisposable
    {
        internal readonly Net.PeerProtocol Protocol;
        internal readonly string Key;
        internal readonly int Maximum;
        internal readonly double KeepSeconds;
        internal double NextWarning;
        internal readonly ConsumerAction<ChannelMessage> Handler;
        internal readonly ConsumerAction<KeptSendDrop> OnDropped;
        internal Channel(Net.PeerProtocol protocol, string key, int maximum, Action<ChannelMessage> handler,
            double keepSeconds = 0, ConsumerAction<KeptSendDrop> onDropped = null)
        {
            Protocol = protocol; Key = key; Maximum = maximum; KeepSeconds = keepSeconds;
            Handler = new ConsumerAction<ChannelMessage>(handler);
            OnDropped = onDropped;
        }
        /// <summary>Send to the world server.</summary>
        public SendResult ToServer(byte[] payload) => Protocol.Send(this, Protocol.Server, payload);
        /// <summary>Send to a peer through the world server. Between clients, <see cref="SendResult.Sent"/> means the
        /// connection to the server accepted the frame; the server can still drop the relay without telling the sender.
        /// On a server channel opened with <see cref="ChannelOptions.KeepSeconds"/>, a frame refused only for socket queue
        /// room returns <see cref="SendResult.Queued"/> and is kept until room returns or its deadline expires.</summary>
        public SendResult ToPeer(long peer, byte[] payload) => Protocol.Send(this, peer, payload);
        /// <summary>Send only if the observed connection generation is still live on this endpoint.</summary>
        public SendResult ToPeer(PeerConnection connection, byte[] payload) =>
            Protocol.IsCurrent(connection) ? ToPeer(connection.Peer, payload) : SendResult.NotConnected;
        internal SendResult ToPeerKept(PeerConnection connection, byte[] payload, double keepSeconds) =>
            Protocol.IsCurrent(connection) ? Protocol.Send(this, connection.Peer, payload, keepSeconds: keepSeconds) : SendResult.NotConnected;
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
