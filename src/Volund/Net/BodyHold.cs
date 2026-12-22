using System;
using System.Collections.Generic;
using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund
{
    /// <summary>Consumer policy on each participating machine. With P = <see cref="PrepareSeconds"/>,
    /// C = <see cref="ConfirmSeconds"/> and R = <see cref="ResendSeconds"/> as registered, these bounds are guaranteed;
    /// each is an upper bound that a later release may only lower:
    /// <list type="bullet">
    /// <item><b>Latest start.</b> From the server's admission of a request, the server either accepts the owner's start
    /// receipt or ends the operation by its first update at or after admission + 3P + W, where W is the fence wait: the
    /// time left at admission on the previous grant for the same body, from any scope, at most
    /// <c>BodyHolds.LongestConfirmSeconds</c> on the server.</item>
    /// <item><b>Owner cap.</b> An owner stops driving no later than min(C, the server's C) after the probe time of the
    /// newest confirmation it accepted.</item>
    /// <item><b>Requester outcome.</b> See <see cref="BodyHoldScope.Request"/>.</item>
    /// <item><b>No grant after an ending.</b> Once the server ends an operation (release, deadline, refusal, overflow,
    /// service stop), it sends no further grant or renewal for it. One already sent is bounded by the owner cap.</item>
    /// <item><b>No drive grant before payment.</b> No drive grant is ever sent for an operation before its payment has
    /// succeeded. An operation that ends before payment can delay the next hold on that body, from any scope, until the
    /// owner acknowledges the server's clear: about one round trip, and at most C from the next hold's admission if the
    /// acknowledgement is lost (this is the W of the latest start). Without a next hold, an unacknowledged clear keeps the
    /// body's fence for up to max(MaxSeconds, C) + C while the owner stays connected. Nothing else is left: no claim drives the body, and a pause ends when the clear arrives,
    /// or at the latest 3P after the offer if the clear never does.</item>
    /// <item><b>Nothing after a stop.</b> Once the server's hold service has faulted or the scope was disposed, the server
    /// sends no further grant or renewal for that scope's operations, so every owner stops within the owner cap.</item>
    /// </list></summary>
    public abstract class BodyHoldRules
    {
        /// <summary>Seconds between repeated owner snapshots (R).</summary>
        public double ResendSeconds { get; set; } = .5;
        /// <summary>Maximum real seconds a local command can use an unrenewed confirmation (C). For resend interval R, the minimum is max(R + max(1, R) + 0.5, 2R + 1).</summary>
        public double ConfirmSeconds { get; set; } = 2;
        /// <summary>Maximum accepted duration in world seconds.</summary>
        public double MaxSeconds { get; set; } = 60;
        /// <summary>Real seconds allowed for each setup phase (P): offering, confirming payment, starting.</summary>
        public double PrepareSeconds { get; set; } = 1;
        /// <summary>Optional, off by default. On the owner, once <see cref="OwnerPrepare"/> succeeds and before payment,
        /// pause the creature's locomotion and AI on the reserved claim, and keep them paused for the hold's life; a new
        /// claim after a handoff or rebuild takes the pause again. Without it a reservation leaves normal AI running
        /// until the first command. If the pause cannot be taken, or cannot be taken again on a new claim, the hold ends with
        /// <see cref="HoldOutcome.PauseRefused"/>: <see cref="HoldOutcomeKind.Aborted"/> before commitment, refunding any
        /// payment, or <see cref="HoldOutcomeKind.Ended"/> after it, with the charge kept. No effect on a loose body.</summary>
        public bool PauseLocomotion { get; set; }
        /// <summary>Optional, off by default. On the owner, zero a loose body's spin on every command applied to it, so a
        /// struck item does not spin its body-local contact point off the surface. No effect on a creature.</summary>
        public bool SuppressSpinWhileDriven { get; set; }
        /// <summary>Maximum simultaneous reservations and holds in this scope.</summary>
        public int MaxLiveHolds { get; set; } = 512;
        /// <summary>Concurrent operations allowed for a payer in this scope. Ended operations count until the payer settles
        /// them, for at most 60 seconds. The server also allows at most 4 per payer across all scopes.</summary>
        public int MaxPerPayer { get; set; } = 4;
        /// <summary>Return a refusal reason, or null to offer the request to its owner. The payer sees "Refused" for a
        /// reason over 256 UTF-8 bytes or with invalid UTF-16, and "Ineligible" for the text of HoldOutcome.PauseRefused.</summary>
        public abstract string ServerAdmit(HoldRequest request);
        /// <summary>Inspect the locally reserved body and capture restoration data.</summary>
        public abstract HoldPrepare OwnerPrepare(HoldRequest request, object body);
        /// <summary>Validate the saved owner data on a newly claimed incarnation. Return false (or throw) to reject the hold on
        /// that body: the server then ends the whole operation, refunding before commitment and keeping the charge after it.</summary>
        public abstract bool OwnerRestore(HoldSnapshot snapshot, object body);
        /// <summary>Compute a world-space velocity for this owned physics step. The owner calls it from the server's drive
        /// grant, after payment and before the server commits; a call does not mean the hold will commit. Return a velocity
        /// whose squared length is finite: an exception or a non-finite value faults the local body lease.</summary>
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
        /// <summary>Requester's identity. In ServerAdmit, the server's record for the requesting peer. In OwnerPrepare, only the
        /// peer ID and reported player ID are filled in.</summary>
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
        /// <summary>Decline the reservation. The payer sees "Refused" for a reason over 256 UTF-8 bytes or with invalid UTF-16,
        /// and "Preparation refused" for the text of HoldOutcome.PauseRefused.</summary>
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
        /// <summary>A committed operation ended; the payer keeps its charge. Usually the server's answer. A payer with no
        /// server connection ends it itself, with the reason "Server connection ended", once the hold must have ended on
        /// the server: this can come with no world and no local player loaded, for instance at the main menu. A payer still
        /// connected to a server that no longer answers for the hold ends it the same way, with the reason "No ending heard
        /// from the server", one confirmation later at the earliest and only when three questions in a row stayed without an
        /// answer. While the server answers, time for which the world's clock stood still, as in a paused single-player game,
        /// comes on top.</summary>
        Ended
    }

    /// <summary>Requester notification.</summary>
    public readonly struct HoldOutcome
    {
        /// <summary>The <see cref="Reason"/> when the owner could not pause the creature (<see cref="BodyHoldRules.PauseLocomotion"/>):
        /// on an <see cref="HoldOutcomeKind.Aborted"/> outcome before commitment, or an <see cref="HoldOutcomeKind.Ended"/>
        /// one after it. No consumer refusal carries this text.</summary>
        public const string PauseRefused = "Locomotion pause refused";
        internal HoldOutcome(HoldFrame f, HoldOutcomeKind kind)
        { HoldId = f.Id; Kind = kind; Reason = f.Reason; Deadline = f.Deadline; }
        /// <summary>Original operation.</summary>
        public Guid HoldId { get; }
        /// <summary>Operation status.</summary>
        public HoldOutcomeKind Kind { get; }
        /// <summary>Reason supplied by the server or local requester. When this machine's hold service stops, its open
        /// tickets end with "Body hold service stopped", or "Scope closed during payment" for one whose payment callback
        /// was running. Decide on <see cref="Kind"/>, not on the text.</summary>
        public string Reason { get; }
        /// <summary>Original expiry in server world seconds as last supplied by the server, or zero when none was. An Aborted
        /// outcome carries an expiry when the server had accepted payment before the abort.</summary>
        public double Deadline { get; }
    }

    /// <summary>The server's record of how a hold operation ended. Use this information for server-side decisions
    /// that would otherwise depend on a payer's report of its outcome.</summary>
    public readonly struct HoldEnding
    {
        internal HoldEnding(HoldFrame frame, string reason, bool paymentConfirmed, bool driveGrantSent, bool payerCharged)
        {
            HoldId = frame.Id;
            Target = frame.Target;
            Reason = HoldFrame.ReplyReason(reason);
            PaymentConfirmed = paymentConfirmed;
            DriveGrantSent = driveGrantSent;
            PayerCharged = payerCharged;
        }

        /// <summary>Original operation identifier.</summary>
        public Guid HoldId { get; }
        /// <summary>Target key in the operation's world session.</summary>
        public ObjectKey Target { get; }
        /// <summary>The reason used in the server's reply to the payer. After the owner declines or refuses, this is the owner's
        /// own text, so it is that machine's claim; the flags are the server's own knowledge.</summary>
        public string Reason { get; }
        /// <summary>Whether the server accepted the payer's payment confirmation before the operation ended. This does not
        /// say the payer was charged: an operation that ends after payment but before the owner's start receipt reaches the
        /// server refunds the payer, with this flag still true. Read <see cref="PayerCharged"/> for the charge.</summary>
        public bool PaymentConfirmed { get; }
        /// <summary>Whether the server sent or queued a drive grant for this operation to any owner.
        /// A send can succeed without the owner receiving or acting on the grant.</summary>
        public bool DriveGrantSent { get; }
        /// <summary>Whether the payer keeps its payment: true when the operation ended after the server accepted the owner's
        /// start receipt, and the server's reply to the payer is <see cref="HoldOutcomeKind.Ended"/>. False when it ended
        /// before that point: the reply is <see cref="HoldOutcomeKind.Aborted"/>, and a payer that had paid is refunded.
        /// This is the server's decision, and the payer applies it when that reply arrives. When the server's own hold service
        /// closes while the operation is live, the server attempts one unkept reply to the connection the payer last used for
        /// this operation, while the peer channel is usable, possibly after a short outage has cleared; a payer that has
        /// reconnected since then gets none, and a session reset sends none. Without the reply
        /// the payer settles by its own cutoff at the latest, and this flag is the server's view only.</summary>
        public bool PayerCharged { get; }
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
        internal double EndBy;
        internal int Asked;
        /// <summary>Original operation ID.</summary>
        public Guid Id => Frame.Id;
        /// <summary>Awaiting a payment decision.</summary>
        public bool Pending { get; internal set; } = true;
    }
}
