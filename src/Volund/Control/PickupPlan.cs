using System;
using System.Collections.Generic;

namespace Volund
{
    internal sealed class RuleAnswer
    {
        internal bool Refused;
        internal bool PassedOver;
    }

    internal sealed class StackSearch<T> where T : class
    {
        private readonly IReadOnlyList<T> _matches;
        private readonly bool _patched;
        private readonly T _named;

        internal StackSearch(IReadOnlyList<T> matches, Func<T> patchedSearch = null)
        {
            _matches = matches;
            _patched = patchedSearch != null;
            var named = patchedSearch?.Invoke();
            foreach (var match in matches) if (ReferenceEquals(match,named)) _named = match;
        }

        internal IEnumerable<T> InOrder(RuleAnswer answer)
        {
            if (_patched)
            {
                if (_named == null) yield break;
                yield return _named;
                if (!answer.Refused) yield break;
                answer.PassedOver = true;
            }
            foreach (var match in _matches) if (!ReferenceEquals(match,_named)) yield return match;
        }
    }

    internal sealed class PickupPlan<T> where T : class
    {
        private readonly Queue<(T Target,int Units)> _allocations = new Queue<(T,int)>();
        private T _current;
        private int _left;
        internal bool Fits { get; private set; }
        internal static readonly PickupPlan<T> Refused = new PickupPlan<T>(1,new StackSearch<T>(Array.Empty<T>()),null,null,0);

        internal PickupPlan(int count, StackSearch<T> search, Func<T,int> space, Func<T,bool,bool> accepts, long emptyRoom)
        {
            var answer = new RuleAnswer();
            foreach (var candidate in search.InOrder(answer))
            {
                int units = Math.Min(count,space(candidate));
                if (units <= 0) continue;
                answer.Refused = !accepts(candidate,answer.PassedOver);
                if (answer.Refused) continue;
                _allocations.Enqueue((candidate,units));
                count -= units;
                if (count == 0) break;
            }
            Fits = count <= emptyRoom;
        }

        internal static long EmptyRoom(bool usableCell, int cells, int stackSize) =>
            usableCell ? (long)Math.Max(1,cells) * stackSize : 0;

        internal static int CellsCounted(int count, int cells, int stackSize, bool partsMayStayApart) =>
            partsMayStayApart && (long)cells * stackSize < count ? 1 : cells;

        internal T Next()
        {
            if (_left == 0)
            {
                if (_allocations.Count == 0) return null;
                (_current,_left) = _allocations.Dequeue();
            }
            _left--;
            return _current;
        }
    }
}
