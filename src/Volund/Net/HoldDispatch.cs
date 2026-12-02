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
        internal const double UrgencySeconds = 1.25;
        // Allow another renewal after a loss, including the age of its echoed probe.
        internal static double MinimumConfirmation(double resend) =>
            Math.Max(resend + Math.Max(1, resend) + .5, 2 * resend + 1);
        internal const int PerSecond = 50;
        internal static int AdmissionLimit(double interval) => (int)(PerSecond * Math.Min(.5, interval));
        // Started holds one owner keeps authorised, also after handoffs bring it more. Equal to the admission limit at the
        // default resend interval, so an owner never carries more 81-byte notes than it could admit: at most 2,025 bytes
        // of the 10,240-byte per-peer sync window. Batched renewals could keep PerSecond / 2 * BatchSize (100) running.
        internal const int OwnerLimit = 25;
        internal sealed class Target
        {
            internal ObjectKey Key;
            internal Source Scope;
            internal PeerConnection Owner;
            internal double Due, Interval;
            internal long Sequence;
            internal bool Renew;
            internal int Priority;
            internal double UrgentAt;
        }

        private readonly Dictionary<(Source, ObjectKey), Target> targets = new Dictionary<(Source, ObjectKey), Target>();
        private readonly Dictionary<PeerConnection, Queue<double>> sent = new Dictionary<PeerConnection, Queue<double>>();
        private long sequence;

        internal void Track(ObjectKey key, PeerConnection owner, double now, double interval, Source scope = default, bool renew = false, double urgentAt = double.PositiveInfinity, int priority = 1)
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
            target.Renew = renew;
            target.Priority = priority;
            target.UrgentAt = urgentAt;
        }

        internal void Refresh(ObjectKey key, PeerConnection owner, double now, Source scope = default)
        {
            if (targets.TryGetValue((scope, key), out var target) && target.Owner == owner)
                target.Due = Math.Min(target.Due, now);
        }

        internal void Forget(ObjectKey key, Source scope = default) => targets.Remove((scope, key));

        internal void Tick(double now, Func<Source, ObjectKey, PeerConnection, bool> send,
            Func<PeerConnection, List<Target>, List<Target>> renew = null)
        {
            if (sent.Count != 0)
            {
                idle.Clear();
                foreach (var pair in sent)
                {
                    while (pair.Value.Count > 0 && pair.Value.Peek() <= now - 1) pair.Value.Dequeue();
                    if (pair.Value.Count == 0) idle.Add(pair.Key);
                }
                foreach (var owner in idle) sent.Remove(owner);
            }
            bool due = false;
            foreach (var t in targets.Values) due |= t.Owner.Peer != 0 && t.Due <= now;
            // The sending pass captures 'now' in its ordering; kept apart so an idle tick allocates no closure.
            if (due) SendDue(now, send, renew);
        }

        private readonly List<PeerConnection> idle = new List<PeerConnection>();

        private void SendDue(double now, Func<Source, ObjectKey, PeerConnection, bool> send, Func<PeerConnection, List<Target>, List<Target>> renew)
        {
            var eligible = targets.Values.Where(t => t.Owner.Peer != 0 && t.Due <= now)
                .OrderBy(t => !t.Renew ? t.Priority : now >= t.UrgentAt ? 0 : 3)
                .ThenBy(t => t.Due).ThenBy(t => t.Sequence).GroupBy(t => t.Owner).ToArray();
            foreach (var group in eligible)
            {
                if (!sent.TryGetValue(group.Key, out var times))
                    sent.Add(group.Key, times = new Queue<double>());
                var waiting = new Queue<Target>(group);
                while (waiting.Count > 0 && times.Count < PerSecond)
                {
                    var t = waiting.Dequeue();
                    if (t.Renew)
                    {
                        var batch = new List<Target> { t };
                        while (batch.Count < HoldRenewals.BatchSize && waiting.Count > 0 && waiting.Peek().Renew)
                            batch.Add(waiting.Dequeue());
                        var delivered = renew(group.Key, batch);
                        if (delivered.Count == 0) continue;
                        foreach (var entry in delivered) Schedule(entry, now);
                    }
                    else
                    {
                        if (!send(t.Scope, t.Key, t.Owner)) continue;
                        Schedule(t, now);
                    }
                    times.Enqueue(now);
                }
            }
        }

        private void Schedule(Target target, double now)
        {
            target.Due = now + target.Interval;
            target.Sequence = sequence++;
        }
    }
}
