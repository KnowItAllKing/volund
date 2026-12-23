using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Runtime.CompilerServices;
using Volund.Control;

namespace Volund
{
    /// <summary>Result of an experimental item operation.</summary>
    public enum ItemResult
    {
        /// <summary>Operation completed.</summary>
        Ok,
        /// <summary>The item carries no record for this key.</summary>
        Absent,
        /// <summary>The stored envelope is opaque to this schema.</summary>
        UnknownVersion,
        /// <summary>The provider or schema is unavailable on this thread.</summary>
        Unusable,
        /// <summary>The item moved, disappeared or changed after capture, or its chest's stored contents are newer than the
        /// chest's live list. In the second case a new capture is refused too until the game has read them: within about a
        /// second, or once the chest is closed on this machine.</summary>
        Stale,
        /// <summary>This machine no longer owns the inventory.</summary>
        ForeignOwner,
        /// <summary>Both items must be in the same inventory.</summary>
        DifferentInventory,
        /// <summary>Unequip the item before editing it.</summary>
        Equipped,
        /// <summary>The requested count exceeds the source stack or is negative.</summary>
        InvalidCount,
        /// <summary>The displaced item needs an empty cell.</summary>
        Full,
        /// <summary>The provider has already published this operation.</summary>
        AlreadyCommitted,
        /// <summary>The request has an invalid key, ID, slot or operand, or the game cannot load the item that was read.</summary>
        Invalid,
        /// <summary>A consumer callback is running.</summary>
        Busy,
        /// <summary>A stacking rule or foreign metadata prevents consumption.</summary>
        Refused,
    }

    /// <summary>Handling of this record when vanilla replaces an item at the crafting station.</summary>
    public enum UpgradePolicy
    {
        /// <summary>Transfer the record and its declared companion keys.</summary>
        Carry,
        /// <summary>Veto the upgrade before unequipping or consuming ingredients. Applies whenever the item carries this
        /// record, in any version.</summary>
        Refuse,
        /// <summary>Allow the upgrade and discard the recognized version of the record with its companion keys. A record of
        /// another version is carried.</summary>
        Drop
    }

    /// <summary>A schema lease. Payloads are consumer-defined strings, including the empty string.</summary>

    public sealed class ItemRecord : IDisposable
    {
        internal readonly ItemSession Session;
        internal readonly string Key;
        internal readonly string Prefix;
        internal bool Active = true;
        internal UpgradePolicy Upgrade;
        internal readonly HashSet<string> OwnedKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _warnings = new HashSet<string>();
        internal bool Failed(string callback, string error)
        {
            if (error == null) return false;
            if (_warnings.Add(callback)) Callbacks.Warn?.Invoke(Key + " " + callback + ": " + error);
            return true;
        }
        internal readonly ConsumerFunc<string,string,bool> Merge;
        internal readonly ConsumerFunc<string,int,bool> Split;
        internal readonly ConsumerFunc<string,string,bool> Equip;
        internal readonly ConsumerAction<ItemEvent> Events;

        internal ItemRecord(ItemSession session, string key, int version, Func<string,string,bool> merge,
            Func<string,int,bool> split, Func<string,string,bool> equip, Action<ItemEvent> events)
        {
            Session = session;
            Key = key;
            Prefix = version.ToString(CultureInfo.InvariantCulture) + ":";
            if (merge != null) Merge = new ConsumerFunc<string,string,bool>(merge);
            if (split != null) Split = new ConsumerFunc<string,int,bool>(split);
            if (equip != null) Equip = new ConsumerFunc<string,string,bool>(equip);
            if (events != null) Events = new ConsumerAction<ItemEvent>(events);
        }

        internal ItemResult Decode(Dictionary<string,string> data, out string value)
        {
            value = null;
            if (!Session.Ready || !Active) return ItemResult.Unusable;
            if (!data.TryGetValue(Key, out string raw)) return ItemResult.Absent;
            if (raw == null || !raw.StartsWith(Prefix, StringComparison.Ordinal)) return ItemResult.UnknownVersion;
            value = raw.Substring(Prefix.Length);
            return ItemResult.Ok;
        }

