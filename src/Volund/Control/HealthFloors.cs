using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Volund.Control
{
    internal sealed class HealthFloors
    {
        private sealed class Answer
        {
            internal bool Selected;
            internal int Failures;
            internal bool Warned;
            internal bool RetryQueued;
        }
        private sealed class Subject
        {
            internal Func<object,bool> Live;
        }
        private sealed class Floor : IDisposable
        {
            internal HealthFloors Owner;
            internal Source Source;
            internal ConsumerFunc<object,float,bool> Applies;
            internal float Minimum;
            internal bool Disposed;
            internal readonly ConditionalWeakTable<object,Answer> Answers = new();
            public void Dispose() => Owner.guard.Defer(() =>
            {
                Disposed = true;
                if (Owner.entries.Remove(this)) Owner.guard.WhenIdle(Owner.Refresh);
            });
        }

        private readonly RankedSet<Floor> entries = new();
        private readonly CallbackGuard guard;
        private readonly Action<string> warn;
        private readonly Queue<(Floor Floor, WeakReference<object> Victim)> retries = new();
        private ConditionalWeakTable<object,Subject> subjects = new();
        private bool selecting;
        internal bool Tracking => Any || selecting;
        internal HealthFloors(CallbackGuard guard, Action<string> warn) { this.guard = guard; this.warn = warn; }
        internal IDisposable Add(Source owner, Predicate<object> applies, float minimum, Func<HealthFloors,bool> rememberLoaded = null)
        {
            if (!owner.IsValid) throw new ArgumentException("A floor needs a source.", nameof(owner));
            if (!(minimum > 0) || float.IsInfinity(minimum)) throw new ArgumentOutOfRangeException(nameof(minimum));
            var floor = new Floor { Owner = this, Source = owner, Applies = ConsumerFunc<object,float,bool>.ForFloor(applies), Minimum = minimum };
            guard.WhenIdle(() =>
            {
                if (floor.Disposed) return;
                if (entries.Snapshot.Any(e => e.Source.SameKey(owner))) { warn("Duplicate health floor " + owner); return; }
                // A predicate can itself deal damage. Publish this registration only when the
                // existing subjects have answers; such damage still uses the previous set.
                selecting = true;
                try
                {
                    if (rememberLoaded != null && !rememberLoaded(this)) return;
                    Refresh();
                    foreach (var subject in subjects.ToArray()) Evaluate(floor,subject.Key,subject.Value.Live,true);
                    if (!floor.Disposed && !guard.ShutdownPending) entries.Add(owner,floor);
                }
                finally { selecting = false; }
            });
            return floor;
        }

        private void Refresh()
        {
            foreach (var subject in subjects.ToArray())
                foreach (var entry in entries.Snapshot) Evaluate(entry.Value,subject.Key,subject.Value.Live,true);
        }
        internal void Observe(object victim, Func<object,bool> live)
        {
            Remember(victim,live);
            guard.WhenIdle(() => { if (live(victim)) Minimum(victim,live); });
        }
        internal void Remember(object victim, Func<object,bool> live) => subjects.GetOrCreateValue(victim).Live = live;
        private bool Evaluate(Floor floor, object victim, Func<object,bool> live, bool refresh)
        {
            if (floor.Disposed || !live(victim)) return false;
            bool known = floor.Answers.TryGetValue(victim,out var answer);
            if (guard.InCallback) return !known || answer.Selected;
            if (known && (answer.Failures >= 3 || answer.Failures == 0 && !refresh)) return answer.Selected;
            if (!known) answer = floor.Answers.GetOrCreateValue(victim);
            bool previous = answer.Selected;
            if (!known) answer.Selected = true;
            if (!floor.Applies.Call(guard,victim,0,live,victim,out bool selected,out string error))
            {
                answer.Selected = previous;
                return false;
            }
            if (error == null) { answer.Selected = selected; answer.Failures = 0; }
            else
            {
                answer.Failures++;
                answer.Selected = true;
                if (!answer.Warned) { answer.Warned = true; warn(floor.Source + ": " + error); }
                if (answer.Failures < 3 && !answer.RetryQueued)
                {
                    answer.RetryQueued = true;
                    retries.Enqueue((floor,new WeakReference<object>(victim)));
                }
            }
            return !floor.Disposed && answer.Selected;
        }
        internal float Minimum(object victim, Func<object,bool> live)
        {
            if (!Any || guard.ShutdownPending) return 0;
            if (!guard.InCallback && !subjects.TryGetValue(victim,out _)) subjects.GetOrCreateValue(victim).Live = live;
            float minimum = 0;
            var snapshot = entries.Snapshot;
            foreach (var entry in snapshot)
                if (Evaluate(entry.Value,victim,live,false)) minimum = Math.Max(minimum,entry.Value.Minimum);
            if (guard.ShutdownPending || !live(victim)) return 0;
            if (!ReferenceEquals(snapshot,entries.Snapshot))
            {
                minimum = 0;
                foreach (var entry in entries.Snapshot)
                    if (entry.Value.Answers.TryGetValue(victim,out var answer) && answer.Selected)
                        minimum = Math.Max(minimum,entry.Value.Minimum);
            }
            return minimum;
        }
        internal bool Any => entries.Count != 0;
        internal void RetryPending()
        {
            if (guard.InCallback || guard.ShutdownPending) return;
            // An attempt that fails again waits for a later update.
            for (int count = retries.Count; count > 0 && retries.Count > 0; count--)
            {
                var item = retries.Dequeue();
                if (item.Floor.Disposed || !item.Victim.TryGetTarget(out var victim) ||
                    !item.Floor.Answers.TryGetValue(victim,out var answer)) continue;
                answer.RetryQueued = false;
                if (answer.Failures > 0 && subjects.TryGetValue(victim,out var subject))
                    Evaluate(item.Floor,victim,subject.Live,false);
            }
        }
        internal void Clear()
        {
            entries.Clear();
            retries.Clear();
            subjects = new ConditionalWeakTable<object,Subject>();
        }
    }
}
