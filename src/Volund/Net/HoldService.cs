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
        // Operations this service took part in, as payer, server or owner, kept while frames for them can still arrive.
        private readonly HoldIds known = new HoldIds();
        // Operations a stopped service on this machine took part in. This service never acts on their frames.
        private readonly HoldIds retired = new HoldIds();
        private double nextForget;
        private bool closed;

        internal HoldService(IHoldWorld world, PeerProtocol peers, CallbackGuard guard) : this(world, peers, guard, null) { }

        /// <summary>A fresh service on this machine. With <paramref name="previous"/>, a closed service it replaces: none of
        /// its scopes or operations carry over, but the counters and fences that other machines rely on do.</summary>
        internal HoldService(IHoldWorld world, PeerProtocol peers, CallbackGuard guard, HoldService previous)
        {
            if (previous != null && !previous.closed) throw new InvalidOperationException("Close the previous body hold service first.");
            World = world; Peers = peers; Guard = guard; Authority = new HoldAuthority(peers);
            renewals = peers.Open(new Source("volund", "holds.renew.1"), HoldRenewals.MaxBytes, ReceiveRenewals);
            if (previous == null) return;
            // The server's revisions stay ahead of every owner's fence, and the payer's request numbers stay ahead of
            // every server's request window.
            Revision = previous.Revision;
            NextRequest = previous.NextRequest;
            LongestConfirm = previous.LongestConfirm;
            // The same session goes on: a session change still resets as usual on the first update.
            session = previous.session;
            // A grant already on the wire still binds its owner: no new grant for that body before it lapses.
            Authority.Adopt(previous.Authority);
            // Older ids first, so that at the limit the ones of the service just stopped are kept.
            retired.Add(previous.retired, world.Now);
            retired.Add(previous.known, world.Now);
            // A new probe epoch (taken at the first probe) makes every frame stamped for the stopped service stale.
        }

        /// <summary>True when a stopped service on this machine took part in operation <paramref name="id"/>.</summary>
        internal bool Retired(Guid id) => retired.Contains(id, World.Now);
        internal void Know(Guid id, double seconds) => known.Remember(id, World.Now + seconds);

        private void ReceiveRenewals(ChannelMessage message)
        {
            // A service that has stopped being usable, or is about to be replaced, takes no frame of the network's.
            if (closed || !World.Available || !Peers.IsCurrent(message.Connection)) return;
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
                if (renewalScopes.TryGetValue(scope, out var endpoint) && !Retired(frame.Id)) endpoint.Renew(frame);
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
            // Before anything is built: a refused registration opens no channel and adds nothing.
            var existing = Find(source);
            if (existing != null && existing.Closing)
                throw new ArgumentException($"A body hold scope for {Name(source)} was disposed and is still closing; " +
                    "register again once BodyHolds.IsClosing(source) is false.", "scope");
            if (existing != null)
                throw new ArgumentException($"A body hold scope for {Name(source)} is already registered on this machine; dispose it first.", "scope");
            var scope = new BodyHoldScope(this, source, rules);
            scopes.Add(source, scope);
            // Grants are shared per body across scopes, so the fence wait is bounded by the longest confirmation any
            // scope has granted with; a disposed scope's grants can outlive it, so this never decreases.
            LongestConfirm = Math.Max(LongestConfirm, rules.ConfirmSeconds);
            probeInterval = Math.Min(probeInterval, scope.ProbeInterval);
            renewalScopes.Add(scope.ScopeId, scope);
            return scope;
        }
        /// <summary>True while a disposed scope for this source (plugin GUID and name) still drains on this machine.</summary>
        internal bool IsClosing(Source source) => Find(source)?.Closing == true;
        internal int ScopeCount => scopes.Count;
        // The channel is per plugin GUID and name, so that is what makes two registrations the same.
        private BodyHoldScope Find(Source source)
        {
            foreach (var scope in scopes.Values)
                if (scope.Source.PluginGuid == source.PluginGuid && scope.Source.Name == source.Name) return scope;
            return null;
        }
        private static string Name(Source source) => source.PluginGuid + "/" + source.Name;
        internal int Count((bool Player, long Id) payer, PeerConnection from) => scopes.Values.Sum(s => s.Count(payer, from));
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
            if (World.Now >= nextForget)
            {
                nextForget = World.Now + 1;
                known.Forget(World.Now);
                retired.Forget(World.Now);
            }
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
            closed = true;
            foreach (var scope in scopes.Values.ToArray()) scope.Close();
            renewals.Dispose();
        }
    }
    // Hold IDs with the time until which frames for them can still arrive. Bounded: past the limit the earliest entry goes.
    internal sealed class HoldIds
    {
        internal const int Limit = 8192;
        private readonly Dictionary<Guid, double> until = new Dictionary<Guid, double>();
        private readonly Queue<Guid> order = new Queue<Guid>();
        private readonly List<Guid> expired = new List<Guid>();
        internal int Count => until.Count;
        internal void Remember(Guid id, double expires)
        {
            if (until.TryGetValue(id, out var before)) { until[id] = Math.Max(before, expires); return; }
            if (until.Count >= Limit) while (order.Count > 0 && !until.Remove(order.Dequeue())) { }
            until.Add(id, expires);
            order.Enqueue(id);
        }
        internal bool Contains(Guid id, double now) => until.Count != 0 && until.TryGetValue(id, out var expires) && now < expires;
        internal void Add(HoldIds other, double now)
        {
            foreach (var id in other.order)
                if (other.until.TryGetValue(id, out var expires) && now < expires) Remember(id, expires);
        }
        internal void Forget(double now)
        {
            if (until.Count == 0) return;
            expired.Clear();
            foreach (var pair in until) if (now >= pair.Value) expired.Add(pair.Key);
            foreach (var id in expired) until.Remove(id);
            expired.Clear();
            // Drop queue entries that no longer name a live ID, so the queue stays bounded too.
            for (int n = order.Count; n > 0; n--)
            {
                var id = order.Dequeue();
                if (until.ContainsKey(id)) order.Enqueue(id);
            }
        }
    }
}
