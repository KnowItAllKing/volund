using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Control;

namespace Volund.Net
{
    internal interface IHoldWorld : IOwnerWorld
    {
        long WorldUid { get; }
        double WorldTime { get; }
        BodyLease Claim(object body, Source source, Func<BodyFrame, float, Vector3> step);
        byte[] Read(ObjectKey key, string name);
        void Write(object body, string name, byte[] bytes);
        void Remove(ObjectKey target, Guid id, bool publish, bool confirmAbsence = false);
        void Paid(Guid id);
        void Observed(Guid id, double deadline);
    }

    internal sealed class HoldService
    {
        internal readonly IHoldWorld World;
        internal readonly PeerProtocol Peers;
        internal readonly HoldAuthority Authority;
        internal readonly CallbackGuard Guard;
        internal HoldDispatch Dispatch = new HoldDispatch();
        internal readonly Dictionary<ObjectKey, BodyHoldScope> Targets = new Dictionary<ObjectKey, BodyHoldScope>();
        private readonly Dictionary<Source, BodyHoldScope> scopes = new Dictionary<Source, BodyHoldScope>();
        private readonly Queue<(BodyHoldScope Scope, HoldEnding Ending)> endings = new();
        internal long Revision, NextRequest;
        private long session;
        internal Guid ProbeEpoch { get; private set; }
        internal double LastProbe { get; private set; } = -1;
        private double nextProbe, probeInterval = .25;
        private readonly Dictionary<PeerConnection, (Guid Epoch, double Stamp)> probes = new();
        private readonly Channel renewals;
        private readonly Dictionary<ulong, BodyHoldScope> renewalScopes = new Dictionary<ulong, BodyHoldScope>();
        internal HoldService(IHoldWorld world, PeerProtocol peers, CallbackGuard guard)
        {
            World = world; Peers = peers; Guard = guard; Authority = new HoldAuthority(peers);
            renewals = peers.Open(new Source("volund", "holds.renew.1"), HoldRenewals.MaxBytes, ReceiveRenewals);
        }

        private void ReceiveRenewals(ChannelMessage message)
        {
            if (!Peers.IsCurrent(message.Connection)) return;
            if (Peers.IsServer && message.Payload.Length == HoldFrame.ProbeBytes && HoldFrame.Decode(message.Payload) is HoldFrame f &&
                f.Op == HoldOp.Probe && f.Session == Peers.Server && f.WorldUid == World.WorldUid)
            {
                if (f.Probe >= 0 && (!probes.TryGetValue(message.Connection, out var prior) || f.Probe >= prior.Stamp))
                    probes[message.Connection] = (f.ProbeEpoch, f.Probe);
                return;
            }
            if (!message.FromServer) return;
            HoldRenewals.Read(message.Payload, Peers.Server, World.WorldUid, (scope, frame) =>
            {
                if (renewalScopes.TryGetValue(scope, out var endpoint)) endpoint.Renew(frame);
            });
        }

        private List<HoldDispatch.Target> SendRenewals(PeerConnection owner, List<HoldDispatch.Target> batch)
        {
            var delivered = new List<HoldDispatch.Target>();
            var entries = new List<(ulong, HoldFrame)>();
            foreach (var target in batch)
            {
                if (!scopes.TryGetValue(target.Scope, out var scope)) continue;
                var frame = scope.Renewal(target.Key, owner);
                if (frame == null) continue;
                delivered.Add(target);
                entries.Add((scope.ScopeId, frame));
            }
            if (entries.Count == 0) return delivered;
            var sent = renewals.ToPeer(owner.Peer, HoldRenewals.Encode(Peers.Server, World.WorldUid, entries));
            if (sent != SendResult.Sent && sent != SendResult.Queued) { delivered.Clear(); return delivered; }
            for (int i = 0; i < delivered.Count; i++)
            {
                var endpoint = scopes[delivered[i].Scope];
                endpoint.SentRenewal(entries[i].Item2, owner);
            }
            return delivered;
        }
        internal BodyHoldScope Register(Source source, BodyHoldRules rules)
        {
            var scope = new BodyHoldScope(this, source, rules);
            scopes.Add(source, scope);
            // Grants are shared per body across scopes, so the fence wait is bounded by the longest confirmation any
            // scope has granted with; a disposed scope's grants can outlive it, so this never decreases.
            LongestConfirm = Math.Max(LongestConfirm, rules.ConfirmSeconds);
            probeInterval = Math.Min(probeInterval, scope.ProbeInterval);
            renewalScopes.Add(scope.ScopeId, scope);
            return scope;
        }
        internal int Count((bool Player, long Id) payer) => scopes.Values.Sum(s => s.Count(payer));
        internal int CountOwner(PeerConnection owner) => scopes.Values.Sum(s => s.CountOwner(owner));
        internal double LongestConfirm { get; private set; }
        internal void Remove(Source scope)
        {
            if (scopes.Remove(scope, out var endpoint)) renewalScopes.Remove(endpoint.ScopeId);
            probeInterval = scopes.Values.Select(s => s.ProbeInterval).DefaultIfEmpty(.25).Min();
        }
        internal void Stamp(HoldFrame f, PeerConnection to)
        {
            if (probes.TryGetValue(to, out var sample)) { f.ProbeEpoch = sample.Epoch; f.Probe = sample.Stamp; }
            else f.Probe = -1;
        }

