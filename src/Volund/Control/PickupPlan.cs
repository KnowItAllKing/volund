using System;
using System.Collections.Generic;

namespace Volund
{
    internal sealed class PickupPlan<T> where T : class
    {
        private readonly Queue<(T Target,int Units)> _allocations = new Queue<(T,int)>();
        private T _current;
        private int _left;
        internal bool Fits { get; private set; }
        internal static readonly PickupPlan<T> Refused = new PickupPlan<T>(1,Array.Empty<T>(),null,null,0);

        internal PickupPlan(int count, IEnumerable<T> candidates, Func<T,int> space, Func<T,bool> accepts, long emptyRoom)
        {
            foreach (var candidate in candidates)
            {
                int units = Math.Min(count,space(candidate));
                if (units <= 0 || !accepts(candidate)) continue;
                _allocations.Enqueue((candidate,units));
                count -= units;
                if (count == 0) break;
            }
            Fits = count <= emptyRoom;
        }

        internal static long EmptyRoom(bool usableCell, int cells, int stackSize) =>
            usableCell ? (long)Math.Max(1,cells) * stackSize : 0;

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
