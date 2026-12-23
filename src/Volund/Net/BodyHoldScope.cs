using System;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;

namespace Volund
{
    /// <summary>Server, requester and owner endpoints for one registered mechanic.</summary>
    public sealed partial class BodyHoldScope : IDisposable
    {
        private readonly HoldService service;
        private IHoldWorld World => service.World;
        private PeerProtocol Peers => service.Peers;
        private readonly Source source;
        private readonly ulong scopeId;
        private readonly BodyHoldRules rules;
        private readonly Channel channel;
        private readonly double resend, confirm, max, prepare;
        private readonly bool pause, stopSpin;
        private readonly int perPayer, maxLive;
        private readonly ConsumerFunc<HoldRequest, object, string> admit;
        private readonly ConsumerFunc<HoldRequest, object, HoldPrepare> reserve;
        private readonly ConsumerFunc<HoldSnapshot, object, bool> restore;
        private readonly Dictionary<Guid, HoldTicket> tickets = new Dictionary<Guid, HoldTicket>();
        private readonly Queue<ChannelMessage> inbox = new Queue<ChannelMessage>();
        private readonly List<ConsumerAction<HoldEnding>> endingListeners = new();
        private bool disposed, closing;
        internal Source Source => source;
        internal bool Closing => closing && !disposed;
        internal BodyHoldScope(HoldService service, Source source, BodyHoldRules rules)
        {
            this.service = service; this.source = source; this.rules = rules ?? throw new ArgumentNullException(nameof(rules));
            resend = rules.ResendSeconds; confirm = rules.ConfirmSeconds; max = rules.MaxSeconds;
            prepare = rules.PrepareSeconds; perPayer = rules.MaxPerPayer; maxLive = rules.MaxLiveHolds;
            pause = rules.PauseLocomotion; stopSpin = rules.SuppressSpinWhileDriven;
            if (!source.IsValid || !(resend >= .2 && resend <= 2) || !(confirm >= HoldDispatch.MinimumConfirmation(resend) && double.IsFinite(confirm)) ||
                !(max > 0 && max <= 60) || !(prepare > 0 && double.IsFinite(prepare)) || perPayer < 1 || perPayer > 4 || maxLive < 1 || maxLive > 512)
                throw new ArgumentException("Invalid body hold configuration.");
            admit = ConsumerFunc<HoldRequest, object, string>.Narrowed<HoldRequest>(rules.ServerAdmit);
            reserve = new ConsumerFunc<HoldRequest, object, HoldPrepare>(rules.OwnerPrepare);
            restore = new ConsumerFunc<HoldSnapshot, object, bool>(rules.OwnerRestore);
            string record = "holds.1." + source.PluginGuid.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + source.PluginGuid + source.Name;
            scopeId = HoldNote.Scope(record);
            channel = Peers.Open(new Source("volund", record), 4096, message => inbox.Enqueue(message));
        }

        /// <summary>Receives the server's own record once when each operation ends, during a Volund update on the
        /// server or host. Use this event for server-side decisions that would otherwise rely on the payer's report.
        /// A request refused before ServerAdmit runs raises no event. One that ServerAdmit refuses, or whose ServerAdmit
        /// throws or is interrupted by the scope closing, raises an ending with all three flags false. Listeners run as
        /// Volund callbacks: calls that are refused inside a callback, such as a new claim, are refused here too.</summary>
        public event Action<HoldEnding> OperationEnded
        {
            add { if (value != null) endingListeners.Add(new ConsumerAction<HoldEnding>(value)); }
            remove
            {
                for (int i = endingListeners.Count - 1; i >= 0; i--)
                    if (endingListeners[i].Wraps(value)) { endingListeners.RemoveAt(i); break; }
            }
        }

        internal void NotifyEnding(HoldEnding ending)
        {
            if (endingListeners.Count == 0) return;
            foreach (var listener in endingListeners.ToArray())
            {
                listener.Notify(service.Guard, ending, out var error);
                if (error != null) World.Warn(error);
            }
        }

