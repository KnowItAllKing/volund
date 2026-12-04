using System;
using System.Collections.Generic;
using System.Linq;
using Volund.Contracts;
using Volund.Net;

namespace Volund
{
    public sealed partial class BodyHoldScope
    {
        private enum Phase { Offering, Confirming, Starting, Running }
        private sealed class Operation
        {
            internal HoldFrame Frame;
            internal PeerConnection Payer, Owner;
            internal Guid Secret;
            internal bool Settled, HasSnapshot, DriveGrantSent;
            internal double LastSent;
            internal (bool Player, long Id) Identity;
            internal Phase Phase;
            internal double Until, Next, RefreshAfter;
        }
        private sealed class Receipt
        {
            internal Guid Secret;
            internal PeerConnection Destination;
            internal (bool Player, long Id) Identity;
            internal double Retry, Expires;
            internal double Deadline;
            internal string Reason;
        }
        // The payer numbers requests within its connection. Remember reordered arrivals
        // in a fixed window and discard older starts even after their receipts are settled.
        internal sealed class RequestWindow
        {
            internal long Highest;
            private readonly long[] sequence = new long[512];
            internal bool Take(long n)
            {
                if (n <= 0 || n <= Highest - sequence.Length || sequence[n % sequence.Length] == n) return false;
                Highest = Math.Max(n, Highest);
                sequence[n % sequence.Length] = n;
                return true;
            }
        }
        private readonly Dictionary<PeerConnection, RequestWindow> requests = new Dictionary<PeerConnection, RequestWindow>();
        private readonly List<PeerConnection> departed = new List<PeerConnection>();
        private readonly Dictionary<Guid, Operation> operations = new Dictionary<Guid, Operation>();
        private readonly Dictionary<Guid, Receipt> receipts = new Dictionary<Guid, Receipt>();
        private readonly Dictionary<ObjectKey, (HoldFrame Frame, double Until, PeerConnection Owner)> emptyRecords = new();
        internal const double ReceiptSeconds = 60;
        private const int ReceiptLimit = 1024;
        // The connection's own slots count too: its key moves between peer and player ID as its character comes and goes.
        internal int Count((bool Player, long Id) payer, PeerConnection from) =>
            operations.Values.Count(op => op.Identity == payer || op.Payer == from) + receipts.Values.Count(r => r.Identity == payer || r.Destination == from);
        private readonly Dictionary<ObjectKey, Operation> byTarget = new Dictionary<ObjectKey, Operation>();
        internal int CountOwner(PeerConnection owner) => operations.Values.Count(op => Current(op) == owner);
        internal int RunningCount
        {
            get
            {
                int n = 0;
                foreach (var o in operations.Values) if (o.Phase == Phase.Running) n++;
                return n;
            }
        }
        internal IEnumerable<(ObjectKey Target, PeerConnection Owner, double Deadline, long Revision, bool Sent)> Running =>
            operations.Values.Where(o => o.Phase == Phase.Running).Select(o => (o.Frame.Target, Current(o), o.Frame.Deadline, o.Frame.Revision, o.LastSent != 0));
        internal void EndOverflow(ObjectKey key) => End(byTarget[key], "Owner renewal capacity reached");

