using System.Collections.Generic;
using System.IO;
using System.Linq;
using Volund.Control;

namespace Volund.Testing
{
    /// <summary>A bag with mutable authority, capacity and equipment state. ItemSession makes the edit decisions.</summary>
    public sealed class ItemsKit
    {
        /// <summary>Item service shared by this kit's inventories.</summary>
        public ItemSession Session { get; } = new ItemSession(new CallbackGuard(null)) { Enabled = true, FixedStatsEnabled = true };
        /// <summary>Set availability of the optional prefab stat bindings.</summary>
        public void SetFixedStatsAvailable(bool available) => Session.FixedStatsEnabled = available;
        /// <summary>Read registered unit weight and armour for the prefab.</summary>
        public bool FixedStats(string prefab, out float unitWeight, out float armour) =>
            Session.TryFixedStats(prefab, out unitWeight, out armour);

        /// <summary>Simulated stack and its persistent per-item data.</summary>
        public sealed class Stack
        {
            /// <summary>Persistent string values attached to the stack.</summary>
            public Dictionary<string,string> CustomData { get; internal set; } = new Dictionary<string,string>();
            /// <summary>Number of units in this stack.</summary>
            public int Count { get; internal set; }
            /// <summary>Inventory cell index.</summary>
            public int Position { get; set; }
            /// <summary>Item kind used when matching compatible stacks.</summary>
            public string Kind { get; set; } = "item";
            /// <summary>Maximum units per stack.</summary>
            public int Limit { get; set; } = 50;
            /// <summary>Whether this stack occupies an equipment slot.</summary>
            public bool Equipped { get; set; }
            internal string Slot;
        }

        /// <summary>Scripted inventory with ownership checks and item-record operations. Its own calls raise Equipped,
        /// Unequipped, Split and Merged. It takes no observations, so Entered and Left are never raised, and an edit that adds
        /// or removes a record raises nothing.</summary>
        public sealed class Inventory
        {
            private sealed class Storage : ItemBag
            {
                internal readonly Inventory Inventory;
                internal Storage(Inventory inventory) => Inventory = inventory;
                internal override object Identity => this;
                internal override bool Owned => Inventory.Owned;
                internal override bool StoredIsLive => Inventory.StoredIsLive;
                internal override bool Contains(object item) => Inventory._stacks.Contains((Stack)item);
                internal override object Revision(object item) => (((Stack)item).Position,((Stack)item).Kind);
                internal override IEnumerable<object> Candidates(object source, RuleAnswer answer) => Inventory.Search((Stack)source).InOrder(answer);
                internal override int Room(object item) => ((Stack)item).Limit - ((Stack)item).Count;
                internal override int Count(object item) => ((Stack)item).Count;
                internal override bool Equipped(object item) => ((Stack)item).Equipped;
                internal override Dictionary<string,string> Data(object item) => ((Stack)item).CustomData;
                internal override void SetCount(object item, int count)
                {
                    var stack = (Stack)item;
                    stack.Count = count;
                    if (count == 0) Inventory._stacks.Remove(stack);
                }
                internal override void Changed()
                {
                    Inventory.Notifications++;
                    Inventory.BeforeListeners?.Invoke();
                    Inventory.Listeners?.Invoke();
                    AfterChanged();
                }
                internal override System.Action Listeners => Inventory.Listeners;
                internal override void AfterChanged() => Inventory.FollowUps++;
                internal override object PrepareReturn(object template, object freed)
                {
                    int cell = freed is Stack source ? source.Position : Inventory.FreeCell();
                    if (!InBounds(cell,0,Inventory.Capacity,1) || Inventory._stacks.Any(s => s != freed && s.Position == cell)) return null;
                    var item = Copy((Stack)template,1);
                    item.Position = cell;
                    return item;
                }
                internal override void Insert(object prepared) => Inventory._stacks.Add((Stack)prepared);
            }