        private void SendProbe()
        {
            if (scopes.Count == 0 || Peers.Connection(Peers.Server).Peer == 0 || World.Now < nextProbe) return;
            if (ProbeEpoch == Guid.Empty) ProbeEpoch = World.NewId();
            LastProbe = World.Now;
            nextProbe = LastProbe + probeInterval;
            renewals.ToServer(new HoldFrame { Op = HoldOp.Probe, Session = Peers.Server, WorldUid = World.WorldUid,
                ProbeEpoch = ProbeEpoch, Probe = LastProbe }.Encode());
        }
        // A new assignment can be displaced by newer position data from a moving
        // former owner. Wait through a game ownership sweep before ending a paid hold.
        internal const double OverflowGrace = 2.5;
        private readonly Dictionary<ObjectKey, (long Revision, double Since)> overflow = new();
        private readonly HashSet<ObjectKey> waitingForSlot = new();
        internal bool AwaitingCapacity(ObjectKey key) => waitingForSlot.Contains(key);

        private void EndOverflow()
        {
            // No owner can be over the limit while fewer holds than the limit run in all.
            int running = 0;
            foreach (var scope in scopes.Values) running += scope.RunningCount;
            if (running <= HoldDispatch.OwnerLimit && overflow.Count == 0)
            {
                waitingForSlot.Clear();
                return;
            }
            EndOverflowBusy();
        }

        // Kept apart from the idle check above: its lambdas capture locals, which costs a closure on every call.
        private void EndOverflowBusy()
        {
            var owners = scopes.Values.SelectMany(s => s.Running).Where(o => o.Owner.Peer != 0).GroupBy(o => o.Owner);
            var excess = new HashSet<ObjectKey>();
            waitingForSlot.Clear();
            foreach (var group in owners.Where(g => g.Count() > HoldDispatch.OwnerLimit))
            {
                // A previously granted body keeps its slot during the grace period.
                // Delay new grants so keeping it alive cannot exhaust the renewal budget.
                int slots = HoldDispatch.OwnerLimit - group.Count(o => o.Sent);
                int rank = 0;
                foreach (var op in group.OrderBy(o => o.Deadline).ThenBy(o => o.Revision))
                {
                    if (++rank <= HoldDispatch.OwnerLimit)
                    {
                        if (op.Sent) continue;
                        if (slots > 0) slots--;
                        else waitingForSlot.Add(op.Target);
                        continue;
                    }
                    if (!op.Sent) waitingForSlot.Add(op.Target);
                    if (!overflow.TryGetValue(op.Target, out var prior) || prior.Revision != op.Revision)
                        overflow[op.Target] = (op.Revision, World.Now);
                    if (World.Now < overflow[op.Target].Since + OverflowGrace)
                        excess.Add(op.Target);
                    else
                        Targets[op.Target].EndOverflow(op.Target);
                }
            }
            foreach (var key in overflow.Keys.Where(key => !excess.Contains(key)).ToArray())
                overflow.Remove(key);
        }
        internal bool NoteIsLive(ObjectKey key, byte[] bytes) =>
            Peers.Connection(Peers.Server).Peer != 0 && HoldNote.Live(bytes, World.WorldUid, Peers.Server, World.WorldTime) &&
            (!Peers.IsServer || Targets.TryGetValue(key, out var scope) && scope.MatchesNote(key, bytes));

        internal void ResetSession()
        {
            session = Peers.Session;
            foreach (var scope in scopes.Values.ToArray()) scope.Reset("Body hold session ended");
            probes.Clear(); ProbeEpoch = Guid.Empty; LastProbe = -1; nextProbe = 0;
            Authority.Clear();
            Targets.Clear(); overflow.Clear(); waitingForSlot.Clear();
            Dispatch = new HoldDispatch();
        }

        internal void Update()
        {
            if (session != Peers.Session) ResetSession();
            SendProbe();
            updating.Clear();
            foreach (var scope in scopes.Values) updating.Add(scope);
            foreach (var scope in updating) scope.Update();
            updating.Clear();
            if (Peers.IsServer)
            {
                Sweep.Departed(probes, Peers, departed);
                EndOverflow();
                Authority.Update(World.Now);
                Dispatch.Tick(World.Now, snapshot ??= (key, target, owner) => scopes.TryGetValue(key, out var scope) && scope.Snapshot(target, owner),
                    renew ??= SendRenewals);
            }
            DeliverEndings();
        }

        internal void QueueEnding(BodyHoldScope scope, HoldEnding ending) => endings.Enqueue((scope, ending));
        internal bool HasEndings => endings.Count != 0;
        internal void DeliverEndings()
        {
            if (Guard.InCallback) return;
            for (int i = endings.Count; i > 0; i--)
            {
                var (scope, ending) = endings.Dequeue();
                scope.NotifyEnding(ending);
            }
        }
        // Kept between frames so an idle update allocates nothing.
        private readonly List<BodyHoldScope> updating = new();
        private readonly List<PeerConnection> departed = new();
        private Func<Source, ObjectKey, PeerConnection, bool> snapshot;
        private Func<PeerConnection, List<HoldDispatch.Target>, List<HoldDispatch.Target>> renew;
        internal void Close()
        {
            foreach (var scope in scopes.Values.ToArray()) scope.Close();
            renewals.Dispose();
        }
    }
}