        /// <summary>Request a hold. The payer supplies an atomic debit and its matching refund. All three callbacks are
        /// required (ArgumentNullException). When the request fails a local check, outcome runs before this method
        /// returns. The ticket leaves <see cref="HoldTicket.Pending"/> (<see cref="HoldOutcomeKind.Committed"/> or
        /// <see cref="HoldOutcomeKind.Aborted"/>) at most 3P + C after the request when no payment was taken, and at
        /// most S + 3P + C + 60 seconds after payment, with S the requested seconds and P and C this scope's registered
        /// rules; an abort after payment refunds once. These are upper bounds; a later release may only lower them.
        /// <paramref name="payload"/> is at most 1,024 bytes: a null or larger payload returns a ticket already
        /// Aborted, and nothing is sent. A target that already has an operation in any scope, paid or not, is refused
        /// before payment. Tickets live in memory only: if the payer process crashes before settling a ticket, the
        /// ticket and its callbacks are lost.</summary>
        public HoldTicket Request(ObjectKey target, byte[] payload, double seconds, Func<bool> tryPay,
            Action<HoldOutcome> refund, Action<HoldOutcome> outcome)
        {
            if (refund == null || outcome == null) throw new ArgumentNullException();
            var frame = new HoldFrame { Op = HoldOp.Request, Id = World.NewId(), Receipt = World.NewId(), Target = target,
                Seconds = seconds, Session = Peers.Server, Sequence = ++service.NextRequest };
            var t = new HoldTicket(frame, tryPay, refund, outcome) { RequestConnection = Peers.Connection(Peers.Server) };
            if (closing || disposed || !World.Available || !target.IsValid || payload == null || payload.Length > 1024 ||
                !(seconds > 0 && seconds <= max) || Peers.Connection(Peers.Server).Peer == 0)
            {
                Finish(t, frame, HoldOutcomeKind.Aborted);
                return t;
            }
            frame.WorldUid = World.WorldUid;
            frame.Payload = (byte[])payload.Clone();
            tickets.Add(t.Id, t);
            service.Know(t.Id, RetireSeconds);
            t.Next = World.Now + .25;
            t.ConfirmBy = World.Now + 3 * prepare + confirm;
            channel.ToServer(frame.Encode());
            return t;
        }

        /// <summary>Release the requester's own operation, or any local server operation. On the server it ends at once. On a
        /// requester, true means a release was sent for a ticket still known here: the outcome callback reports how it
        /// settled.</summary>
        public bool Release(Guid holdId)
        {
            if (closing || disposed) return false;
            if (Peers.IsServer && operations.TryGetValue(holdId, out var op))
            {
                End(op, "Released");
                return true;
            }
            if (!tickets.TryGetValue(holdId, out var t)) return false;
            t.Releasing = true;
            channel.ToServer(t.Frame.Copy(HoldOp.Release).Encode());
            return true;
        }

        /// <summary>Append this scope's unexpired replicated snapshot and return the number appended. Returns 0 when the body
        /// is not loaded here or there is no server connection. The snapshot is this machine's replica: after a release it
        /// can remain until the clear arrives or its deadline passes.</summary>
        public int Read(ObjectKey target, List<HoldObservation> into)
        {
            if (into == null) throw new ArgumentNullException(nameof(into));
            if (!ReadNote(target, out var note)) return 0;
            into.Add(note);
            return 1;
        }

        private bool ReadNote(ObjectKey target, out HoldObservation note)
        {
            note = default;
            return !closing && !disposed && target.IsValid && Peers.Connection(Peers.Server).Peer != 0 &&
                World.Loaded(target) != null && HoldNote.Read(World.Read(target, HoldNote.Name), target, scopeId,
                    World.WorldUid, Peers.Server, World.WorldTime, out note);
        }

