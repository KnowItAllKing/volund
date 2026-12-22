using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Volund.Contracts;

namespace Volund.Control
{
    internal sealed class ReceivedSummaries<TObject> where TObject : class
    {
        private sealed class Arrival
        {
            internal ObjectKey Key;
            internal double At;
        }
        private sealed class ByReference : IEqualityComparer<TObject>
        {
            public bool Equals(TObject a, TObject b) => ReferenceEquals(a, b);
            public int GetHashCode(TObject subject) => RuntimeHelpers.GetHashCode(subject);
        }
        private readonly Dictionary<TObject, (ObjectKey Key, double Expires)> expiries = new(new ByReference());
        private ConditionalWeakTable<TObject, Arrival> arrivals = new();
        internal bool Any => expiries.Count != 0;

        internal bool Track(TObject subject, ObjectKey key, byte[] bytes, double now)
        {
            Forget(subject);
            var summary = CreditSummary.Decode(bytes, now);
            if (summary.Empty) return false;
            expiries.Add(subject, (key, summary.Expires));
            arrivals.Add(subject, new Arrival { Key = key, At = now });
            return true;
        }
        internal CreditSummary Read(TObject subject, ObjectKey key, byte[] bytes, double now) =>
            CreditSummary.Decode(bytes, now, arrivals.TryGetValue(subject, out var arrival) && arrival.Key.Equals(key) ? arrival.At : now);
        internal void TakeOver(TObject subject) => expiries.Remove(subject);
        internal void Forget(TObject subject)
        {
            expiries.Remove(subject);
            arrivals.Remove(subject);
        }
        internal void Sweep(double now, Func<TObject, ObjectKey> currentKey, Action<TObject> expire)
        {
            foreach (var pair in expiries.ToArray())
            {
                bool current = currentKey(pair.Key).Equals(pair.Value.Key);
                if (current && pair.Value.Expires > now) continue;
                Forget(pair.Key);
                if (current) expire(pair.Key);
            }
        }
        internal void Clear()
        {
            expiries.Clear();
            arrivals = new ConditionalWeakTable<TObject, Arrival>();
        }
    }
}
