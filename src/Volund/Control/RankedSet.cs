using System;

namespace Volund.Control
{
    internal sealed class RankedSet<T> where T : class
    {
        internal struct Entry
        {
            internal Source Source;
            internal T Value;
        }

        private Entry[] _entries = Array.Empty<Entry>();

        internal Entry[] Snapshot => _entries;

        internal int Count => _entries.Length;

        internal bool Add(Source source, T value)
        {
            Entry[] old = _entries;
            foreach (Entry e in old)
                if (e.Source.SameKey(source)) return false;
            var next = new Entry[old.Length + 1];
            int at = 0;
            while (at < old.Length && Source.CompareRank(old[at].Source, source) < 0) at++;
            Array.Copy(old, 0, next, 0, at);
            next[at] = new Entry { Source = source, Value = value };
            Array.Copy(old, at, next, at + 1, old.Length - at);
            _entries = next;
            return true;
        }

        internal bool Remove(T value)
        {
            Entry[] old = _entries;
            int at = Array.FindIndex(old, e => ReferenceEquals(e.Value, value));
            if (at < 0) return false;
            var next = new Entry[old.Length - 1];
            Array.Copy(old, 0, next, 0, at);
            Array.Copy(old, at + 1, next, at, old.Length - at - 1);
            _entries = next;
            return true;
        }

        internal void Clear() => _entries = Array.Empty<Entry>();
    }
}