        /// <summary>Release this schema, its subscriptions and its fixed stats. Stored item data survives disposal. Call on
        /// the session's thread; inside a Volund callback the release happens when the callback returns. Idempotent.</summary>
        public void Dispose() => Session.Guard.Defer(() =>
        {
            if (!Active) return;
            Active = false;
            Session.ReleaseFixedStats(this);
            Session.Records.Remove(Key);
            Session.RegistrationRevision++;
        });
    }

    /// <summary>Changes observed on the local player's own inventory and equipment; in the game, containers raise no
    /// events. Entered, Left, Equipped and Unequipped compare observations taken at Volund updates: a change undone
    /// between two observations is not reported, and the first observation after a schema registers or the local player
    /// changes can report Entered for items already there. These four are about your own record, in the version your
    /// schema reads: another mod's record on the same item raises nothing for you, and neither does a changed payload.</summary>
    public enum ItemEventKind
    {
        /// <summary>Your record appeared in the bag: an item came with it, or an edit added it to an item already there. A worn
        /// item raises Equipped as well.</summary>
        Entered,
        /// <summary>Your record left the bag: its item left, or an edit removed it from an item that is still there. An item
        /// that was worn raises Unequipped as well. The event carries the record's last observed payload and cell.</summary>
        Left,
        /// <summary>The item entered the named equipment slot, or your record was added while the item was worn there.</summary>
        Equipped,
        /// <summary>The item left the named equipment slot, or your record was removed while the item was worn there.</summary>
        Unequipped,
        /// <summary>The new stack inherited the source record.</summary>
        Split,
        /// <summary>The destination stack retained its record.</summary>
        Merged,
    }

    /// <summary>A post-change notification on the game thread.</summary>
    public readonly struct ItemEvent
    {
        internal ItemEvent(ItemEventKind kind, Guid identity, string value, string slot)
        { Kind = kind; Identity = identity; Value = value; Slot = slot; }
        /// <summary>Session identity, retained across whole-stack grid moves.</summary>
        public Guid Identity { get; }
        /// <summary>The observed transition.</summary>
        public ItemEventKind Kind { get; }
        /// <summary>Payload of the registered record.</summary>
        public string Value { get; }
        /// <summary>Grid coordinates or the equipment slot name.</summary>
        public string Slot { get; }
    }

    /// <summary>A compare-and-set snapshot. Capture again after moving or changing the stack.</summary>
    public sealed class ItemRef
    {
        internal ItemBag Bag;
        internal object Item;
        internal object Revision;
        internal bool WasEquipped;
        internal Dictionary<string,string> Data;
        internal ItemRecord Schema;
        /// <summary>Session identity, retained across whole-stack grid moves.</summary>
        public Guid Identity { get; internal set; }
        /// <summary>Stack count at capture.</summary>
        public int Count { get; internal set; }
        /// <summary>Payload of the registered record.</summary>
        public string Value { get; internal set; }
        internal ItemRef() {}
    }

    /// <summary>One displaced unit, reconstructed by the consumer from its socket record.</summary>
    public sealed class ReturnedItem
    {
        internal ItemRecord Schema;
        internal object Template;
        /// <summary>Return a distinct unit when native stack matching could discard its instance fields. When true, the
        /// unit joins no stack: the commit needs an empty cell, or the cell of a second stack it consumes completely, and
        /// returns Full otherwise.</summary>
        public bool RequireOwnSlot { get; set; }
        internal ReturnedItem() { }
    }

    internal abstract class ItemBag
    {
        internal static bool InBounds(int x,int y,int width,int height) => x >= 0 && x < width && y >= 0 && y < height;
        internal abstract bool Owned { get; }
        internal virtual bool StoredIsLive => true;
        internal abstract object Identity { get; }
        internal abstract bool Contains(object item);
        internal virtual object Revision(object item) => null;
        internal abstract int Count(object item);
        internal abstract bool Equipped(object item);
        internal abstract Dictionary<string,string> Data(object item);
        internal virtual void PrepareCommit(bool inserting) { }
        internal abstract void SetCount(object item, int count);
        internal abstract void Changed();
        internal virtual Action Listeners => null;
        internal virtual void AfterChanged() { }
        internal abstract IEnumerable<object> Candidates(object source, RuleAnswer answer);
        internal abstract int Room(object target);
        internal abstract object PrepareReturn(object template, object freed);
        internal abstract void Insert(object prepared);
    }

