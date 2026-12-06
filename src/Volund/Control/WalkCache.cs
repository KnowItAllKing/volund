using System;

namespace Volund.Control
{
    internal sealed class WalkCache<TSubject, TSource, TValue> where TSubject : class where TValue : struct
    {
        internal delegate bool SampleOne(TSource source, out TValue value);

        private TValue[] _scratch = Array.Empty<TValue>();
        private TSubject _for;
        private double _time;
        private TSource[] _sources;
        private TValue[] _values;

        internal void EnsureCapacity(int count)
        {
            if (_scratch.Length < count) _scratch = new TValue[count];
        }

        internal void Invalidate()
        {
            _for = null;
            _sources = null;
            _values = null;
        }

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

        internal bool Take(TSubject subject, double time, out TSource[] sources, out TValue[] values)
        {
            sources = _sources;
            values = _values;
            if (_for == null || !ReferenceEquals(_for, subject) || _time != time || sources == null) return false;
            Invalidate();
            return true;
        }

        internal bool AfterFault(Func<TSubject, bool> mayWalk, TSubject subject)
        {
            Invalidate();
            return mayWalk(subject);
        }
    }
}
