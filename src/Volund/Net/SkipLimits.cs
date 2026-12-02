using System;
using Volund.Control;

namespace Volund.Net
{
    internal sealed class SkipLimits
    {
        private sealed class Limit : IDisposable
        {
            private readonly SkipLimits owner;
            internal readonly ConsumerFunc<double, double?> Callback;
            internal Limit(SkipLimits owner, Func<double, double?> callback)
            {
                this.owner = owner;
                Callback = new ConsumerFunc<double, double?>(callback);
            }
            public void Dispose() => owner.guard.Defer(() => owner.limits.Remove(this));
        }

        private readonly RankedSet<Limit> limits = new RankedSet<Limit>();
        private readonly CallbackGuard guard;
        private readonly Action<string> warn;
        internal SkipLimits(CallbackGuard guard, Action<string> warn)
        {
            this.guard = guard;
            this.warn = warn;
        }

        internal IDisposable Add(Source owner, Func<double, double?> latest)
        {
            if (!owner.IsValid) throw new ArgumentException("A skip limit needs a source.", nameof(owner));
            var limit = new Limit(this, latest);
            guard.DeferRegistration(() =>
            {
                if (!limits.Add(owner, limit)) warn("Duplicate sleep limit " + owner);
            });
            return limit;
        }

        internal double Apply(double now, double target)
        {
            if (guard.InCallback || guard.ShutdownPending) return target;
            double earliest = target;
            foreach (var entry in limits.Snapshot)
            {
                if (!entry.Value.Callback.Call(guard, now, out var bound, out string error))
                    return target;
                if (error != null)
                {
                    entry.Value.Dispose();
                    warn("Removed sleep limit " + entry.Source + ": " + error);
                }
                else if (bound.HasValue && !double.IsNaN(bound.Value) && !double.IsInfinity(bound.Value))
                    earliest = Math.Min(earliest, Math.Max(now, bound.Value));
            }
            return earliest;
        }
    }
}
