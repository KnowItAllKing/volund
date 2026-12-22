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
        /// <summary>The handler refused, or Volund refused for it: no handler is registered, the handler failed, or the
        /// owner was overloaded. <see cref="OwnerAnswer.Reason"/> says which. A handler that failed may already have done part
        /// of the work.</summary>
        Refused,
        /// <summary>No loaded owner could accept the request.</summary>
        OwnerChanged,
        /// <summary>The original deadline expired. The owner may have done the work and its answer been lost.</summary>
        NoAnswer,
        /// <summary>The service, destination or request was unavailable. If the request had already been sent, the owner may
        /// have done the work.</summary>
        Unavailable,
        /// <summary>A previously admitted effect stopped.</summary>
        Ended,
        /// <summary>The requesting connection exceeded its submission or active request budget.</summary>
        RateLimited,
        /// <summary>The target owner connection left. The owner may have done the work and its answer been lost with the
        /// connection.</summary>
        OwnerLeft,
        /// <summary>The router stopped tracking an admitted effect.</summary>
        ListenerEnded
    }

    /// <summary>A final answer or a separate best-effort end notification. A default value reads as Admitted, with an
    /// empty RequestId and null Reply and Reason.</summary>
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
        /// <summary>Connection of the machine that checked the body or reported the effect end, scoped to the requester.
        /// That machine's own refusals, such as "NoHandler", carry it too. Empty when no machine checked the body, or when
        /// the connection can no longer be identified.</summary>
        public PeerConnection Connection { get; }
        internal OwnerAnswer From(PeerConnection connection) => new(RequestId, Kind, OwnerSeen, Reason, Reply, connection);
        /// <summary>The handler's refusal reason or the effect's end reason, or Volund's own reason when Volund refused or
        /// stopped tracking it. Empty when there is none.</summary>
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
        /// <summary>Accept, with an optional reply of at most 512 bytes. A longer reply is not rejected here; the request is
        /// then answered Refused with reason "Handler failed".</summary>
        public static OwnerVerdict Admit(byte[] reply = null) => new OwnerVerdict(true, reply, null);
        /// <summary>Refuse with a reason of at most 512 UTF-8 bytes; null sends an empty reason. A longer reason is not
        /// rejected here; the request is then answered Refused with reason "Handler failed".</summary>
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
        /// on Steam, the socket's platform ID are the server's own view. The character is the one that client last reported.
        /// The player ID is read from that character only when the server sees the requester as both its creator and its
        /// current owner; otherwise it is 0. A requester cannot put another connection's identity here. Local host fields
        /// come from its character.</summary>
        public PeerIdentity From { get; }
        /// <summary>The requester's live connection on this machine, when this machine is the server or host: the
        /// connection the request arrived on, or the host's own for its local requests. The default on a client owner,
        /// which has no connection of its own to another client; use <see cref="From"/> there.</summary>
        public PeerConnection Connection { get; }
        /// <summary>Key of the target object, as given to <c>OwnerRequests.Send</c>.</summary>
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
        /// <summary>True until the final answer is decided. It turns false just before <c>answered</c> runs; inside a Volund
        /// callback, <c>answered</c> runs when that callback returns. A request rejected during an outage stays pending until
        /// it is answered Unavailable on the next update.</summary>
        public bool Pending { get; internal set; } = true;
        /// <summary>Finish a pending request as <see cref="OwnerAnswerKind.Unavailable"/> and drop its end listener.
        /// <c>answered</c> runs during this call, or when the current Volund callback returns. A request rejected during an
        /// outage is not affected: it is answered Unavailable on the next update anyway. An effect the owner already admitted
        /// may still run.</summary>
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
