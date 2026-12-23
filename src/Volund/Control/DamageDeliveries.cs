using System;
using System.Runtime.CompilerServices;

namespace Volund.Control
{
    internal sealed class DamageDeliveries<TVictim, THit> where TVictim : class where THit : class
    {
        private readonly ConditionalWeakTable<TVictim, ConditionalWeakTable<THit, DamageDelivery>> _begun =
            new ConditionalWeakTable<TVictim, ConditionalWeakTable<THit, DamageDelivery>>();

        internal DamageDelivery Get(TVictim victim, THit hit) =>
            _begun.GetOrCreateValue(victim).GetValue(hit, _ => new DamageDelivery());

        internal bool TryGet(TVictim victim, THit hit, out DamageDelivery delivery)
        {
            delivery = null;
            return _begun.TryGetValue(victim, out var hits) && hits.TryGetValue(hit, out delivery);
        }

        internal DamageDelivery Next(TVictim victim, THit hit)
        {
            var delivery = Get(victim, hit);
            return delivery.Ended ? Renew(victim, hit, delivery) : delivery;
        }

        private DamageDelivery Renew(TVictim victim, THit hit, DamageDelivery last)
        {
            var next = new DamageDelivery { SplitPayment = last.SplitPayment };
            var hits = _begun.GetOrCreateValue(victim);
            hits.Remove(hit);
            hits.Add(hit, next);
            return next;
        }

        internal DamageDelivery BeginRouted(TVictim victim, THit hit)
        {
            if (!TryGet(victim, hit, out var delivery)) return null;
            var outer = delivery.SplitPayment;
            delivery.SplitPayment = null;
            return outer;
        }

        internal void StatusDamageReached(TVictim victim, THit hit)
        {
            if (TryGet(victim, hit, out var delivery) && delivery.SplitPayment != null) delivery.SplitPayment.Applied = true;
        }

        internal void EndRouted(TVictim victim, THit hit, DamageDelivery outer, bool threw, CallbackGuard guard, Action<string> warn)
        {
            if (!TryGet(victim, hit, out var delivery)) return;
            var payment = delivery.SplitPayment;
            delivery.SplitPayment = outer;
            delivery.EndUnbegun();
            if (payment == null) return;
            if (threw) payment.Applied = false;
            payment.Settle(guard, warn);
        }

        internal void DropFailed(TVictim victim, THit hit)
        {
            if (TryGet(victim, hit, out var delivery) && !delivery.InProgress) Renew(victim, hit, delivery);
        }
    }
}
