using System;
using System.Collections.Generic;
using System.Linq;
using Volund.Contracts;

namespace Volund.Net
{
    // One queue for all scopes in a server session. A missed acknowledgement does not
    // change priority: a silent owner or an unloaded target must not starve its neighbours.
    internal sealed class HoldDispatch
    {
        internal const int PerSecond = 50;
        private sealed class Target
        {
            internal ObjectKey Key;
            internal Source Scope;
            internal PeerConnection Owner;
            internal double Due, Interval;
            internal long Sequence;
        }

        private readonly Dictionary<(Source, ObjectKey), Target> targets = new Dictionary<(Source, ObjectKey), Target>();
        private readonly Dictionary<PeerConnection, Queue<double>> sent = new Dictionary<PeerConnection, Queue<double>>();
        private long sequence;

        internal void Track(ObjectKey key, PeerConnection owner, double now, double interval, Source scope = default)
        {
            if (!targets.TryGetValue((scope, key), out var target))
            {
                target = new Target { Key = key, Scope = scope, Due = now, Sequence = sequence++ };
                targets.Add((scope, key), target);
            }
            if (target.Owner != owner)
            {
                target.Due = now;
                target.Sequence = sequence++;
            }
            target.Owner = owner;
            target.Interval = interval;
        }

        internal void Refresh(ObjectKey key, PeerConnection owner, double now, Source scope = default)
        {
            if (targets.TryGetValue((scope, key), out var target) && target.Owner == owner)
                target.Due = Math.Min(target.Due, now);
        }

        internal void Forget(ObjectKey key, Source scope = default) => targets.Remove((scope, key));

        internal void Tick(double now, Func<Source, ObjectKey, PeerConnection, bool> send)
        {
            foreach (var pair in sent.ToArray())
            {
                while (pair.Value.Count > 0 && pair.Value.Peek() <= now - 1) pair.Value.Dequeue();
                if (pair.Value.Count == 0) sent.Remove(pair.Key);
            }
            foreach (var target in targets.Values.Where(t => t.Owner.Peer != 0 && t.Due <= now)
                .OrderBy(t => t.Due).ThenBy(t => t.Sequence).ToArray())
            {
                if (!sent.TryGetValue(target.Owner, out var times))
                    sent.Add(target.Owner, times = new Queue<double>());
                if (times.Count >= PerSecond || !send(target.Scope, target.Key, target.Owner)) continue;
                times.Enqueue(now);
                target.Due = now + target.Interval;
                target.Sequence = sequence++;
            }
        }
    }
}