        private void Server(PeerConnection from, HoldFrame f)
        {
            if (f.Op == HoldOp.Revoked)
            {
                service.Authority.Acknowledge(this, f, from);
                return;
            }
            if (f.Id == Guid.Empty) return;
            if (f.Op == HoldOp.Seen && emptyRecords.TryGetValue(f.Target, out var cleared) &&
                f.Id == cleared.Frame.Id && f.Revision == cleared.Frame.Revision && from == Peers.Connection(World.Owner(f.Target)))
            {
                service.Authority.Withdraw(this, cleared.Frame);
                emptyRecords.Remove(f.Target);
                service.Dispatch.Forget(f.Target, source);
                return;
            }
            if (!operations.TryGetValue(f.Id, out var op))
            {
                if (receipts.TryGetValue(f.Id, out var saved))
                {
                    if (f.Receipt != saved.Secret) return;
                    if (f.Op == HoldOp.Settled) receipts.Remove(f.Id);
                    else if (f.Op == HoldOp.Request || f.Op == HoldOp.Query || f.Op == HoldOp.Release)
                        Reply(from, f, HoldOp.Ended, saved.Reason, saved.Deadline);
                    return;
                }
                if (f.Receipt == Guid.Empty) return;
                if (f.Op == HoldOp.Request || f.Op == HoldOp.Release)
                {
                    if (!requests.TryGetValue(from, out var seen)) requests.Add(from, seen = new RequestWindow());
                    if (seen.Take(f.Sequence) && f.Op == HoldOp.Request) { Admit(from, f); return; }
                }
                if (f.Op == HoldOp.Query || f.Op == HoldOp.Release || f.Op == HoldOp.Request)
                    Reply(from, f, HoldOp.Missing, "Operation is no longer active", 0);
                return;
            }
            if (f.Op == HoldOp.Settled && op.Secret == f.Receipt && op.Phase == Phase.Running)
            {
                op.Settled = true;
                return;
            }
            if (f.Op == HoldOp.Request || f.Op == HoldOp.Query || f.Op == HoldOp.Release)
            {
                if (op.Secret != f.Receipt) return;
                op.Payer = from;
                if (f.Op == HoldOp.Release) End(op, "Released");
                else if (op.Phase == Phase.Running) Reply(from, f, HoldOp.Committed, "", op.Frame.Deadline);
                return;
            }
            if (f.Op == HoldOp.Paid || f.Op == HoldOp.Unpaid)
            {
                if (from != op.Payer || op.Secret != f.Receipt || op.Phase != Phase.Confirming) return;
                if (f.Op == HoldOp.Unpaid || World.Now >= op.Until || Current(op) != op.Owner)
                { End(op, "Payment declined or reservation expired"); return; }
                op.Phase = Phase.Starting;
                op.Frame.Start = World.WorldTime;
                op.Frame.Deadline = op.Frame.Start + op.Frame.Seconds;
                op.Frame.Revision = ++service.Revision;
                op.Until = World.Now + prepare;
                return;
            }
            if (from != op.Owner || from != Current(op) || World.Now >= op.Until) return;
            if (op.Phase == Phase.Offering && (f.Op == HoldOp.Ready || f.Op == HoldOp.Decline))
            {
                if (f.Op == HoldOp.Decline) { End(op, f.Reason); return; }
                op.Frame.Data = f.Data;
                op.Phase = Phase.Confirming;
                op.Until = World.Now + prepare;
                op.Next = 0;
            }
            if (f.Revision != op.Frame.Revision || op.Phase < Phase.Starting) return;
            if (f.Op == HoldOp.Refresh && World.Now >= op.RefreshAfter)
            {
                op.HasSnapshot = false;
                service.Dispatch.Refresh(op.Frame.Target, from, World.Now, source);
                op.RefreshAfter = World.Now + resend;
            }
            if (f.Op == HoldOp.Started) op.HasSnapshot = true;
            if (f.Op == HoldOp.Rejected) End(op, f.Reason);
            else if (f.Op == HoldOp.Started && op.Phase == Phase.Starting && World.WorldTime < op.Frame.Deadline)
            {
                op.Phase = Phase.Running;
                op.Until = double.PositiveInfinity;
                Reply(op.Payer, ForPayer(op), HoldOp.Committed, "", op.Frame.Deadline, keep: true);
            }
        }

        private PeerConnection Current(Operation op) => Peers.Connection(World.Owner(op.Frame.Target));
        private static HoldFrame ForPayer(Operation op)
        {
            var f = op.Frame.Copy(HoldOp.Confirm);
            f.Receipt = op.Secret;
            f.Data = f.Payload = Array.Empty<byte>();
            return f;
        }
        private double ReplyKeepSeconds => Math.Min(ChannelOptions.MaxKeepSeconds, 3 * prepare + confirm);
        private void Reply(PeerConnection to, HoldFrame frame, HoldOp kind, string reason, double deadline, bool keep = false)
        {
            if (!Peers.IsCurrent(to)) return;
            var reply = frame.Copy(kind);
            reply.Reason = reason; reply.Deadline = deadline;
            reply.Data = reply.Payload = Array.Empty<byte>();
            if (keep) channel.ToPeerKept(to, reply.Encode(), ReplyKeepSeconds);
            else channel.ToPeer(to, reply.Encode());
        }
        private void AbortRequest(PeerConnection from, HoldFrame f, string reason)
        {
            Reply(from, f, HoldOp.Aborted, reason, 0, keep: true);
        }

