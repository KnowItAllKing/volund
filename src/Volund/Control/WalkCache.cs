using System;

namespace Volund.Control
{
    /// <summary>
    /// Walking wind's samples: taken in the game's walking prefix (each sample consumer code, followed by its decision)
    /// and applied by the postfix of the same tick. The sampled values stay with the source snapshot they were taken
    /// for: a registration that grows the scratch storage during sampling allocates a new array and never touches the
    /// one a cache holds, so no tick loses its wind. Game-free.
    /// </summary>
    internal sealed class WalkCache<TSubject, TSource, TValue> where TSubject : class where TValue : struct
    {
        /// <summary>One source's sample: the decision after it, and the value (default when there is none).</summary>
        internal delegate bool SampleOne(TSource source, out TValue value);

        private TValue[] _scratch = Array.Empty<TValue>();
        private TSubject _for;
        private double _time;
        private TSource[] _sources;
        private TValue[] _values;

        /// <summary>
        /// Grows the scratch storage to hold <paramref name="count"/> samples (at registration, never per tick). Always a
        /// new array, so samples already cached keep theirs.
        /// </summary>
        internal void EnsureCapacity(int count)
        {
            if (_scratch.Length < count) _scratch = new TValue[count];
        }

        /// <summary>Drops whatever is cached.</summary>
        internal void Invalidate()
        {
            _for = null;
            _sources = null;
            _values = null;
        }

        /// <summary>
        /// Samples every source of <paramref name="sources"/> (a snapshot) in order, the decision after each. True: the
        /// samples are cached for <paramref name="subject"/> at <paramref name="time"/> (with no storage for them yet, a
        /// registration racing its resize, nothing is cached and the game walks without wind). False: a decision failed,
        /// later sources were not sampled and nothing is cached (refuse the walking update).
        /// </summary>
        internal bool Sample(TSubject subject, double time, TSource[] sources, SampleOne sample)
        {
            Invalidate();
            TValue[] values = _scratch;
            if (values.Length < sources.Length) return true;
            for (int i = 0; i < sources.Length; i++)
            {
                bool go = sample(sources[i], out TValue v);
                values[i] = v;
                if (!go) return false;
            }
            _sources = sources;
            _values = values;
            _time = time;
            _for = subject;
            return true;
        }

        /// <summary>
        /// The samples cached for <paramref name="subject"/> at <paramref name="time"/>, once (taking them clears the cache).
        /// False, and the cache untouched, when there are none for that subject and time.
        /// </summary>
        internal bool Take(TSubject subject, double time, out TSource[] sources, out TValue[] values)
        {
            sources = _sources;
            values = _values;
            if (_for == null || !ReferenceEquals(_for, subject) || _time != time || sources == null) return false;
            Invalidate();
            return true;
        }

        /// <summary>
        /// After a fault in Volund's own sampling: no wind this tick, and the game's walking runs when
        /// <paramref name="mayWalk"/> says the player may still be handed to it (ownership and no pending shutdown; not the
        /// service's usable flag, which the fault has just cleared).
        /// </summary>
        internal bool AfterFault(Func<TSubject, bool> mayWalk, TSubject subject)
        {
            Invalidate();
            return mayWalk(subject);
        }
    }
}