    /// <summary>A single-use conditional edit of the records on one worn equipment set.</summary>
    public sealed class EquipmentEdit
    {
        internal readonly ItemRef[] Items;
        internal readonly string[] Values;
        internal bool Published;
        /// <summary>Capture one replacement payload per snapshot. Later changes to either array do not alter the edit.</summary>
        public EquipmentEdit(ItemRef[] items, string[] values)
        {
            if (items == null || values == null || items.Length == 0 || items.Length != values.Length)
                throw new ArgumentException("Each equipment snapshot needs one replacement payload.");
            Items = (ItemRef[])items.Clone();
            Values = (string[])values.Clone();
        }

        /// <summary>Validate every equipped snapshot before publishing any record. Retry is harmless. The snapshots must be
        /// distinct, captured while equipped, still equipped and unchanged, and in the same locally owned inventory. A null
        /// payload removes that record. A payload that is not well-formed text returns Invalid and changes nothing.</summary>
        public ItemResult Commit() => Items[0]?.Schema.Session.CommitEquipment(this) ?? ItemResult.Invalid;
    }

    /// <summary>Owner-thread registration and transaction decisions shared by the provider and kit.</summary>
    public sealed class ItemSession
    {
        internal int RegistrationRevision;
        internal readonly Dictionary<string,ItemRecord> Records = new Dictionary<string,ItemRecord>();
        internal readonly CallbackGuard Guard;
        private readonly int _thread = Thread.CurrentThread.ManagedThreadId;
        private readonly HashSet<Guid> _done = new HashSet<Guid>();
        private sealed class Identity { internal Guid Id = Guid.NewGuid(); }
        private readonly ConditionalWeakTable<object,Identity> _identities = new ConditionalWeakTable<object,Identity>();
        internal Guid Identify(object item) => _identities.GetOrCreateValue(item).Id;
        internal void Follow(object from, object to) => _identities.GetOrCreateValue(to).Id = Identify(from);

        internal interface IHealth { bool Usable { get; } void Fault(Exception error); void Forgive(string place, Exception error); }
        internal IHealth Health;
        internal bool Enabled;
        internal ItemSession(CallbackGuard guard) { Guard = guard; }
        internal bool Ready => Thread.CurrentThread.ManagedThreadId == _thread && Enabled && (Health == null || Health.Usable) && !Guard.ShutdownPending;
        /// <summary>Register a versioned record with the original callback signature, no companion keys and
        /// <see cref="UpgradePolicy.Carry"/>. The rules of the full overload apply.</summary>
        public ItemResult Register(Source source,int version,out ItemRecord schema,Func<string,string,bool> merge,
            Func<string,int,bool> split,Func<string,string,bool> equip,Action<ItemEvent> events) =>
            Register(source,version,out schema,merge,split,equip,events,null,UpgradePolicy.Carry);