        private void Admit(PeerConnection from, HoldFrame f)
        {
            service.Know(f.Id, RetireSeconds);
            var who = World.Identity(from.Peer);
            var payer = who.ReportedPlayerId == 0 ? (false, from.Peer) : (true, who.ReportedPlayerId);
            if (closing || !(f.Seconds > 0 && f.Seconds <= max) || !f.Target.IsValid ||
                service.Targets.Count >= 512 || operations.Count >= maxLive || service.Count(payer, from) >= 4 || Count(payer, from) >= perPayer ||
                service.Targets.ContainsKey(f.Target))
            { AbortRequest(from, f, "Invalid request, occupied body or capacity reached"); return; }
            var owner = Peers.Connection(World.Owner(f.Target));
            if (owner.Peer == 0 || service.CountOwner(owner) >= HoldDispatch.AdmissionLimit(resend))
            { AbortRequest(from, f, owner.Peer == 0 ? "No connected body owner" : "Owner admission capacity reached"); return; }
            var original = new HoldFrame { Id = f.Id, Target = f.Target, Session = Peers.Server, WorldUid = World.WorldUid, Player = who.ReportedPlayerId,
                Requester = from.Peer, Revision = ++service.Revision, Payload = f.Payload, Seconds = f.Seconds };
            var op = new Operation { Frame = original, Payer = from, Identity = payer, Secret = f.Receipt };
            if (!admit.Call(service.Guard, new HoldRequest(original, who), null, _ => !closing && !disposed, this, out var refusal, out var error) ||
                error != null || refusal != null)
            {
                var reason = error ?? (refusal == HoldOutcome.PauseRefused ? "Ineligible" : refusal) ?? "Scope closed";
                QueueEnding(op, reason);
                AbortRequest(from, f, reason);
                return;
            }
            op.Until = World.Now + prepare + service.Authority.Wait(f.Target, World.Now);
            op.Owner = Current(op);
            if (emptyRecords.Remove(f.Target, out var oldClear)) service.Authority.Withdraw(this, oldClear.Frame);
            service.Dispatch.Forget(f.Target, source);
            operations.Add(f.Id, op);
            byTarget.Add(f.Target, op);
            service.Targets.Add(f.Target, this);
        }

        private void TickServer()
        {
            if (emptyRecords.Count != 0) foreach (var pair in emptyRecords.ToArray())
            {
                if (World.Now >= pair.Value.Until || service.Targets.ContainsKey(pair.Key))
                {
                    service.Authority.Withdraw(this, pair.Value.Frame);
                    emptyRecords.Remove(pair.Key);
                    service.Dispatch.Forget(pair.Key, source);
                }
                else
                {
                    var owner = Peers.Connection(World.Owner(pair.Key));
                    var clear = pair.Value;
                    if (owner != clear.Owner)
                    {
                        service.Authority.Withdraw(this, clear.Frame);
                        clear.Owner = owner;
                        clear.Frame.Revision = ++service.Revision;
                        emptyRecords[pair.Key] = clear;
                    }
                    service.Dispatch.Track(pair.Key, owner, World.Now, resend, source, priority: 4);
                }
            }
            Sweep.Departed(requests, Peers, departed);
            if (receipts.Count != 0) foreach (var pair in receipts.ToArray())
            {
                var r = pair.Value;
                if (World.Now >= r.Expires) { receipts.Remove(pair.Key); continue; }
                if (!Peers.IsCurrent(r.Destination) || World.Now < r.Retry) continue;
                r.Retry = World.Now + 1;
                Reply(r.Destination, new HoldFrame { Session = Peers.Server, WorldUid = World.WorldUid, Id = pair.Key, Receipt = r.Secret },
                    HoldOp.Ended, r.Reason, r.Deadline);
            }
            if (operations.Count != 0) foreach (var op in operations.Values.ToArray())
            {
                var f = op.Frame;
                if (World.Now >= op.Until || (op.Phase >= Phase.Starting && World.WorldTime >= f.Deadline))
                { End(op, "Deadline reached"); continue; }
                var current = Current(op);
                if (op.Phase >= Phase.Starting)
                {
                    if (current != op.Owner)
                    {
                        service.Authority.Withdraw(this, f);
                        op.Frame.Revision = ++service.Revision;
                        op.RefreshAfter = 0;
                        op.LastSent = 0;
                        op.HasSnapshot = false;
                    }
                    op.Owner = current;
                    service.Dispatch.Track(f.Target, current, World.Now, resend, source, op.HasSnapshot && op.Phase == Phase.Running,
                        op.LastSent + confirm - HoldDispatch.UrgencySeconds, priority: op.LastSent == 0 || op.Phase == Phase.Running ? 1 : 2);
                    continue;
                }
                if (current != op.Owner || current.Peer == 0 || !Peers.IsCurrent(op.Payer))
                { End(op, "Reservation no longer available"); continue; }
                if (World.Now < op.Next || service.Authority.Wait(f.Target, World.Now) > 0) continue;
                op.Next = World.Now + Math.Min(.25, prepare / 3);
                if (op.Phase == Phase.Offering)
                {
                    var offer = f.Copy(HoldOp.Offer);
                    service.Stamp(offer, current);
                    channel.ToPeer(current.Peer, offer.Encode());
                }
                else channel.ToPeer(op.Payer.Peer, ForPayer(op).Encode());
            }
        }
        internal bool Snapshot(ObjectKey key, PeerConnection to)
        {
            if (emptyRecords.TryGetValue(key, out var empty))
            {
                var clear = empty.Frame;
                if (service.Targets.ContainsKey(key) || Peers.Connection(World.Owner(key)) != to ||
                    !service.Authority.Allows(this, clear, to, World.Now)) return false;
                service.Stamp(clear, to);
                clear.ConfirmFor = confirm;
                if (!Sent(channel.ToPeer(to.Peer, clear.Encode()))) return false;
                service.Authority.Confirm(this, clear, to, World.Now);
                return true;
            }
            if (!byTarget.TryGetValue(key, out var op) || Current(op) != to ||
                service.AwaitingCapacity(key) ||
                !service.Authority.Allows(this, op.Frame, to, World.Now)) return false;
            var f = op.Frame.Copy(HoldOp.Live);
            service.Stamp(f, to);
            f.ConfirmFor = confirm;
            if (!Sent(channel.ToPeer(to.Peer, f.Encode()))) return false;
            op.LastSent = World.Now;
            op.DriveGrantSent = true;
            service.Authority.Confirm(this, f, to, World.Now);
            return true;
        }

