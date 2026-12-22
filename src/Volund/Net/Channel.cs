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
        /// <summary>ID used by the game's lists. Crossplay clients report this ID. Empty for the host's own identity.</summary>
        public string ReportedPlatformUser { get; }
        /// <summary>Transport backend: Steam for a Steam socket when the game runs on Steam, PlayFab for a crossplay socket,
        /// otherwise Other, as for the host's own identity. A refused Steam ticket-check request sends game error 8 before
        /// readiness; PlayFab authentication can still be pending.</summary>
        public PeerBackend Backend { get; }
        /// <summary>Player ID reported on a character this connection created and that the server sees it as owning,
        /// or 0 if the server has no such reported character. With a stock Valheim 1.0.32 client, the ID starts at 0
        /// until the server receives the character. After death the old ID can remain for about 10 seconds. The ID
        /// returns to 0 when the server loses the old character or the client clears its reported key, and stays 0
        /// until the server receives the replacement. Modified clients can change those timings. The client supplies
        /// the player ID, so treat it as a report.</summary>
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
        /// <summary>Submitted to the connection. From ToAll: every destination took it at once, which includes there
        /// being no destination.</summary>
        Sent,
        /// <summary>Scheduled for the next update, or kept for transmission once outbound queue room returns.</summary>
        Queued,
        /// <summary>No connection to the destination, or its socket has closed and the game has not removed it yet. Nothing
        /// was sent or kept.</summary>
        NotConnected,
        /// <summary>The peer has not announced a matching version. On a client, also a send to another client before the server
        /// has told this client that client joined (see <c>Peers.Joined</c>).</summary>
        NoPeerSupport,
        /// <summary>The payload is null or over the channel's limit, or the frame could never pass the server's queue limit
        /// of 8,128 bytes: a server's frame to a client, or a client's frame relayed to another client. Sending it again
        /// gives the same answer.</summary>
        TooLarge,
        /// <summary>A send limit was reached: room in the destination's socket queue on the server, the kept-frame budget,
        /// or the server's limit on frames to itself. The same frame can pass later.</summary>
        RateLimited,
        /// <summary>The channel or requested operation is unavailable. Also returned while the peer-channel service is
        /// unusable (a fault or a test outage); frames that arrive meanwhile are dropped without notice or count.</summary>
        Unavailable,
        /// <summary>Some broadcast destinations accepted the frame and others failed.</summary>
        Partial,
        /// <summary>Returned only by the per-send kept form: the frame needed keeping, but its channel's share or the
        /// connection's kept budget was full. Nothing was kept or sent, and nothing was replaced.</summary>
        KeptFull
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
        /// <summary>The frame's deadline passed before it could be sent.</summary>
        Expired,
        /// <summary>The destination connection left or was replaced before transmission.</summary>
        Disconnected,
        /// <summary>The channel was disposed before transmission.</summary>
        ChannelClosed,
        /// <summary>The server session reset or shut down before transmission, including when Volund unloads.</summary>
        SessionEnded,
        /// <summary>A newer kept frame with the same replace key, on the same channel and connection, took its place.
        /// Not counted in <c>peerKeptDrops</c>.</summary>
        Replaced,
        /// <summary>The peer-channel service stopped being usable (a fault or a test outage) before transmission. The frame
        /// is never sent later, even after the channel is reopened.</summary>
        Unavailable
    }

    /// <summary>A kept server-to-client frame that was dropped before transmission.</summary>
    public readonly struct KeptSendDrop
    {
        internal KeptSendDrop(PeerConnection connection, byte[] payload, KeptDropReason reason, object tag = null)
        { Connection = connection; Payload = payload; Reason = reason; Tag = tag; }
        /// <summary>Destination connection generation the frame was bound to.</summary>
        public PeerConnection Connection { get; }
        /// <summary>Independent copy of the payload that was not sent.</summary>
        public byte[] Payload { get; }
        /// <summary>Why the kept frame was dropped.</summary>
        public KeptDropReason Reason { get; }
        /// <summary>The caller's tag from the per-send kept form, or null.</summary>
        public object Tag { get; }
    }

    /// <summary>A kept server-to-client frame that was later handed to the transport.</summary>
    public readonly struct KeptSendSent
    {
        internal KeptSendSent(PeerConnection connection, object tag, double keptSeconds)
        { Connection = connection; Tag = tag; KeptSeconds = keptSeconds; }
        /// <summary>Destination connection generation the frame was sent to.</summary>
        public PeerConnection Connection { get; }
        /// <summary>The caller's tag from the per-send kept form, or null.</summary>
        public object Tag { get; }
        /// <summary>Monotonic seconds from the send call to the transmission.</summary>
        public double KeptSeconds { get; }
    }

    /// <summary>
    /// This machine's peer-channel counters since Volund loaded, read live (<c>Peers.Counters</c>). The same values
    /// reach the self-check report, which writes counter-only changes at most once a minute, and once more when Volund unloads. On a client they are that
    /// client's own counts.
    /// </summary>
    public readonly struct PeerChannelCounters : IEquatable<PeerChannelCounters>
    {
        internal PeerChannelCounters(long rateDrops, long relayDrops, long warningsSuppressed, long queueRefusals,
            long libraryKeptSent, long libraryKeptDrops, long channelKeptSent, long channelKeptDrops)
        {
            RateDrops = rateDrops; RelayDrops = relayDrops; WarningsSuppressed = warningsSuppressed; QueueRefusals = queueRefusals;
            LibraryKeptSent = libraryKeptSent; LibraryKeptDrops = libraryKeptDrops; ChannelKeptSent = channelKeptSent; ChannelKeptDrops = channelKeptDrops;
        }
        /// <summary>Received frames dropped by the server's per-sender rate limit, and refused loopback sends (<c>peerRateDrops</c>).</summary>
        public long RateDrops { get; }
        /// <summary>Relays the server dropped for a destination's share or queue room (<c>peerRelayDrops</c>).</summary>
        public long RelayDrops { get; }
        /// <summary>Consumer warnings withheld by the once-a-second log limit (<c>peerWarningsSuppressed</c>).</summary>
        public long WarningsSuppressed { get; }
        /// <summary>Server-to-client send attempts refused for queue room or kept bounds (<c>peerQueueRefusals</c>).</summary>
        public long QueueRefusals { get; }
        /// <summary>The library's own kept replies sent later (<c>peerKeptSentLibrary</c>).</summary>
        public long LibraryKeptSent { get; }
        /// <summary>The library's own kept replies dropped before transmission (<c>peerKeptDropsLibrary</c>).</summary>
        public long LibraryKeptDrops { get; }
        /// <summary>Consumer channels' kept frames sent later (<c>peerKeptSentChannels</c>).</summary>
        public long ChannelKeptSent { get; }
        /// <summary>Consumer channels' kept frames dropped before transmission, replacements not counted (<c>peerKeptDropsChannels</c>).</summary>
        public long ChannelKeptDrops { get; }
        /// <summary>All kept frames sent later (<c>peerKeptSent</c>).</summary>
        public long KeptSent => LibraryKeptSent + ChannelKeptSent;
        /// <summary>All kept frames dropped before transmission, replacements not counted (<c>peerKeptDrops</c>).</summary>
        public long KeptDrops => LibraryKeptDrops + ChannelKeptDrops;
        /// <inheritdoc/>
        public bool Equals(PeerChannelCounters o) => RateDrops == o.RateDrops && RelayDrops == o.RelayDrops &&
            WarningsSuppressed == o.WarningsSuppressed && QueueRefusals == o.QueueRefusals && LibraryKeptSent == o.LibraryKeptSent &&
            LibraryKeptDrops == o.LibraryKeptDrops && ChannelKeptSent == o.ChannelKeptSent && ChannelKeptDrops == o.ChannelKeptDrops;
        /// <inheritdoc/>
        public override bool Equals(object value) => value is PeerChannelCounters o && Equals(o);
        /// <inheritdoc/>
        public override int GetHashCode() => HashCode.Combine(HashCode.Combine(RateDrops, RelayDrops, WarningsSuppressed, QueueRefusals),
            LibraryKeptSent, LibraryKeptDrops, ChannelKeptSent, ChannelKeptDrops);
        /// <summary>Compare every count.</summary>
        public static bool operator ==(PeerChannelCounters a, PeerChannelCounters b) => a.Equals(b);
        /// <summary>Compare every count.</summary>
        public static bool operator !=(PeerChannelCounters a, PeerChannelCounters b) => !a.Equals(b);
    }

    /// <summary>Optional settings when opening a channel. On the server, kept frames are retried on every Volund update
    /// and also offered immediately before the game's world sync checks each peer's queue, unless that early offer
    /// failed earlier in the session and was switched off. There consumer channels' frames may take at most 2,048
    /// bytes a second of that peer's room (a 4,096-byte burst, and one frame over); the library's own replies are
    /// exempt and held to their reserve.</summary>
    public sealed class ChannelOptions
    {
        /// <summary>Maximum allowed deadline in seconds for a kept server-to-client frame.</summary>
        public const double MaxKeepSeconds = 30;
        /// <summary>Maximum kept frames held per destination connection across consumer channels.</summary>
        public const int MaxKeptFramesPerConnection = 64;
        /// <summary>Maximum kept frame bytes held per destination connection across consumer channels.</summary>
        public const int MaxKeptBytesPerConnection = 65536;
        /// <summary>Maximum kept frames one channel holds per destination connection: half of
        /// <see cref="MaxKeptFramesPerConnection"/>.</summary>
        public const int MaxKeptFramesPerChannel = 32;
        /// <summary>Maximum kept frame bytes one channel holds per destination connection: half of
        /// <see cref="MaxKeptBytesPerConnection"/>.</summary>
        public const int MaxKeptBytesPerChannel = 32768;
        /// <summary>Keep direct server-to-client frames that cannot go at once, for lack of socket queue room or behind an
        /// earlier kept frame of this channel to the same connection, for up to this many monotonic seconds, fractional,
        /// counted from each send call (not from the request a frame answers: to keep a frame only until a request's own
        /// deadline, pass the time remaining with the per-send form). A frame over 8,128 bytes is never kept. Zero (the
        /// default) disables keeping. A positive value must be finite and at most <see cref="MaxKeepSeconds"/>; anything
        /// else throws.</summary>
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
        private ConsumerAction<KeptSendSent> sent;
        internal ConsumerAction<KeptSendSent> Sent => sent;
        /// <summary>Optional callback invoked inside Volund's callback guard, once per kept frame, when that frame is
        /// finally handed to the transport. A frame sent at once, without being kept, raises nothing. Runs on a Volund
        /// update or during Volund unload, never from inside the game's own network code.</summary>
        public Action<KeptSendSent> OnSent
        {
            get => sent?.Delegate;
            set => sent = value == null ? null : new ConsumerAction<KeptSendSent>(value);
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
        internal readonly ConsumerAction<KeptSendSent> OnSent;
        internal int KeptNow;
        internal long KeptSentCount, KeptDropCount, KeptReplacedCount;
        /// <summary>Frames on this channel kept now, across all connections.</summary>
        public int Kept => KeptNow;
        /// <summary>Frames on this channel sent after being kept, since it was opened. A frame sent at once is not counted.</summary>
        public long KeptSent => KeptSentCount;
        /// <summary>Kept frames on this channel dropped before transmission, since it was opened, for every
        /// <see cref="KeptDropReason"/> except <see cref="KeptDropReason.Replaced"/>.</summary>
        public long KeptDrops => KeptDropCount;
        /// <summary>Kept frames on this channel replaced by a newer frame with the same replace key, since it was opened.</summary>
        public long KeptReplaced => KeptReplacedCount;
        internal Channel(Net.PeerProtocol protocol, string key, int maximum, Action<ChannelMessage> handler,
            double keepSeconds = 0, ConsumerAction<KeptSendDrop> onDropped = null, ConsumerAction<KeptSendSent> onSent = null)
        {
            Protocol = protocol; Key = key; Maximum = maximum; KeepSeconds = keepSeconds;
            Handler = new ConsumerAction<ChannelMessage>(handler);
            OnDropped = onDropped;
            OnSent = onSent;
        }
        /// <summary>Send to the world server. On the server itself the frame is delivered on the next update and returns
        /// <see cref="SendResult.Queued"/>, or <see cref="SendResult.RateLimited"/> past 200 frames or 64 KiB a second.</summary>
        public SendResult ToServer(byte[] payload) => Protocol.Send(this, Protocol.Server, payload);
        /// <summary>Send to a peer through the world server. Between clients, <see cref="SendResult.Sent"/> means the
        /// connection to the server accepted the frame; the server can still drop the relay without telling the sender.
        /// <para>On the server, a direct frame goes at once only while the destination's socket queue plus the frame is
        /// at most 8,128 bytes, where the frame is the 11-byte header, the channel key's UTF-8 bytes and the payload, and
        /// 8,128 is the game's 8,192-byte world-sync threshold less 64 bytes kept for the game's RPC envelope. A frame that
        /// would pass it is refused with <see cref="SendResult.RateLimited"/>, or, on a channel opened with
        /// <see cref="ChannelOptions.KeepSeconds"/>, kept (<see cref="SendResult.Queued"/>) in send order behind any frame
        /// of this channel already kept for that connection, until the same test passes or its deadline expires. While
        /// such a frame waits, a new frame of this channel to that connection waits behind it even if it would fit. A frame
        /// over 8,128 bytes on its own can never pass and is never kept: it is refused with
        /// <see cref="SendResult.TooLarge"/>, unless the server sends it to itself. When
        /// several kept frames go in one update, each one already sent counts with its 64-byte envelope.</para></summary>
        public SendResult ToPeer(long peer, byte[] payload) => Protocol.Send(this, peer, payload);
        /// <summary>Send only if the observed connection generation is still live on this endpoint.</summary>
        public SendResult ToPeer(PeerConnection connection, byte[] payload) =>
            Protocol.IsCurrent(connection) ? ToPeer(connection.Peer, payload) : SendResult.NotConnected;
        /// <summary>Send from the server to this connection on a channel opened with <see cref="ChannelOptions.KeepSeconds"/>,
        /// with a keep time, replace key and tag for this frame alone. Frames on one channel to one connection still go
        /// in send order (first in, first out), and the channel's share and the connection's budget still apply.
        /// <para><paramref name="keepSeconds"/> is fractional monotonic seconds measured from this call. It must be above
        /// zero and at most the channel's <see cref="ChannelOptions.KeepSeconds"/>; a larger value is refused with
        /// <see cref="ArgumentOutOfRangeException"/>, never clamped. On a channel opened without a keep time the call
        /// throws <see cref="InvalidOperationException"/>.</para>
        /// <para><paramref name="replaceKey"/>: null (the default) never replaces anything. Otherwise a kept frame on
        /// this channel to this connection with the same key, not yet sent, is dropped with
        /// <see cref="KeptDropReason.Replaced"/> when this frame is sent or kept; this frame goes to the back of the
        /// channel's order with its own deadline, so re-sending with the same keep time extends the deadline. A frame
        /// already sent is never affected.</para>
        /// <para><paramref name="tag"/> is returned in <see cref="KeptSendDrop.Tag"/> and <see cref="KeptSendSent.Tag"/>.</para>
        /// <para>Returns <see cref="SendResult.Sent"/> when sent at once, <see cref="SendResult.Queued"/> when kept,
        /// <see cref="SendResult.KeptFull"/> when the channel's share (<see cref="ChannelOptions.MaxKeptFramesPerChannel"/>,
        /// <see cref="ChannelOptions.MaxKeptBytesPerChannel"/>) or the connection's budget is full,
        /// <see cref="SendResult.Unavailable"/> on a client, and otherwise what <see cref="ToPeer(PeerConnection, byte[])"/>
        /// returns. The keep-time checks above come first, so they throw on a client too. A send to the host's own
        /// connection is delivered locally on the next update and returns <see cref="SendResult.Queued"/> without being
        /// kept: no <see cref="ChannelOptions.OnSent"/> or <see cref="ChannelOptions.OnDropped"/> follows.</para></summary>
        public SendResult ToPeer(PeerConnection connection, byte[] payload, double keepSeconds, string replaceKey = null, object tag = null) =>
            Protocol.SendKept(this, connection, payload, keepSeconds, replaceKey, tag);
        internal SendResult ToPeerKept(PeerConnection connection, byte[] payload, double keepSeconds) =>
            Protocol.IsCurrent(connection) ? Protocol.Send(this, connection.Peer, payload, keepSeconds: keepSeconds) : SendResult.NotConnected;
        /// <summary>Send from the server to each ready remote connection. Returns <see cref="SendResult.Sent"/> when every
        /// send went at once (also when there is no connection), <see cref="SendResult.Queued"/> when all went and some
        /// were kept, <see cref="SendResult.Partial"/> when some failed, otherwise the first failure;
        /// <see cref="SendResult.Unavailable"/> on a client. A payload over the channel's limit, or one whose frame is over
        /// 8,128 bytes, returns <see cref="SendResult.TooLarge"/> before any destination is tried, also when there is no
        /// connection.</summary>
        public SendResult ToAll(byte[] payload) => Protocol.Broadcast(this, payload);
        /// <summary>Attempt all ready destinations and return each local submission result keyed by peer ID. Returns as
        /// <see cref="ToAll(byte[])"/> does; after <see cref="SendResult.TooLarge"/> the destinations are empty.</summary>
        public SendResult ToAll(byte[] payload, out System.Collections.Generic.IReadOnlyDictionary<long, SendResult> destinations)
        {
            var results = new System.Collections.Generic.Dictionary<long, SendResult>();
            destinations = new System.Collections.ObjectModel.ReadOnlyDictionary<long, SendResult>(results);
            return Protocol.Broadcast(this, payload, results);
        }
        /// <summary>Close this registration. Its name can be opened again at once. Inside a Volund callback the close takes
        /// effect when the callback returns.</summary>
        public void Dispose() => Protocol.Close(this);
    }
}