        /// <summary>Register one schema on the session's thread, outside Volund callbacks (Busy there). Returns Invalid
        /// unless <paramref name="source"/> is valid and its GUID and name are well-formed text, <paramref name="version"/>
        /// is at least 1, no active schema has the same plugin GUID and source name, and each companion key is nonempty,
        /// well-formed text, outside <c>volund.item/</c> and unclaimed by another schema.
        /// Merge receives the source and destination payloads; either is null when that stack has no record. Returning true
        /// accepts keeping the destination payload. Without a merge callback, stacks merge only when their stored values are
        /// identical. Two drops on the ground merge only when their custom data is equal, and then a merge callback is asked
        /// for that pair too. Split receives the payload and the number of units leaving the stack (split off, or consumed by a
        /// partial Commit); returning true accepts copying the payload to them. An item stand or armor stand that takes one unit
        /// of a larger stack asks it for that unit: when it refuses, the stand stays empty and the stack keeps the unit. Without a split callback, splits are allowed.
        /// Equip receives the payload and a slot: the game passes <c>equip</c>, the kit the slot the test names. Returning
        /// false from equip vetoes the attempt. A callback that throws vetoes too. Callbacks can run more than once per
        /// operation. A merge, split or equip callback only decides: it must not change an item, a bag, a drop or a stand. Merge and
        /// split are not asked about a record of another version: equal ones merge, and units leave the stack. An item keeps a record whose schema is not registered, but that schema's callbacks and upgrade policy
        /// are not asked, and an upgrade keeps companion keys only for records whose schema is registered.</summary>
        public ItemResult Register(Source source, int version, out ItemRecord schema, Func<string,string,bool> merge = null,
            Func<string,int,bool> split = null, Func<string,string,bool> equip = null, Action<ItemEvent> events = null, string[] ownedKeys = null, UpgradePolicy upgrade = UpgradePolicy.Carry)
        {
            schema = null;
            if (!Ready) return ItemResult.Unusable;
            if (Guard.InCallback) return ItemResult.Busy;
            if (!source.IsValid || version < 1 || !Enum.IsDefined(typeof(UpgradePolicy),upgrade) ||
                !WellFormed.Text(source.PluginGuid) || !WellFormed.Text(source.Name)) return ItemResult.Invalid;
            string key = "volund.item/" + Uri.EscapeDataString(source.PluginGuid) + "/" + Uri.EscapeDataString(source.Name);
            if (Records.ContainsKey(key)) return ItemResult.Invalid;
            schema = new ItemRecord(this, key, version, merge, split, equip, events);
            schema.Upgrade = upgrade;
            if (ownedKeys != null)
            {
                foreach (string owned in ownedKeys)
                {
                    if (string.IsNullOrEmpty(owned) || !WellFormed.Text(owned) || owned.StartsWith("volund.item/",StringComparison.Ordinal) ||
                        Records.Values.Any(r => r.OwnedKeys.Contains(owned))) { schema = null; return ItemResult.Invalid; }
                    schema.OwnedKeys.Add(owned);
                }
            }
            Records.Add(key, schema);
            RegistrationRevision++;
            return ItemResult.Ok;
        }

        private readonly Dictionary<string,(ItemRecord schema, float weight, float armour)> _fixedStats =
            new Dictionary<string,(ItemRecord, float, float)>(StringComparer.Ordinal);

        internal bool FixedStatsEnabled;
        internal bool HasFixedStats => _fixedStats.Count != 0 && Ready && FixedStatsEnabled;
        internal void ReleaseFixedStats(ItemRecord owner)
        {
            foreach (var key in _fixedStats.Where(p => p.Value.schema == owner).Select(p => p.Key).ToArray())
                _fixedStats.Remove(key);
        }

        /// <summary>Override per-unit weight and final armour (including quality and world-level scaling)
        /// of every item with this prefab name. Registration lasts until the schema is disposed.
        /// Returns Unusable if the optional stat hooks are unavailable. Item records remain independent.
        /// <paramref name="prefab"/> is the exact prefab object name; weight and armour must be finite and not negative
        /// (Invalid). One active schema owns each name: another schema gets Refused, and the owner may replace its values.
        /// Busy inside a Volund callback.</summary>
        public ItemResult SetFixedStats(ItemRecord schema, string prefab, float weight, float armour)
        {
            if (!FixedStatsEnabled || !Ready || schema?.Session != this || !schema.Active) return ItemResult.Unusable;
            if (Guard.InCallback) return ItemResult.Busy;
            if (string.IsNullOrEmpty(prefab) || !float.IsFinite(weight) || !float.IsFinite(armour) ||
                weight < 0 || armour < 0) return ItemResult.Invalid;
            if (_fixedStats.TryGetValue(prefab, out var old) && old.schema.Active && old.schema != schema)
                return ItemResult.Refused;
            _fixedStats[prefab] = (schema, weight, armour);
            return ItemResult.Ok;
        }

        internal bool TryFixedStats(string prefab, out float weight, out float armour)
        {
            weight = armour = 0;
            if (!HasFixedStats || prefab == null || !_fixedStats.TryGetValue(prefab, out var stats) || !stats.schema.Active)
                return false;
            weight = stats.weight;
            armour = stats.armour;
            return true;
        }

        internal ItemResult Capture(ItemBag bag, object item, ItemRecord schema, out ItemRef snapshot)
        {
            snapshot = null;
            if (!Ready || schema?.Session != this || !schema.Active) return ItemResult.Unusable;
            if (item == null || bag == null || !bag.Contains(item)) return ItemResult.Stale;
            var data = new Dictionary<string,string>(bag.Data(item));
            var result = schema.Decode(data, out string value);
            snapshot = new ItemRef { Bag = bag, Item = item, Schema = schema, Data = data, Revision = bag.Revision(item), WasEquipped = bag.Equipped(item),
                Identity = Identify(item), Count = bag.Count(item), Value = value };
            return result;
        }

