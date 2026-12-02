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
        void Remove(ObjectKey target, Guid id, bool publish = true);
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
        internal long Revision, NextRequest;
        private long session;
        private readonly Channel renewals;
        private readonly Dictionary<ulong, BodyHoldScope> renewalScopes = new Dictionary<ulong, BodyHoldScope>();
        internal HoldService(IHoldWorld world, PeerProtocol peers, CallbackGuard guard)
        {
            World = world; Peers = peers; Guard = guard; Authority = new HoldAuthority(peers);
            renewals = peers.Open(new Source("volund", "holds.renew.1"), HoldRenewals.MaxBytes, ReceiveRenewals);
        }

        private void ReceiveRenewals(ChannelMessage message)
        {
            if (!message.FromServer || !Peers.IsCurrent(message.Connection)) return;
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
            renewalScopes.Add(scope.ScopeId, scope);
            return scope;
        }
        internal int Count((bool Player, long Id) payer) => scopes.Values.Sum(s => s.Count(payer));
        internal int CountOwner(PeerConnection owner) => scopes.Values.Sum(s => s.CountOwner(owner));
        internal void Remove(Source scope)
        {
            if (scopes.Remove(scope, out var endpoint)) renewalScopes.Remove(endpoint.ScopeId);
        }
        private void EndOverflow()
        {
            var owners = scopes.Values.SelectMany(s => s.Running).Where(o => o.Owner.Peer != 0).GroupBy(o => o.Owner);
            foreach (var group in owners.Where(g => g.Count() > HoldDispatch.OwnerLimit))
            foreach (var op in group.OrderBy(o => o.Deadline).ThenBy(o => o.Revision).Skip(HoldDispatch.OwnerLimit))
                Targets[op.Target].EndOverflow(op.Target);
        }
        internal bool NoteIsLive(ObjectKey key, byte[] bytes) =>
            Peers.Connection(Peers.Server).Peer != 0 && HoldNote.Live(bytes, World.WorldUid, Peers.Server, World.WorldTime) &&
            (!Peers.IsServer || Targets.TryGetValue(key, out var scope) && scope.MatchesNote(key, bytes));

        internal void Update()
        {
            if (session != Peers.Session)
            {
                session = Peers.Session;
                foreach (var scope in scopes.Values.ToArray()) scope.Reset();
                Authority.Clear();
                Targets.Clear();
                Dispatch = new HoldDispatch();
            }
            foreach (var scope in scopes.Values.ToArray()) scope.Update();
            if (!Peers.IsServer) return;
            EndOverflow();
            Authority.Update(World.Now);
            Dispatch.Tick(World.Now, (key, target, owner) =>
                scopes.TryGetValue(key, out var scope) && scope.Snapshot(target, owner), SendRenewals);
        }
        internal void Close()
        {
            foreach (var scope in scopes.Values.ToArray()) scope.Close();
            renewals.Dispose();
        }
    }
}