        /// <summary>Ask for an early authoritative snapshot when a locally owned body carries a live note. True when the
        /// request was sent or queued. The server answers only the body's current owner, for the current revision, at most
        /// once per ResendSeconds.</summary>
        public bool Refresh(ObjectKey target)
        {
            if (!ReadNote(target, out var note) || World.Owner(target) != Peers.Local) return false;
            var refresh = new HoldFrame { Op = HoldOp.Refresh, Id = note.HoldId, Target = target,
                WorldUid = World.WorldUid, Session = Peers.Server, Revision = note.Revision };
            return Sent(channel.ToServer(refresh.Encode()));
        }

        private void Finish(HoldTicket t, HoldFrame frame, HoldOutcomeKind kind)
        {
            if (kind == HoldOutcomeKind.Ended ? !t.Committed : !t.Pending) return;
            t.Pending = false;
            t.Committed = kind == HoldOutcomeKind.Committed;
            if (!t.Committed) tickets.Remove(t.Id);
            var outcome = new HoldOutcome(frame, kind);
            if (kind == HoldOutcomeKind.Aborted && t.Paid)
            {
                t.Paid = false;
                t.Refund.Notify(service.Guard, outcome, out var error);
                if (error != null) World.Warn(error);
            }
            t.Outcome.Notify(service.Guard, outcome, out var fault);
            if (fault != null) World.Warn(fault);
        }

        private void Payer(HoldFrame f)
        {
            if (f.Op == HoldOp.Ended || f.Op == HoldOp.Committed)
                channel.ToServer(f.Copy(HoldOp.Settled).Encode());
            if (!tickets.TryGetValue(f.Id, out var t) || t.Frame.Receipt != f.Receipt) return;
            switch (f.Op)
            {
                case HoldOp.Confirm:
                    if (!t.Pending || t.Releasing ||
                        !t.Attempted && (World.Now >= t.ConfirmBy || !Peers.IsCurrent(t.RequestConnection))) return;
                    if (!t.Attempted)
                    {
                        t.Attempted = true;
                        t.Paying = true;
                        bool valid = t.Pay.Call(service.Guard, _ => !closing && !disposed, this, out var paid, out var error);
                        t.Paying = false;
                        t.Paid = paid;
                        if (paid)
                        {
                            World.Paid(t.Id);
                            t.ConfirmBy = World.Now + t.Frame.Seconds + 3 * prepare + confirm + ReceiptSeconds;
                        }
                        if (error != null) World.Warn(error);
                        if (!valid)
                        {
                            var stopped = t.Frame.Copy(HoldOp.Release);
                            stopped.Reason = "Scope closed during payment";
                            channel.ToServer(stopped.Encode());
                            Finish(t, stopped, HoldOutcomeKind.Aborted);
                            return;
                        }
                    }
                    channel.ToServer(t.Frame.Copy(t.Paid ? HoldOp.Paid : HoldOp.Unpaid).Encode());
                    break;
                case HoldOp.Missing:
                    f.Deadline = t.Frame.Deadline;
                    Finish(t, f, t.Committed ? HoldOutcomeKind.Ended : HoldOutcomeKind.Aborted);
                    break;
                case HoldOp.Committed:
                    if (t.Pending) t.EndBy = World.Now + Left(f, t.Frame.Seconds) + confirm;
                    t.Asked = 0;
                    t.Frame.Deadline = f.Deadline;
                    Finish(t, f, HoldOutcomeKind.Committed);
                    break;
                case HoldOp.Aborted: Finish(t, f, HoldOutcomeKind.Aborted); break;
                case HoldOp.Ended:
                    if (t.Pending) Finish(t, f, HoldOutcomeKind.Committed);
                    Finish(t, f, HoldOutcomeKind.Ended);
                    break;
            }
        }

        internal void Receive(PeerConnection connection, bool fromServer, HoldFrame f)
        {
            if (!Peers.IsCurrent(connection) || f == null || f.Session != Peers.Server || f.WorldUid != World.WorldUid) return;
            if (service.Retired(f.Id)) { Retired(connection, fromServer, f); return; }
            if (fromServer) { Payer(f); if (!closing || f.Op == HoldOp.Empty || f.Op == HoldOp.Revoke) Owner(f); }
            if (Peers.IsServer) Server(connection, f);
        }