        internal ItemResult Prepare(ItemRecord schema, object detached, Dictionary<string,string> data, string value,
            out ReturnedItem output)
        {
            output = null;
            if (!Ready || schema?.Session != this || !schema.Active) return ItemResult.Unusable;
            if (!WellFormed.Text(value)) return ItemResult.Invalid;
            if (schema.Decode(data, out _) == ItemResult.UnknownVersion) return ItemResult.UnknownVersion;
            if (value == null) data.Remove(schema.Key);
            else data[schema.Key] = schema.Prefix + value;
            output = new ReturnedItem { Template = detached, Schema = schema };
            return ItemResult.Ok;
        }

        private ItemResult Check(ItemRef item, bool allowEquipped = false)
        {
            if (!Ready || item?.Schema.Session != this || !item.Schema.Active) return ItemResult.Unusable;
            var bag = item.Bag;
            if (!bag.Owned) return ItemResult.ForeignOwner;
            if (!bag.StoredIsLive) return ItemResult.Stale;
            if (!bag.Contains(item.Item) || bag.Count(item.Item) != item.Count || !Equals(bag.Revision(item.Item), item.Revision) ||
                !Equal(bag.Data(item.Item), item.Data)) return ItemResult.Stale;
            bool equipped = bag.Equipped(item.Item);
            if (equipped && !allowEquipped) return ItemResult.Equipped;
            if (equipped != item.WasEquipped) return ItemResult.Stale;
            return item.Schema.Decode(item.Data, out _) == ItemResult.UnknownVersion ? ItemResult.UnknownVersion : ItemResult.Ok;
        }

