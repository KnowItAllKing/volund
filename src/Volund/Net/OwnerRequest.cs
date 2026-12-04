using System;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund
{
    /// <summary>Outcome of an owner request, or a later effect notification.</summary>
    public enum OwnerAnswerKind
    {
        /// <summary>The owner accepted the request.</summary>
        Admitted,
        /// <summary>The handler refused.</summary>
        Refused,
        /// <summary>No loaded owner could accept the request.</summary>
        OwnerChanged,
        /// <summary>The original deadline expired.</summary>
        NoAnswer,
        /// <summary>The service, destination or request was unavailable.</summary>
        Unavailable,
        /// <summary>A previously admitted effect stopped.</summary>
        Ended,
        /// <summary>The requesting connection exceeded its submission or active request budget.</summary>
        RateLimited,
        /// <summary>The target owner connection left.</summary>
        OwnerLeft,
        /// <summary>The router stopped tracking an admitted effect.</summary>
        ListenerEnded
    }

    /// <summary>A final answer or a separate best-effort end notification.</summary>
    public readonly struct OwnerAnswer
    {
        internal OwnerAnswer(Guid id, OwnerAnswerKind kind, long seen = 0, string reason = "", byte[] reply = null, PeerConnection connection = default)
        { RequestId = id; Kind = kind; OwnerSeen = seen; Reason = reason; Reply = reply ?? Array.Empty<byte>(); Connection = connection; }
        /// <summary>Request identifier.</summary>
        public Guid RequestId { get; }
        /// <summary>Outcome.</summary>
        public OwnerAnswerKind Kind { get; }
        /// <summary>Owner reported by the answering machine, zero if unknown.</summary>
        public long OwnerSeen { get; }
        /// <summary>Connection that checked the body or reported the effect end, scoped to the requester.
        /// Empty for router-generated answers or when the original connection can no longer be identified.</summary>
        public PeerConnection Connection { get; }
        internal OwnerAnswer From(PeerConnection connection) => new(RequestId, Kind, OwnerSeen, Reason, Reply, connection);
        /// <summary>Consumer refusal or end reason.</summary>
        public string Reason { get; }
        /// <summary>Consumer reply bytes.</summary>
        public byte[] Reply { get; }
    }

    /// <summary>The decision returned by an owner-side handler.</summary>
    public readonly struct OwnerVerdict
    {
        internal readonly bool Accepted;
        internal readonly byte[] Reply;
        internal readonly string Reason;
        private OwnerVerdict(bool accept, byte[] reply, string reason) { Accepted = accept; Reply = reply; Reason = reason; }
        /// <summary>Accept with up to 512 reply bytes.</summary>
        public static OwnerVerdict Admit(byte[] reply = null) => new OwnerVerdict(true, reply, null);
        /// <summary>Refuse with a reason of up to 512 UTF-8 bytes.</summary>
        public static OwnerVerdict Refuse(string reason) => new OwnerVerdict(false, null, reason);
    }

    /// <summary>Local body and identity supplied to the registered handler.</summary>
    public sealed class OwnerRequest
    {
        internal OwnerRequest(Guid id, PeerIdentity from, ObjectKey target, object body, byte[] payload, PeerConnection connection = default)
        { Id = id; From = from; Target = target; Body = body; Payload = payload; Connection = connection; }
        /// <summary>Original request identifier.</summary>
        public Guid Id { get; }
        /// <summary>Requester identity stamped by the server from the connection the request arrived on: the peer ID and,
        /// on Steam, the socket's platform ID are the server's own view; the player ID and character are what that client
        /// last reported, relayed unchanged. A requester cannot put another connection's identity here. Local host fields
        /// come from its character.</summary>
        public PeerIdentity From { get; }
        /// <summary>The requester's live connection on this machine, when this machine is the server or host: the
        /// connection the request arrived on, or the host's own for its local requests. The default on a client owner,
        /// which has no connection of its own to another client; use <see cref="From"/> there.</summary>
        public PeerConnection Connection { get; }
        /// <summary>World-session identifier.</summary>
        public ObjectKey Target { get; }
        /// <summary>Local Character, ItemDrop or testing incarnation.</summary>
        public object Body { get; }
        /// <summary>Application bytes.</summary>
        public byte[] Payload { get; }
        internal Guid Token;
        internal OwnerRouter Router;
        internal PeerConnection ReturnTo;
        internal long Session;
    }

    /// <summary>Requester-side handle. Cancel also releases its optional end listener.</summary>
    public sealed class OwnerRequestTicket
    {
        internal OwnerRequestTicket(Guid id, OwnerRouter router, Action<OwnerAnswer> answered, Action<OwnerAnswer> ended)
        {
            Id = id; Router = router;
            Answered = new ConsumerAction<OwnerAnswer>(answered);
            Ended = ended == null ? null : new ConsumerAction<OwnerAnswer>(ended);
        }
        /// <summary>Request identifier.</summary>
        public Guid Id { get; }
        /// <summary>Waiting for a final answer.</summary>
        public bool Pending { get; internal set; } = true;
        /// <summary>Finish a pending request locally as unavailable. An already dispatched effect may still run.</summary>
        public void Cancel() => Router?.Cancel(this);
        internal readonly OwnerRouter Router;
        internal ConsumerAction<OwnerAnswer> Answered, Ended;
        internal Guid Token;
        internal PeerConnection Owner;
        internal long OwnerPeer;
        internal double Deadline, ListenerUntil;
        internal bool Local;
        internal readonly System.Collections.Generic.Dictionary<(PeerConnection, Guid), OwnerAnswer> EarlyEnds = new System.Collections.Generic.Dictionary<(PeerConnection, Guid), OwnerAnswer>();
    }
}