            private readonly ItemSession _session;
            private readonly Storage _storage;
            private readonly List<Stack> _stacks = new List<Stack>();
            /// <summary>Number of cells in the simulated inventory.</summary>
            public int Capacity { get; }
            /// <summary>Override the next free cell reported by the simulated inventory.</summary>
            public int? SuggestedCell { get; set; }
            private int FreeCell() => SuggestedCell ?? Enumerable.Range(0,Capacity)
                .Where(pos => !_stacks.Any(s => s.Position == pos)).DefaultIfEmpty(-1).First();
            private bool InGrid(int cell) => ItemBag.InBounds(cell,0,Capacity,1);
            /// <summary>Whether the simulated local peer owns this object.</summary>
            public bool Owned { get; set; } = true;
            /// <summary>Number of inventory change notifications delivered.</summary>
            public int Notifications { get; private set; }
            internal bool StoredIsLive { get; set; } = true;
            internal System.Action BeforeListeners, Listeners;
            internal System.Func<Stack,Stack> PatchedSearch { get; set; }
            private StackSearch<Stack> Search(Stack source) => new StackSearch<Stack>(_stacks.FindAll(s => s.Kind == source.Kind),
                PatchedSearch == null ? (System.Func<Stack>)null : () => PatchedSearch(source));
            internal int FollowUps;
            /// <summary>Stacks currently in the bag.</summary>
            public IReadOnlyList<Stack> Stacks => _stacks;
            internal Inventory(ItemSession session, int capacity)
            {
                _session = session;
                Capacity = capacity;
                _storage = new Storage(this);
            }
            /// <summary>Create a stack with the given count at SuggestedCell when it is set, otherwise at the first free cell.
            /// Returns null, adding nothing, when that cell is outside the bag, as when no cell is free.</summary>
            public Stack Add(int count)
            {
                int cell = FreeCell();
                return InGrid(cell) ? Place(count,cell) : null;
            }
            private Stack Place(int count, int cell)
            {
                var stack = new Stack { Count = count, Position = cell };
                _stacks.Add(stack);
                return stack;
            }
            /// <summary>Prepare a detached single item from the template and its record value. The template must not be null.
            /// The copy keeps its custom data and gets value as its record, or loses it when value is null. A value that is not
            /// well-formed text returns Invalid; a record of another version returns UnknownVersion.</summary>
            public ItemResult PrepareReturn(ItemRecord schema, Stack template, string value, out ReturnedItem output)
            {
                var detached = Copy(template,1);
                return _session.Prepare(schema, detached, detached.CustomData, value, out output);
            }
            /// <summary>Capture a reference to the stack using the supplied record schema. Stale, with no snapshot, when the
            /// stack is not in this bag. Absent returns a snapshot that can add the record; UnknownVersion returns one that cannot
            /// be edited. Capture works when Owned is false; a commit then returns ForeignOwner.</summary>
            public ItemResult Capture(ItemRecord schema, Stack stack, out ItemRef item) =>
                _session.Capture(_storage, stack, schema, out item);
            /// <summary>Pass a complete item to another container or peer.</summary>
            public bool Transfer(Stack stack, Inventory destination)
            {
                int cell = destination.FreeCell();
                if (!Owned || !_stacks.Contains(stack) || destination._stacks.Count >= destination.Capacity ||
                    !destination.InGrid(cell)) return false;
                _stacks.Remove(stack);
                var copy = Copy(stack,stack.Count);
                copy.Position = cell;
                destination._stacks.Add(copy);
                return true;
            }
            /// <summary>Replace a stack in this bag with a copy that keeps its session identity, count, kind, cell, limit,
            /// custom data and equipment: an equipped stack is equipped again in the same slot. While items is usable and the
            /// bag is owned, that consults the equip vetoes; otherwise it re-equips with no veto call, as the game's own equip
            /// does then. Snapshots captured before the move are stale: capture the returned stack again. No events, unless an
            /// equip veto refuses the re-equip. The copy then ends unequipped, and Unequipped is raised for it.</summary>
            public Stack Move(Stack stack)
            {
                int index = _stacks.IndexOf(stack);
                var replacement = Copy(stack, stack.Count);
                replacement.Slot = stack.Slot;
                _session.Follow(stack,replacement);
                _stacks[index] = replacement;
                if (!stack.Equipped) return replacement;
                if (!_session.Ready || !Owned || _session.MayEquip(replacement.CustomData,replacement.Slot,
                    schema => schema.Active && Owned && _stacks.Contains(replacement))) replacement.Equipped = true;
                else _session.Notify(ItemEventKind.Unequipped,replacement,replacement.CustomData,replacement.Slot);
                return replacement;
            }
            /// <summary>Read the equipped stack in the named slot when locally owned.</summary>
            public Stack Equipped(string slot) => Owned ? _stacks.Find(s => s.Equipped && s.Slot == slot) : null;

            /// <summary>Try to equip the stack in the requested slot.</summary>
            public bool TryEquip(Stack stack, string slot)
            {
                if (!Owned || !_stacks.Contains(stack) || !_session.MayEquip(stack.CustomData,slot,
                    schema => schema.Active && Owned && _stacks.Contains(stack))) return false;
                var previous = Equipped(slot);
                if (previous != null && previous != stack)
                {
                    previous.Equipped = false;
                    _session.Notify(ItemEventKind.Unequipped,previous,previous.CustomData,slot);
                }
                stack.Slot = slot;
                stack.Equipped = true;
                _session.Notify(ItemEventKind.Equipped,stack,stack.CustomData,slot);
                return true;
            }