        internal static bool Equal(Dictionary<string,string> a, Dictionary<string,string> b) =>
            a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var value) && p.Value == value);

        /// <summary>Commit without edits to companion keys.</summary>
        public ItemResult Commit(Guid operation,ItemRef first,string value,ItemRef second,string secondValue,
            int consume,ReturnedItem returnTemplate,bool allowEquippedDestination) =>
            Commit(operation,first,value,second,secondValue,consume,returnTemplate,allowEquippedDestination,null,null);

        /// <summary>Replace one or two payloads (null removes a record), optionally consume from the second
        /// stack and return one copy of a captured template. Operation ids are scoped to the provider session.
        /// <paramref name="operation"/> must not be empty; only a successful commit spends it. The snapshots must be of
        /// distinct stacks in the same locally owned inventory; only <paramref name="first"/> may be equipped, and only with
        /// <paramref name="allowEquippedDestination"/>. Each companion-key dictionary may hold only keys its operand's schema
        /// claimed (Refused otherwise); a null value removes the key. Consuming is refused when the second stack carries
        /// custom data other than its record and its schema's companion keys; consuming part of it also needs its split
        /// callbacks' consent. A payload or companion value that is not well-formed text, such as one with an unpaired
        /// surrogate, returns Invalid before any callback is asked. A spent operation id still returns
        /// AlreadyCommitted. A commit on a chest item answers Stale while the chest's stored contents are newer than its live
        /// list, as just after the chest came from another machine. The game reads them within about a second; while the chest
        /// is open on this machine it reads them only once it is closed. After that, capture again and commit again.</summary>
        public ItemResult Commit(Guid operation, ItemRef first, string value, ItemRef second = null,
            string secondValue = null, int consume = 0, ReturnedItem returnTemplate = null, bool allowEquippedDestination = false, Dictionary<string,string> firstKeys = null, Dictionary<string,string> secondKeys = null)
        {
            if (!Ready) return ItemResult.Unusable;
            try { return CommitCore(operation,first,value,second,secondValue,consume,returnTemplate,allowEquippedDestination,firstKeys,secondKeys); }
            catch (Exception error)
            {
                Health?.Fault(error);
                return ItemResult.Unusable;
            }
        }

        private ItemResult CommitCore(Guid operation, ItemRef first, string value, ItemRef second,
            string secondValue, int consume, ReturnedItem returnTemplate, bool allowEquippedDestination, Dictionary<string,string> firstKeys, Dictionary<string,string> secondKeys)
        {
            if (Guard.InCallback) return ItemResult.Busy;
            if (operation == Guid.Empty || first == null) return ItemResult.Invalid;
            if (_done.Contains(operation)) return ItemResult.AlreadyCommitted;
            var firstExtra = firstKeys?.ToArray();
            var secondExtra = secondKeys?.ToArray();
            if (!WellFormed.Text(value) || !WellFormed.Text(secondValue) || !WellValued(firstExtra) || !WellValued(secondExtra))
                return ItemResult.Invalid;
            var result = Check(first,allowEquippedDestination);
            if (result != ItemResult.Ok) return result;
            if (consume < 0 || consume > (second?.Count ?? 0)) return ItemResult.InvalidCount;
            if (second != null)
            {
                if (first.Bag.Identity != second.Bag.Identity) return ItemResult.DifferentInventory;
                if (first.Item == second.Item) return ItemResult.Invalid;
                result = Check(second);
                if (result != ItemResult.Ok) return result;
            }
            if (consume > 0 && second.Data.Keys.Any(key => key != second.Schema.Key && !second.Schema.OwnedKeys.Contains(key))) return ItemResult.Refused;
            if (second != null && consume > 0 && consume < second.Count)
            {
                if (!Allow(second.Data, null, consume)) return ItemResult.Refused;
                result = Check(first,allowEquippedDestination);
                if (result != ItemResult.Ok) return result;
                result = Check(second);
                if (result != ItemResult.Ok) return result;
            }
            if (firstExtra != null && firstExtra.Any(p => !first.Schema.OwnedKeys.Contains(p.Key)) ||
                secondExtra != null && (second == null || secondExtra.Any(p => !second.Schema.OwnedKeys.Contains(p.Key))))
                return ItemResult.Refused;
            object returned = null;
            object mergeTarget = null;
            int mergeCount = 0;
            Dictionary<string,string> mergeData = null;
            object mergeRevision = null;
            if (returnTemplate != null)
            {
                if (returnTemplate.Schema.Session != this || !returnTemplate.Schema.Active) return ItemResult.Unusable;
                var answer = new RuleAnswer();
                foreach (var target in returnTemplate.RequireOwnSlot ? Enumerable.Empty<object>() :
                    first.Bag.Candidates(returnTemplate.Template,answer))
                {
                    bool source = target == second?.Item;
                    if (source && consume == second.Count || first.Bag.Room(target) + (source ? consume : 0) < 1) continue;
                    var data = new Dictionary<string,string>(first.Bag.Data(target));
                    int count = first.Bag.Count(target);
                    object revision = first.Bag.Revision(target);
                    var projected = data;
                    if (source || target == first.Item)
                    {
                        projected = new Dictionary<string,string>(data);
                        var edited = source ? second : first;
                        var payload = source ? secondValue : value;
                        Publish(projected,edited.Schema.Key,payload == null ? null : edited.Schema.Prefix + payload);
                        var extras = source ? secondExtra : firstExtra;
                        if (extras != null) foreach (var pair in extras) Publish(projected,pair.Key,pair.Value);
                    }
                    answer.Refused = !MayJoin(first.Bag.Data(returnTemplate.Template),projected,answer.PassedOver);
                    if (answer.Refused) continue;
                    mergeData = data;
                    mergeRevision = revision;
                    mergeTarget = target;
                    mergeCount = count;
                    break;
                }
                if (mergeTarget == null) returned = first.Bag.PrepareReturn(returnTemplate.Template, second != null && consume == second.Count ? second.Item : null);
                if (returned == null && mergeTarget == null) return ItemResult.Full;
            }
            var firstData = first.Bag.Data(first.Item);
            var secondData = second == null ? null : first.Bag.Data(second.Item);
            if (firstExtra != null) firstData.EnsureCapacity(checked(firstData.Count + firstExtra.Length + 1));
            if (secondExtra != null) secondData.EnsureCapacity(checked(secondData.Count + secondExtra.Length + 1));
            var firstWire = Encode(first, firstData, value);
            var secondWire = second == null ? null : Encode(second, secondData, secondValue);
            first.Bag.PrepareCommit(returned != null);
            result = Check(first,allowEquippedDestination);
            if (result != ItemResult.Ok) return result;
            if (second != null && (result = Check(second)) != ItemResult.Ok) return result;
            if (mergeTarget != null && (!first.Bag.Contains(mergeTarget) || first.Bag.Room(mergeTarget) + (mergeTarget == second?.Item ? consume : 0) < 1 ||
                first.Bag.Count(mergeTarget) != mergeCount || !Equals(first.Bag.Revision(mergeTarget),mergeRevision) ||
                !Equal(first.Bag.Data(mergeTarget),mergeData))) return ItemResult.Stale;
            _done.Add(operation);
            Publish(firstData, first.Schema.Key, firstWire);
            if (second != null)
            {
                Publish(secondData, second.Schema.Key, secondWire);
                if (consume > 0) first.Bag.SetCount(second.Item, second.Count - consume);
            }
            if (firstExtra != null) foreach (var p in firstExtra) Publish(firstData,p.Key,p.Value);
            if (secondExtra != null) foreach (var p in secondExtra) Publish(secondData,p.Key,p.Value);
            if (mergeTarget != null) first.Bag.SetCount(mergeTarget, mergeCount - (mergeTarget == second?.Item ? consume : 0) + 1);
            if (returned != null) first.Bag.Insert(returned);
            Announce(first.Bag);
            return ItemResult.Ok;
        }

        internal void Announce(ItemBag bag)
        {
            try { bag.Changed(); }
            catch (Exception e)
            {
                Health?.Forgive("Inventory.Changed", e);
                TellListeners(bag);
            }
        }

        private void TellListeners(ItemBag bag)
        {
            try
            {
                foreach (Action listener in bag.Listeners?.GetInvocationList() ?? Array.Empty<Delegate>())
                {
                    try { listener(); }
                    catch (Exception e)
                    { Health?.Forgive($"Inventory.m_onChanged ({listener.Method.DeclaringType}.{listener.Method.Name})", e); }
                }
                bag.AfterChanged();
            }
            catch (Exception e) { Health?.Fault(e); }
        }

        internal ItemResult CommitEquipment(EquipmentEdit edit)
        {
            if (!Ready) return ItemResult.Unusable;
            if (Guard.InCallback) return ItemResult.Busy;
            if (edit.Published) return ItemResult.AlreadyCommitted;
            if (!edit.Values.All(WellFormed.Text)) return ItemResult.Invalid;
            try
            {
                var bag = edit.Items[0].Bag;
                var data = new Dictionary<string,string>[edit.Items.Length];
                var wires = new string[data.Length];
                for (int i = 0; i < data.Length; i++)
                {
                    var item = edit.Items[i];
                    if (item == null || item.Schema.Session != this || !item.WasEquipped) return ItemResult.Invalid;
                    if (item.Bag.Identity != bag.Identity) return ItemResult.DifferentInventory;
                    for (int j = 0; j < i; j++)
                        if (edit.Items[j].Item == item.Item) return ItemResult.Invalid;
                    var result = Check(item, true);
                    if (result != ItemResult.Ok) return result;
                    data[i] = bag.Data(item.Item);
                    wires[i] = Encode(item, data[i], edit.Values[i]);
                }
                bag.PrepareCommit(false);
                foreach (var item in edit.Items)
                {
                    var result = Check(item, true);
                    if (result != ItemResult.Ok) return result;
                }
                for (int i = 0; i < data.Length; i++)
                    Publish(data[i], edit.Items[i].Schema.Key, wires[i]);
                edit.Published = true;
                Announce(bag);
                return ItemResult.Ok;
            }
            catch (Exception e) { Health?.Fault(e); return ItemResult.Unusable; }
        }

        private static bool WellValued(KeyValuePair<string,string>[] keys) => keys == null || keys.All(p => WellFormed.Text(p.Value));

        private static string Encode(ItemRef item, Dictionary<string,string> data, string value)
        {
            if (value == null) return null;
            if (!data.ContainsKey(item.Schema.Key)) data.EnsureCapacity(checked(data.Count + 1));
            return item.Schema.Prefix + value;
        }

        private static void Publish(Dictionary<string,string> data, string key, string wire)
        {
            if (wire == null) data.Remove(key);
            else data[key] = wire;
        }

        internal bool MayEquip(Dictionary<string,string> data, string slot, Func<ItemRecord,bool> stillOwned)
        {
            if (!Ready) return false;
            foreach (var schema in Records.Values.ToArray())
            {
                if (schema.Equip == null || schema.Decode(data,out var value) != ItemResult.Ok) continue;
                if (Guard.InCallback) return false;
                bool decision = schema.Equip.Call(Guard, value, slot, stillOwned, schema, out var allowed, out var error);
                if (schema.Failed("equip",error)) return false;
                if (!decision || !schema.Active || !allowed) return false;
            }
            return true;
        }

        internal void Notify(ItemEventKind kind, object item, Dictionary<string,string> data, string slot)
        {
            if (!Ready || Guard.InCallback) return;
            foreach (var schema in Records.Values.ToArray())
            {
                if (schema.Decode(data,out var value) == ItemResult.Ok && !Raise(schema,kind,item,value,slot)) return;
            }
        }

        internal bool Raise(ItemRecord schema, ItemEventKind kind, object item, string value, string slot)
        {
            if (schema.Events == null) return true;
            var change = new ItemEvent(kind, Identify(item), value, slot);
            bool decision = schema.Events.Call(Guard, change, s => s.Active && s.Session.Ready, schema, out var error);
            schema.Failed("event",error);
            return decision;
        }

        internal bool UpgradeData(Dictionary<string,string> source, out Dictionary<string,string> carried)
        {
            carried = new Dictionary<string,string>();
            foreach (var pair in source)
            {
                if (!pair.Key.StartsWith("volund.item/",StringComparison.Ordinal)) continue;
                if (Records.TryGetValue(pair.Key,out var record))
                {
                    if (record.Upgrade == UpgradePolicy.Refuse) return false;
                    if (record.Upgrade == UpgradePolicy.Drop && record.Decode(source,out _) == ItemResult.Ok) continue;
                    foreach (var key in record.OwnedKeys)
                        if (source.TryGetValue(key,out var raw)) carried[key] = raw;
                }
                carried[pair.Key] = pair.Value;
            }
            return true;
        }

        internal bool WorldMerge(Dictionary<string,string> from,Dictionary<string,string> to) =>
            !Ready || !(from.Keys.Any(ManagedKey) || to.Keys.Any(ManagedKey)) || Equal(from,to) && Allow(from,to,1);
        internal bool MaySplit(Dictionary<string,string> data, int stack, int leaving) =>
            leaving >= stack || Allow(data,null,leaving);
        internal bool MayJoin(Dictionary<string,string> from, Dictionary<string,string> to, bool passedOver) =>
            (!passedOver || SameForeignData(from,to)) && Allow(from,to,1);
        private static bool ManagedKey(string key) => key.StartsWith("volund.item/",StringComparison.Ordinal);
        private static bool SameForeignData(Dictionary<string,string> from, Dictionary<string,string> to) =>
            from.Keys.Concat(to.Keys).Where(key => !ManagedKey(key)).All(key =>
                from.TryGetValue(key,out var left) && to.TryGetValue(key,out var right) && left == right);

        internal bool Allow(Dictionary<string,string> from, Dictionary<string,string> to, int count)
        {
            if (!Ready) return false;
            var keys = from.Keys.Concat(to?.Keys ?? Enumerable.Empty<string>()).Distinct().ToArray();
            if (!keys.Any(ManagedKey)) return true;
            if (to != null && !SameForeignData(from,to)) return false;
            foreach (string key in keys.Where(ManagedKey))
            {
                if (Guard.InCallback) return false;
                from.TryGetValue(key, out string a);
                string b = null;
                to?.TryGetValue(key, out b);
                Records.TryGetValue(key, out var schema);
                if (to != null && a == b && schema?.Merge == null) continue;
                if (schema == null || schema.Decode(from, out var left) == ItemResult.UnknownVersion)
                { if (to != null && a != b) return false; continue; }
                bool decision, allowed;
                string error;
                if (to == null)
                {
                    if (schema.Split == null) continue;
                    decision = schema.Split.Call(Guard,left,count,s => s.Active,schema,out allowed,out error);
                }
                else
                {
                    if (schema.Decode(to,out var right) == ItemResult.UnknownVersion || schema.Merge == null) return false;
                    decision = schema.Merge.Call(Guard,left,right,s => s.Active,schema,out allowed,out error);
                }
                if (schema.Failed(to == null ? "split" : "merge",error) || !decision || !allowed) return false;
            }
            return true;
        }
    }
}
