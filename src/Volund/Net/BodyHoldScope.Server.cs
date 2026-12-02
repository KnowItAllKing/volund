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
            internal bool Settled;
            internal (bool Player, long Id) Identity;
            internal Phase Phase;
            internal double Until, Next, RefreshAfter;
        }
        private sealed class Receipt
        {
            internal Guid Secret;
            internal PeerConnection Destination;
            internal double Retry;
            internal double Deadline;
            internal string Reason;
        }
        // The payer numbers requests within its connection. Remember reordered arrivals
        // in a fixed window and discard older starts even after their receipts are settled.
        private sealed class RequestWindow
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
        private readonly Dictionary<Guid, Operation> operations = new Dictionary<Guid, Operation>();
        private readonly Dictionary<Guid, Receipt> receipts = new Dictionary<Guid, Receipt>();
        private readonly Dictionary<ObjectKey, (HoldFrame Frame, double Until)> emptyRecords = new Dictionary<ObjectKey, (HoldFrame, double)>();
        private readonly Dictionary<PeerConnection, (Guid Epoch, double Stamp)> probes = new Dictionary<PeerConnection, (Guid, double)>();
        internal int Count((bool Player, long Id) payer) => operations.Values.Count(op => op.Identity == payer);

        private void Server(PeerConnection from, HoldFrame f)
        {
            if (f.Op == HoldOp.Revoked)
            {
                service.Authority.Acknowledge(this, f, from);
                return;
            }
            if (f.Op == HoldOp.Probe)
            {
                if (f.Probe >= 0 && (!probes.TryGetValue(from, out var prior) || f.Probe >= prior.Stamp)) probes[from] = (f.ProbeEpoch, f.Probe);
                return;
            }
            if (f.Id == Guid.Empty) return;
            if (f.Op == HoldOp.Seen && emptyRecords.TryGetValue(f.Target, out var cleared) &&
                f.Id == cleared.Frame.Id && f.Revision == cleared.Frame.Revision && from == Peers.Connection(World.Owner(f.Target)))
            {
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
                service.Dispatch.Refresh(op.Frame.Target, from, World.Now, source);
                op.RefreshAfter = World.Now + resend;
            }
            if (f.Op == HoldOp.Rejected) End(op, f.Reason);
            else if (f.Op == HoldOp.Started && op.Phase == Phase.Starting && World.WorldTime < op.Frame.Deadline)
            {
                op.Phase = Phase.Running;
                op.Until = double.PositiveInfinity;
                Reply(op.Payer, ForPayer(op), HoldOp.Committed, "", op.Frame.Deadline);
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
        private void Reply(PeerConnection to, HoldFrame frame, HoldOp kind, string reason, double deadline)
        {
            if (!Peers.IsCurrent(to)) return;
            var reply = frame.Copy(kind);
            reply.Reason = reason; reply.Deadline = deadline;
            reply.Data = reply.Payload = Array.Empty<byte>();
            channel.ToPeer(to.Peer, reply.Encode());
        }
        private void AbortRequest(PeerConnection from, HoldFrame f, string reason)
        {
            Reply(from, f, HoldOp.Aborted, reason, 0);
        }

        private void Admit(PeerConnection from, HoldFrame f)
        {
            var who = World.Identity(from.Peer);
            var payer = who.ReportedPlayerId == 0 ? (false, from.Peer) : (true, who.ReportedPlayerId);
            if (closing || !(f.Seconds > 0 && f.Seconds <= max) || !f.Target.IsValid ||
                service.Targets.Count >= 512 || receipts.Count + operations.Count >= 1024 || operations.Count >= maxLive || service.Count(payer) >= 4 || Count(payer) >= perPayer ||
                service.Targets.ContainsKey(f.Target))
            { AbortRequest(from, f, "Invalid request, occupied body or capacity reached"); return; }
            var original = new HoldFrame { Id = f.Id, Target = f.Target, Session = Peers.Server, WorldUid = World.WorldUid, Player = who.ReportedPlayerId,
                Requester = from.Peer, Revision = ++service.Revision, Payload = f.Payload, Seconds = f.Seconds };
            if (!admit.Call(service.Guard, new HoldRequest(original, who), null, _ => !closing && !disposed, this, out var refusal, out var error) ||
                error != null || refusal != null)
            { AbortRequest(from, f, error ?? refusal ?? "Scope closed"); return; }
            var op = new Operation { Frame = original, Payer = from, Identity = payer, Secret = f.Receipt, Until = World.Now + prepare + service.Authority.Wait(f.Target, World.Now) };
            op.Owner = Current(op);
            emptyRecords.Remove(f.Target);
            service.Dispatch.Forget(f.Target, source);
            operations.Add(f.Id, op);
            service.Targets.Add(f.Target, this);
        }

        private void TickServer()
        {
            foreach (var pair in emptyRecords.ToArray())
            {
                if (World.Now >= pair.Value.Until)
                {
                    emptyRecords.Remove(pair.Key);
                    service.Dispatch.Forget(pair.Key, source);
                }
                else service.Dispatch.Track(pair.Key, Peers.Connection(World.Owner(pair.Key)), World.Now, resend, source);
            }
            foreach (var stale in requests.Keys.Where(p => !Peers.IsCurrent(p)).ToArray()) requests.Remove(stale);
            foreach (var pair in receipts)
            {
                var r = pair.Value;
                if (!Peers.IsCurrent(r.Destination) || World.Now < r.Retry) continue;
                r.Retry = World.Now + 1;
                Reply(r.Destination, new HoldFrame { Session = Peers.Server, WorldUid = World.WorldUid, Id = pair.Key, Receipt = r.Secret },
                    HoldOp.Ended, r.Reason, r.Deadline);
            }
            foreach (var stale in probes.Keys.Where(p => !Peers.IsCurrent(p)).ToArray()) probes.Remove(stale);
            foreach (var op in operations.Values.ToArray())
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
                    }
                    op.Owner = current;
                    service.Dispatch.Track(f.Target, current, World.Now, resend, source);
                    continue;
                }
                if (current != op.Owner || current.Peer == 0 || !Peers.IsCurrent(op.Payer))
                { End(op, "Reservation no longer available"); continue; }
                if (World.Now < op.Next || service.Authority.Wait(f.Target, World.Now) > 0) continue;
                op.Next = World.Now + Math.Min(.25, prepare / 3);
                if (op.Phase == Phase.Offering)
                {
                    var offer = f.Copy(HoldOp.Offer);
                    Stamp(offer, current);
                    channel.ToPeer(current.Peer, offer.Encode());
                }
                else channel.ToPeer(op.Payer.Peer, ForPayer(op).Encode());
            }
        }
        internal bool Snapshot(ObjectKey key, PeerConnection to)
        {
            if (emptyRecords.TryGetValue(key, out var empty))
                return Sent(channel.ToPeer(to.Peer, empty.Frame.Encode()));
            var op = operations.Values.FirstOrDefault(o => o.Frame.Target.Equals(key));
            if (op == null || Current(op) != to || !service.Authority.Allows(this, op.Frame, to, World.Now)) return false;
            var f = op.Frame.Copy(HoldOp.Live);
            Stamp(f, to);
            f.ConfirmFor = confirm;
            if (!Sent(channel.ToPeer(to.Peer, f.Encode()))) return false;
            service.Authority.Confirm(this, f, to, World.Now);
            return true;
        }

        private void Stamp(HoldFrame f, PeerConnection to)
        {
            if (probes.TryGetValue(to, out var probe))
            {
                f.ProbeEpoch = probe.Epoch;
                f.Probe = probe.Stamp;
            }
            else f.Probe = -1;
        }

        internal void SendRevocation(PeerConnection to, HoldFrame revoke) => channel.ToPeer(to.Peer, revoke.Encode());
        internal bool MatchesNote(ObjectKey target, byte[] bytes) =>
            HoldNote.Read(bytes, target, scopeId, World.WorldUid, Peers.Server, World.WorldTime, out var note) &&
            operations.TryGetValue(note.HoldId, out var op) && op.Phase >= Phase.Starting &&
            op.Frame.Target.Equals(target) && note.Revision == op.Frame.Revision && note.Start == op.Frame.Start &&
            note.Deadline == op.Frame.Deadline && note.PayerPlayerId == op.Frame.Player;

        private static bool Sent(SendResult status) => status == SendResult.Sent || status == SendResult.Queued;

        private void End(Operation op, string reason)
        {
            var f = op.Frame;
            if (!operations.Remove(f.Id)) return;
            service.Authority.Withdraw(this, f);
            World.Remove(f.Target, f.Id);
            service.Targets.Remove(f.Target);
            service.Dispatch.Forget(f.Target, source);
            var finished = op.Phase == Phase.Running;
            if (finished && !op.Settled)
                receipts.Add(f.Id, new Receipt { Secret = op.Secret, Destination = op.Payer, Retry = World.Now + 1,
                    Deadline = f.Deadline, Reason = reason });
            var empty = f.Copy(HoldOp.Empty);
            empty.Revision = ++service.Revision; empty.Payload = empty.Data = Array.Empty<byte>();
            var current = Current(op);
            emptyRecords[f.Target] = (empty, World.Now + Math.Max(max, confirm));
            service.Dispatch.Track(f.Target, current, World.Now, resend, source);
            Reply(op.Payer, ForPayer(op), finished ? HoldOp.Ended : HoldOp.Aborted, reason, f.Deadline);
        }
    }
}
