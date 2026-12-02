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
        void Remove(ObjectKey target, Guid id);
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
        internal HoldService(IHoldWorld world, PeerProtocol peers, CallbackGuard guard)
        { World = world; Peers = peers; Guard = guard; Authority = new HoldAuthority(peers); }
        internal BodyHoldScope Register(Source source, BodyHoldRules rules)
        {
            var scope = new BodyHoldScope(this, source, rules);
            scopes.Add(source, scope);
            return scope;
        }
        internal int Count((bool Player, long Id) payer) => scopes.Values.Sum(s => s.Count(payer));
        internal void Remove(Source scope) => scopes.Remove(scope);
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
            if (Peers.IsServer) Authority.Update(World.Now);
            if (Peers.IsServer) Dispatch.Tick(World.Now, (key, target, owner) =>
                scopes.TryGetValue(key, out var scope) && scope.Snapshot(target, owner));
        }
        internal void Close()
        {
            foreach (var scope in scopes.Values.ToArray()) scope.Close();
        }
    }
}