        private void Retired(PeerConnection connection, bool fromServer, HoldFrame f)
        {
            if (fromServer && (f.Op == HoldOp.Revoke || f.Op == HoldOp.Empty)) Owner(f);
            if (Peers.IsServer && f.Receipt != Guid.Empty && (f.Op == HoldOp.Request || f.Op == HoldOp.Query || f.Op == HoldOp.Release))
                Reply(connection, f, HoldOp.Missing, "Operation is no longer active", 0);
        }

        internal const string ServerGone = "Server connection ended";
        internal const string NoEndHeard = "No ending heard from the server";
        private const int QuestionsUntilSilent = 3;
        private bool Silent(HoldTicket t) => t.Asked > QuestionsUntilSilent || t.Asked == QuestionsUntilSilent && World.Now >= t.Next;
        private double Left(HoldFrame committed, double seconds)
        {
            double left = committed.Deadline - World.WorldTime;
            return double.IsFinite(left) ? Math.Min(Math.Max(left, 0), seconds) : seconds;
        }

        private double RetireSeconds => max + 3 * prepare + Math.Max(confirm, service.LongestConfirm) + ReceiptSeconds;

        internal void Update()
        {
            while (!disposed && inbox.Count > 0)
            {
                var msg = inbox.Dequeue();
                Receive(msg.Connection, msg.FromServer, HoldFrame.Decode(msg.Payload));
            }
            if (disposed) return;
            if (tickets.Count != 0) foreach (var t in tickets.Values.ToArray())
            {
                if (t.Pending && !t.Attempted && !Peers.IsCurrent(t.RequestConnection))
                {
                    var lost = t.Frame.Copy(HoldOp.Aborted);
                    lost.Reason = "Requester connection ended before payment";
                    Finish(t, lost, HoldOutcomeKind.Aborted);
                    continue;
                }
                if (t.Pending && World.Now >= t.ConfirmBy)
                {
                    var expired = t.Frame.Copy(HoldOp.Release);
                    expired.Reason = t.Attempted ? "Payment outcome unavailable" : "No payment confirmation";
                    channel.ToServer(expired.Encode());
                    Finish(t, expired, HoldOutcomeKind.Aborted);
                    continue;
                }
                if (Peers.Server == 0 || Peers.Connection(Peers.Server).Peer == 0)
                {
                    t.Asked = 0;
                    if (t.Committed && World.Now >= t.EndBy)
                    {
                        var gone = t.Frame.Copy(HoldOp.Ended);
                        gone.Reason = ServerGone;
                        Finish(t, gone, HoldOutcomeKind.Ended);
                    }
                    continue;
                }
                if (t.Frame.Session != Peers.Server)
                {
                    Finish(t, t.Frame, t.Committed ? HoldOutcomeKind.Ended : HoldOutcomeKind.Aborted);
                    continue;
                }
                if (t.Committed && World.Now >= t.EndBy + confirm && Silent(t))
                {
                    var unheard = t.Frame.Copy(HoldOp.Ended);
                    unheard.Reason = NoEndHeard;
                    Finish(t, unheard, HoldOutcomeKind.Ended);
                    continue;
                }
                if (World.Now < t.Next) continue;
                t.Next = World.Now + (t.Committed ? 1 : .25);
                var op = t.Releasing ? HoldOp.Release : t.Attempted || t.Committed ? HoldOp.Query : HoldOp.Request;
                var request = t.Frame.Copy(op);
                if (op != HoldOp.Request) request.Payload = Array.Empty<byte>();
                channel.ToServer(request.Encode());
                if (op != HoldOp.Request) t.Asked++;
            }
            if (disposed) return;
            TickOwner();
            if (disposed) return;
            if (Peers.IsServer) TickServer();
            if (closing && tickets.Count == 0 && operations.Count == 0 && emptyRecords.Count == 0) Close();
        }