        internal double ProbeInterval => Math.Min(.25, confirm / 4);
        internal ulong ScopeId => scopeId;
        internal HoldFrame Renewal(ObjectKey key, PeerConnection owner)
        {
            if (!byTarget.TryGetValue(key, out var op) || !op.HasSnapshot || Current(op) != owner ||
                !service.Authority.Allows(this, op.Frame, owner, World.Now)) return null;
            var f = op.Frame.Copy(HoldOp.Live);
            service.Stamp(f, owner);
            f.ConfirmFor = confirm;
            return f;
        }
        internal void SentRenewal(HoldFrame f, PeerConnection owner)
        {
            var op = byTarget[f.Target];
            op.LastSent = World.Now;
            op.DriveGrantSent = true;
            service.Authority.Confirm(this, f, owner, World.Now);
        }
        internal void SendRevocation(PeerConnection to, HoldFrame revoke) => channel.ToPeer(to.Peer, revoke.Encode());
        internal bool MatchesNote(ObjectKey target, byte[] bytes) =>
            HoldNote.Read(bytes, target, scopeId, World.WorldUid, Peers.Server, World.WorldTime, out var note) &&
            operations.TryGetValue(note.HoldId, out var op) && op.Phase >= Phase.Starting &&
            op.Frame.Target.Equals(target) && note.Revision == op.Frame.Revision && note.Start == op.Frame.Start &&
            note.Deadline == op.Frame.Deadline && note.PayerPlayerId == op.Frame.Player;

        private static bool Sent(SendResult status) => status == SendResult.Sent || status == SendResult.Queued;

        internal void RememberReceipt(Guid id, Guid secret, PeerConnection payer, (bool, long) identity, double deadline, string reason)
        {
            if (receipts.Count >= ReceiptLimit)
                receipts.Remove(receipts.OrderBy(p => p.Value.Expires).First().Key);
            receipts.Add(id, new Receipt { Secret = secret, Destination = payer, Retry = World.Now + 1,
                Deadline = deadline, Reason = reason, Expires = World.Now + ReceiptSeconds, Identity = identity });
        }

        private void End(Operation op, string reason)
        {
            var f = op.Frame;
            if (!operations.Remove(f.Id)) return;
            QueueEnding(op, reason);
            service.Authority.Withdraw(this, f);
            World.Remove(f.Target, f.Id, publish: false);
            service.Targets.Remove(f.Target);
            service.Dispatch.Forget(f.Target, source);
            var finished = op.Phase == Phase.Running;
            byTarget.Remove(f.Target);
            if (finished && !op.Settled)
                RememberReceipt(f.Id, op.Secret, op.Payer, op.Identity, f.Deadline, reason);
            var empty = f.Copy(HoldOp.Empty);
            empty.Revision = ++service.Revision; empty.Payload = empty.Data = Array.Empty<byte>();
            var current = Current(op);
            emptyRecords[f.Target] = (empty, World.Now + Math.Max(max, confirm), current);
            service.Dispatch.Track(f.Target, current, World.Now, resend, source);
            Reply(op.Payer, ForPayer(op), finished ? HoldOp.Ended : HoldOp.Aborted, reason, f.Deadline, keep: true);
        }

        private void QueueEnding(Operation op, string reason) =>
            service.QueueEnding(this, new HoldEnding(op.Frame, reason, op.Phase >= Phase.Starting, op.DriveGrantSent, op.Phase == Phase.Running));
    }
}
