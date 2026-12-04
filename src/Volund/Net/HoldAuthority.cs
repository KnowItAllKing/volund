using System;
using System.Collections.Generic;
using System.Linq;
using Volund.Contracts;

namespace Volund.Net
{
    // Shared by every registered scope. Ending an operation does not end permission
    // already on the wire. Only a release receipt, departure, or elapsed time can do that.
    internal sealed class HoldAuthority
    {
        private sealed class Grant
        {
            internal BodyHoldScope Scope;
            internal PeerConnection Connection;
            internal HoldFrame Revocation;
            internal double Until, Next;
            internal bool Withdrawing;
        }
        private readonly Dictionary<ObjectKey, Grant> grants = new Dictionary<ObjectKey, Grant>();
        private readonly PeerProtocol peers;
        internal HoldAuthority(PeerProtocol peers) => this.peers = peers;

        internal double Wait(ObjectKey key, double now)
        {
            if (!grants.TryGetValue(key, out var prior)) return 0;
            if (peers.IsCurrent(prior.Connection) && prior.Until > now) return prior.Until - now;
            grants.Remove(key);
            return 0;
        }

        internal bool Allows(BodyHoldScope scope, HoldFrame terms, PeerConnection to, double now)
        {
            if (Wait(terms.Target, now) == 0) return true;
            var prior = grants[terms.Target];
            if (!prior.Withdrawing && prior.Scope == scope && prior.Connection == to &&
                prior.Revocation.Id == terms.Id && prior.Revocation.Revision == terms.Revision) return true;
            prior.Withdrawing = true;
            return false;
        }

        internal void Confirm(BodyHoldScope scope, HoldFrame terms, PeerConnection to, double now)
        {
            if (!grants.TryGetValue(terms.Target, out var grant))
            {
                var revoke = terms.Copy(HoldOp.Revoke);
                revoke.Payload = revoke.Data = Array.Empty<byte>();
                grant = new Grant { Scope = scope, Revocation = revoke, Connection = to };
                grants.Add(terms.Target, grant);
            }
            grant.Until = now + terms.ConfirmFor;
        }

        internal void Withdraw(BodyHoldScope scope, HoldFrame terms)
        {
            if (grants.TryGetValue(terms.Target, out var grant) && grant.Scope == scope && grant.Revocation.Id == terms.Id)
                grant.Withdrawing = true;
        }

        internal void Acknowledge(BodyHoldScope scope, HoldFrame ack, PeerConnection from)
        {
            if (grants.TryGetValue(ack.Target, out var grant) && grant.Withdrawing && grant.Scope == scope &&
                grant.Connection == from && grant.Revocation.Revision == ack.Revision && grant.Revocation.Id == ack.Id)
                grants.Remove(ack.Target);
        }

        internal void Update(double now)
        {
            if (grants.Count != 0) foreach (var pair in grants.ToArray())
            {
                var grant = pair.Value;
                if (Wait(pair.Key, now) == 0 || !grant.Withdrawing || now < grant.Next) continue;
                grant.Next = now + .2;
                grant.Scope?.SendRevocation(grant.Connection, grant.Revocation);
            }
        }
        internal void Clear() => grants.Clear();

        // A stopped service's grants, as fences only: no scope can renew, withdraw or acknowledge them, and no
        // revocation goes out for them. Each blocks a new grant for its body until it lapses or its connection leaves.
        internal void Adopt(HoldAuthority previous)
        {
            foreach (var pair in previous.grants)
                grants[pair.Key] = new Grant { Connection = pair.Value.Connection, Revocation = pair.Value.Revocation,
                    Until = pair.Value.Until, Withdrawing = true };
        }
    }
}
