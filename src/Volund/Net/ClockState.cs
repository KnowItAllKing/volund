using System;
using System.Collections.Generic;
using Volund.Control;

namespace Volund.Net
{
    internal sealed class ClockSignal<T>
    {
        private readonly List<ConsumerAction<T>> handlers = new List<ConsumerAction<T>>();
        internal void Add(Action<T> callback)
        {
            if (callback == null) return;
            foreach (Action<T> target in callback.GetInvocationList())
                handlers.Add(new ConsumerAction<T>(target));
        }
        internal void Remove(Action<T> callback)
        {
            if (callback == null) return;
            foreach (Action<T> target in callback.GetInvocationList())
            {
                for (int at = handlers.Count - 1; at >= 0; at--)
                {
                    if (!handlers[at].Wraps(target)) continue;
                    handlers.RemoveAt(at);
                    break;
                }
            }
        }
        internal void Queue(Queue<Action> pending, CallbackGuard guard, T value, Action<string> warn)
        {
            if (handlers.Count == 0) return;
            var snapshot = handlers.ToArray();
            pending.Enqueue(() =>
            {
                foreach (var handler in snapshot)
                {
                    if (guard.ShutdownPending) break;
                    handler.Notify(guard, value, out string error);
                    if (error != null) warn(handler.Describe() + ": " + error);
                }
            });
        }
    }

    internal sealed class ClockState
    {
        internal readonly ClockSignal<(double Old, double New)> Jumps = new ClockSignal<(double, double)>();
        internal readonly ClockSignal<bool> Readiness = new ClockSignal<bool>();
        private readonly Queue<Action> notifications = new Queue<Action>();
        private bool delivering;
        private readonly CallbackGuard guard;
        private readonly Action<string> warn;
        internal ClockState(CallbackGuard guard, Action<string> warn)
        {
            this.guard = guard;
            this.warn = warn;
        }

        internal double? Now { get; private set; }
        internal double? RawNow { get; private set; }
        internal long? DayLength { get; private set; }
        internal int? Seed { get; private set; }
        internal long? WorldUid { get; private set; }
        internal bool Ready => Now.HasValue && DayLength > 0 && Seed.HasValue && WorldUid.HasValue;

        internal void Observe(double? raw, int? seed, long? uid, long? day)
        {
            if (raw.HasValue && !double.IsFinite(raw.Value)) raw = null;
            bool wasReady = Ready;
            var previous = Now;
            double? delta = raw - RawNow;
            bool jump = previous - raw >= 5 || delta > 5;
            Now = raw.HasValue && previous.HasValue && !jump ? Math.Max(previous.Value, raw.Value) : raw;
            RawNow = raw;
            Seed = seed;
            WorldUid = uid;
            DayLength = day;
            if (wasReady != Ready) Readiness.Queue(notifications, guard, Ready, warn);
            if (jump) Jumps.Queue(notifications, guard, (previous.Value, raw.Value), warn);
        }

        internal void EndSession()
        {
            notifications.Clear();
            Observe(null, null, null, null);
        }

        // Publish only after the adapter finishes sampling. A subscriber can read or correct
        // the clock again, including several corrections during one event.
        internal void Deliver()
        {
            if (delivering || notifications.Count == 0) return;
            guard.Defer(Drain);
        }

        private void Drain()
        {
            if (delivering) return;
            delivering = true;
            try
            {
                while (notifications.Count > 0) notifications.Dequeue()();
            }
            finally { delivering = false; }
        }
    }
}