            /// <summary>Take the requested units from a stack if its record permits splitting. Returns null unless the bag is
            /// owned and holds the stack, count is from 1 to the stack's count minus 1, the bag has fewer stacks than cells, and
            /// the suggested or next free cell lies inside the grid. The new stack goes to that cell.</summary>
            public Stack Split(Stack stack, int count)
            {
                int cell = FreeCell();
                if (!Owned || !_stacks.Contains(stack) || count < 1 || count >= stack.Count || _stacks.Count >= Capacity ||
                    !InGrid(cell) || !_session.Allow(stack.CustomData, null, count)) return null;
                var part = Copy(stack,count);
                part.Position = cell;
                stack.Count -= count;
                _stacks.Add(part);
                _session.Notify(ItemEventKind.Split,part,part.CustomData,Cell(part));
                return part;
            }
            /// <summary>Plan and apply a pickup into compatible stacks and available cells. False, moving nothing, when units need
            /// a cell and the suggested one is taken or outside the grid.</summary>
            public bool Pickup(Stack ground)
            {
                if (!Owned || ground.Count < 1 || _stacks.Contains(ground)) return false;
                int cell = FreeCell();
                var plan = new PickupPlan<Stack>(ground.Count,Search(ground),
                    s => s.Limit - s.Count,(s,passedOver) => _session.MayJoin(ground.CustomData,s.CustomData,passedOver),
                    PickupPlan<Stack>.EmptyRoom(_stacks.Count < Capacity && InGrid(cell) && _stacks.All(s => s.Position != cell),1,ground.Limit));
                if (!plan.Fits) return false;
                var merged = new List<Stack>();
                while (ground.Count > 0)
                {
                    var target = plan.Next();
                    if (target == null)
                    {
                        var remainder = Copy(ground,ground.Count);
                        remainder.Position = cell;
                        _stacks.Add(remainder);
                        ground.Count = 0;
                    }
                    else
                    {
                        if (!merged.Contains(target)) merged.Add(target);
                        target.Count++;
                        ground.Count--;
                    }
                }
                foreach (var target in merged) _session.Notify(ItemEventKind.Merged,target,target.CustomData,Cell(target));
                return true;
            }

            /// <summary>Whether the records permit two dropped stacks to merge: true when neither stack has a Volund item record or
            /// items is not usable, otherwise only when their custom data is identical and every registered merge callback
            /// accepts. A callback that throws refuses. Kind and capacity are not checked.</summary>
            public bool WorldMergeAllowed(Stack from,Stack to) => _session.WorldMerge(from.CustomData,to.CustomData);

            /// <summary>Replace the stack while applying the registered upgrade data rules.</summary>
            public bool Upgrade(Stack old)
            {
                if (!Owned || !_stacks.Contains(old) || !_session.UpgradeData(old.CustomData,out var data)) return false;
                var replacement = Copy(old,old.Count);
                replacement.CustomData = data;
                _stacks[_stacks.IndexOf(old)] = replacement;
                return true;
            }
            /// <summary>Move as many units as fit between compatible, authorized stacks.</summary>
            public bool Merge(Stack source, Stack destination)
            {
                if (!Owned || source == destination || !_stacks.Contains(source) || !_stacks.Contains(destination) ||
                    !_session.Allow(source.CustomData, destination.CustomData, source.Count)) return false;
                int units = System.Math.Min(source.Count,destination.Limit - destination.Count);
                if (source.Kind != destination.Kind || units <= 0) return false;
                destination.Count += units;
                source.Count -= units;
                if (source.Count == 0) _stacks.Remove(source);
                _session.Notify(ItemEventKind.Merged,destination,destination.CustomData,Cell(destination));
                return true;
            }
            private static string Cell(Stack stack) => stack.Position.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",0";
            private static Stack Copy(Stack stack, int count) => new Stack { Count = count,
                Kind = stack.Kind, Limit = stack.Limit, Position = stack.Position, CustomData = new Dictionary<string,string>(stack.CustomData) };
            /// <summary>Serialize the stacks, cells and custom data for a simulated reload. Equipped state is not saved.</summary>
            public byte[] Save()
            {
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream);
                writer.Write(_stacks.Count);
                foreach (var stack in _stacks)
                {
                    writer.Write(stack.Count);
                    writer.Write(stack.Kind);
                    writer.Write(stack.Position);
                    writer.Write(stack.Limit);
                    writer.Write(stack.CustomData.Count);
                    foreach (var pair in stack.CustomData) { writer.Write(pair.Key); writer.Write(pair.Value); }
                }
                return stream.ToArray();
            }
            /// <summary>Replace the bag contents from bytes produced by Save. The stacks are new, unequipped instances with new
            /// session identities: capture them again and equip them if needed. No events are raised.</summary>
            public void Load(byte[] bytes)
            {
                _stacks.Clear();
                using var reader = new BinaryReader(new MemoryStream(bytes));
                int size = reader.ReadInt32();
                for (int i = 0; i < size; i++)
                {
                    var stack = Place(reader.ReadInt32(),-1);
                    stack.Kind = reader.ReadString();
                    stack.Position = reader.ReadInt32();
                    stack.Limit = reader.ReadInt32();
                    int entries = reader.ReadInt32();
                    for (int j = 0; j < entries; j++) stack.CustomData.Add(reader.ReadString(), reader.ReadString());
                }
            }
        }
        /// <summary>Simulate a self-check or hook installation failure without changing stored item data.</summary>
        public void Disable() => Session.Enabled = false;
        /// <summary>Create an empty inventory with the specified number of cells.</summary>
        public Inventory Bag(int capacity) => new Inventory(Session, capacity);
    }
}
