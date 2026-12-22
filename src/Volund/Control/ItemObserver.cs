using System;
using System.Collections.Generic;
using System.Linq;

namespace Volund.Control
{
    internal sealed class ObservedItem
    {
        internal readonly object Item;
        internal readonly string Slot;
        internal readonly string Grid;
        internal readonly Dictionary<string,string> Data;
        internal ObservedItem(object item, string slot, string grid, Dictionary<string,string> data)
        { Item = item; Slot = slot; Grid = grid; Data = data; }
    }

    internal sealed class ItemObserver
    {
        private Dictionary<Guid,ObservedItem> _seen = new Dictionary<Guid,ObservedItem>();

        internal void Clear() => _seen.Clear();

        internal bool Wanted(ItemSession session)
        {
            if (session.Records.Values.Any(schema => schema.Events != null)) return true;
            Clear();
            return false;
        }

        internal void Observe(ItemSession session, IEnumerable<ObservedItem> bag)
        {
            var current = new Dictionary<Guid,ObservedItem>();
            foreach (var item in bag)
                current[session.Identify(item.Item)] = new ObservedItem(item.Item,item.Slot,item.Grid,RegisteredRecords(session,item.Data));
            var old = _seen;
            _seen = current;
            foreach (var pair in old)
                Tell(session,ItemEventKind.Left,ItemEventKind.Unequipped,pair.Value,current.GetValueOrDefault(pair.Key));
            foreach (var pair in current)
                Tell(session,ItemEventKind.Entered,ItemEventKind.Equipped,pair.Value,old.GetValueOrDefault(pair.Key));
        }

        private static Dictionary<string,string> RegisteredRecords(ItemSession session, Dictionary<string,string> data) =>
            data.Where(pair => session.Records.ContainsKey(pair.Key)).ToDictionary(pair => pair.Key,pair => pair.Value);

        private static void Tell(ItemSession session, ItemEventKind carried, ItemEventKind worn, ObservedItem item, ObservedItem other)
        {
            TellWithout(session,carried,item,item.Grid,other);
            if (item.Slot != null) TellWithout(session,worn,item,item.Slot,other?.Slot == item.Slot ? other : null);
        }

        private static void TellWithout(ItemSession session, ItemEventKind kind, ObservedItem item, string place, ObservedItem other)
        {
            foreach (var schema in session.Records.Values.ToArray())
                if (schema.Decode(item.Data,out var value) == ItemResult.Ok &&
                    (other == null || schema.Decode(other.Data,out _) != ItemResult.Ok))
                    session.Raise(schema,kind,item.Item,value,place);
        }
    }
}