        internal void Reset(string reason)
        {
            foreach (var op in operations.Values) QueueEnding(op, reason);
            foreach (var driver in drivers.Values) driver.Lease.Dispose();
            drivers.Clear(); versions.Clear(); refused.Clear(); revoked.Clear(); unloaded.Clear(); emptyRecords.Clear(); requests.Clear();
            operations.Clear(); byTarget.Clear(); receipts.Clear(); inbox.Clear();
        }
        /// <summary>Close this scope and release its local claims. Its local claims go at once, but the scope can stay
        /// closing for a while: until then <c>BodyHolds.IsClosing(source)</c> is true and registering the same source
        /// again throws <see cref="ArgumentException"/>. With S the requested seconds and P, C as registered, it closes:
        /// <list type="bullet">
        /// <item>on the server or host, once each operation it ended here has its clear acknowledged by the body's owner
        /// (about a round trip), at the latest max(<see cref="BodyHoldRules.MaxSeconds"/>, C) after this call
        /// (60 seconds at the defaults); an owner whose own scope for this source is disposed, or that no longer owns the
        /// body's object, never acknowledges, so its clears take that full time;</item>
        /// <item>on a payer, once each of its tickets has its final outcome: a ticket not yet paid at most 3P + C after
        /// its request (5 seconds at the defaults), and on the next update if the server connection ends before its payment
        /// callback has run; a paid ticket not yet
        /// committed at most S + 3P + C + 60 seconds after payment; a committed ticket when the server answers its release,
        /// or with no server connection at most the world seconds it had left at commit plus C after commit (S + C at
        /// most, 62 seconds at the defaults), at once on joining a different server, and, still connected to a server that
        /// no longer answers for the hold, at most S + 2C after commit (64 seconds at the defaults) or about four seconds
        /// after the server's last answer, whichever is later. Time for which the world's clock stood still, as in a paused
        /// single-player game, comes on top.</item>
        /// </list>
        /// A host has both roles. While connected, a disposed payer's tickets are released and the server answers within
        /// about a round trip.</summary>
        public void Dispose()
        {
            if (closing || disposed) return;
            closing = true;
            foreach (var op in operations.Values.ToArray()) End(op, "Scope closed");
            foreach (var t in tickets.Values) t.Releasing = true;
            foreach (var d in drivers.Values)
            {
                if (d.Live != null) World.Remove(d.Key, d.Live.Id, publish: false);
                d.Lease.Dispose();
            }
            drivers.Clear();
            unloaded.Clear();
            if (tickets.Count == 0 && emptyRecords.Count == 0) Close();
        }

        internal void Close()
        {
            if (disposed) return;
            const string reason = "Body hold service stopped";
            disposed = true;
            foreach (var t in tickets.Values.ToArray())
            {
                if (t.Paying) continue;
                var end = t.Frame.Copy(HoldOp.Release);
                end.Reason = reason;
                Finish(t, end, t.Committed ? HoldOutcomeKind.Ended : HoldOutcomeKind.Aborted);
                if (Peers.IsCurrent(Peers.Connection(Peers.Server))) channel.ToServer(end.Encode());
            }
            foreach (var target in emptyRecords.Keys) service.Dispatch.Forget(target, source);
            foreach (var op in operations.Values)
            {
                service.Targets.Remove(op.Frame.Target);
                service.Dispatch.Forget(op.Frame.Target, source);
            }
            foreach (var op in operations.Values)
            {
                Reply(op.Payer, ForPayer(op), op.Phase == Phase.Running ? HoldOp.Ended : HoldOp.Aborted,
                    reason, op.Frame.Deadline);
            }
            foreach (var op in operations.Values) World.Remove(op.Frame.Target, op.Frame.Id, publish: false);
            foreach (var driver in drivers.Values)
                if (driver.Live != null) World.Remove(driver.Key, driver.Live.Id, publish: false);
            Reset(reason);
            channel.Dispose();
            service.Remove(this);
        }
    }
}
