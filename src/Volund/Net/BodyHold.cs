using System;
using System.Collections.Generic;
using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund
{
    /// <summary>Consumer policy on each participating machine.</summary>
    public abstract class BodyHoldRules
    {
        /// <summary>Seconds between repeated owner snapshots.</summary>
        public double ResendSeconds { get; set; } = .5;
        /// <summary>Maximum real seconds a local command can use an unrenewed confirmation. For resend interval R, the minimum is max(R + max(1, R) + 0.5, 2R + 1).</summary>
        public double ConfirmSeconds { get; set; } = 2;
        /// <summary>Maximum accepted duration in world seconds.</summary>
        public double MaxSeconds { get; set; } = 60;
        /// <summary>Real seconds allowed for each setup phase.</summary>
        public double PrepareSeconds { get; set; } = 1;
        /// <summary>Maximum simultaneous reservations and holds in this scope.</summary>
        public int MaxLiveHolds { get; set; } = 512;
        /// <summary>Concurrent operations allowed for a payer in this scope.</summary>
        public int MaxPerPayer { get; set; } = 4;
        /// <summary>Return a refusal reason, or null to offer the request to its owner.</summary>
        public abstract string ServerAdmit(HoldRequest request);
        /// <summary>Inspect the locally reserved body and capture restoration data.</summary>
        public abstract HoldPrepare OwnerPrepare(HoldRequest request, object body);
        /// <summary>Validate the saved owner data on a newly claimed incarnation.</summary>
        public abstract bool OwnerRestore(HoldSnapshot snapshot, object body);
        /// <summary>Compute a world-space velocity for this owned physics step.</summary>
        public abstract Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds);
    }

    /// <summary>A request stamped by the server.</summary>
    public sealed class HoldRequest
    {
        internal HoldRequest(HoldFrame f, PeerIdentity who)
        { HoldId = f.Id; Target = f.Target; Seconds = f.Seconds; Payload = (byte[])f.Payload.Clone(); From = who; }
        /// <summary>Operation identifier.</summary>
        public Guid HoldId { get; }
        /// <summary>Session-local target key.</summary>
        public ObjectKey Target { get; }
        /// <summary>Requester's reported identity on the server.</summary>
        public PeerIdentity From { get; }
        /// <summary>Requested world seconds.</summary>
        public double Seconds { get; }
        /// <summary>Copy of the submitted data.</summary>
        public byte[] Payload { get; }
    }

    /// <summary>Owner's preparation result. The default result refuses.</summary>
    public readonly struct HoldPrepare
    {
        internal readonly byte[] Data;
        internal readonly string Reason;
        private HoldPrepare(byte[] data, string reason) { Data = data; Reason = reason; }
        /// <summary>Accept with at most 1024 bytes describing the original body or contact.</summary>
        public static HoldPrepare Ready(byte[] data = null) => new HoldPrepare(data ?? Array.Empty<byte>(), null);
        /// <summary>Decline the reservation.</summary>
        public static HoldPrepare Refuse(string reason) => new HoldPrepare(null, reason);
    }

    /// <summary>One committed set of terms, including the original absolute expiry.</summary>
    public sealed class HoldSnapshot
    {
        internal HoldSnapshot(HoldFrame f)
        {
            HoldId = f.Id; Target = f.Target; PayerPlayerId = f.Player; Start = f.Start; Deadline = f.Deadline;
            Revision = f.Revision; payload = f.Payload; data = f.Data;
        }
        /// <summary>Original operation.</summary>
        public Guid HoldId { get; }
        /// <summary>Target in this session.</summary>
        public ObjectKey Target { get; }
        /// <summary>Requester-reported character-file ID. Zero when unavailable.</summary>
        public long PayerPlayerId { get; }
        /// <summary>Absolute start in server world seconds.</summary>
        public double Start { get; }
        /// <summary>Absolute expiry in server world seconds.</summary>
        public double Deadline { get; }
        /// <summary>Server revision of the record.</summary>
        public long Revision { get; }
        private readonly byte[] payload, data;
        /// <summary>Copy of the request data.</summary>
        public byte[] Payload => (byte[])payload.Clone();
        /// <summary>Copy of the original owner's preparation data.</summary>
        public byte[] OwnerData => (byte[])data.Clone();
    }

    /// <summary>Payment decision or subsequent end.</summary>
    public enum HoldOutcomeKind
    {
        /// <summary>The server accepted the first command receipt.</summary>
        Committed,
        /// <summary>The operation failed before the server accepted the receipt.</summary>
        Aborted,
        /// <summary>A committed operation ended.</summary>
        Ended
    }

    /// <summary>Requester notification.</summary>
    public readonly struct HoldOutcome
    {
        internal HoldOutcome(HoldFrame f, HoldOutcomeKind kind)
        { HoldId = f.Id; Kind = kind; Reason = f.Reason; Deadline = f.Deadline; }
        /// <summary>Original operation.</summary>
        public Guid HoldId { get; }
        /// <summary>Operation status.</summary>
        public HoldOutcomeKind Kind { get; }
        /// <summary>Reason supplied by the server or local requester.</summary>
        public string Reason { get; }
        /// <summary>Original expiry, or zero before commitment.</summary>
        public double Deadline { get; }
    }

    /// <summary>In-memory payer ticket.</summary>
    public sealed class HoldTicket
    {
        internal HoldTicket(HoldFrame f, Func<bool> pay, Action<HoldOutcome> refund, Action<HoldOutcome> outcome)
        { Frame = f; Pay = new ConsumerFunc<bool>(pay); Refund = new ConsumerAction<HoldOutcome>(refund); Outcome = new ConsumerAction<HoldOutcome>(outcome); }
        internal readonly HoldFrame Frame;
        internal PeerConnection RequestConnection;
        internal readonly ConsumerFunc<bool> Pay;
        internal readonly ConsumerAction<HoldOutcome> Refund, Outcome;
        internal bool Attempted, Paying, Paid, Committed, Releasing;
        internal double Next, ConfirmBy;
        /// <summary>Original operation ID.</summary>
        public Guid Id => Frame.Id;
        /// <summary>Awaiting a payment decision.</summary>
        public bool Pending { get; internal set; } = true;
    }
}
