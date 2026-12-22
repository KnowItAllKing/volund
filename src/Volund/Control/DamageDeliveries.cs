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

        internal void DropFailed(TVictim victim, THit hit)
        {
            if (_begun.TryGetValue(victim, out var hits) && hits.TryGetValue(hit, out var delivery) && !delivery.InProgress) hits.Remove(hit);
        }
    }
}
