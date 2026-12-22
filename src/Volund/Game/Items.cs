using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using System.Runtime.CompilerServices;
using Volund.Control;
using Volund.Game;
using Volund.Registry;
using Volund.Registry.Dependencies;
using B = Volund.Game.ItemBindings;
using D = ItemDrop.ItemData;
using I = Volund.Registry.Dependencies.ItemDependencies;

namespace Volund
{
    /// <summary>Experimental item records. All operations run on the owner's game thread.</summary>
    public static class Items
    {
        /// <summary>Register schemas and submit owner-thread edits on this session. Volund replaces it when it installs the
        /// item hooks at start-up: read it after Volund has loaded, not earlier.</summary>
        public static ItemSession Session { get; private set; } = new ItemSession(Callbacks.Guard);
        private static readonly GameStaticField<Player> Local = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private static Player Player => Local.Get();
        private static readonly ConditionalWeakTable<D, Follow> Moves = new ConditionalWeakTable<D, Follow>();
        private static ItemResult Fault(string operation, Exception error) => ItemBoundary.Fault(operation, error);
        private sealed class Follow { internal D Next; }

        /// <summary>Read the record without changing the item or requiring ownership.</summary>
        public static ItemResult Read(ItemRecord schema, D item, out string value)
        {
            try { return ReadCore(schema, item, out value); }
            catch (Exception error) { value = null; return Fault("Read",error); }
        }

        private static ItemResult ReadCore(ItemRecord schema, D item, out string value)
        {
            value = null;
            if (!Session.Ready || schema?.Session != Session) return ItemResult.Unusable;
            return item == null ? ItemResult.Absent : schema.Decode(B.Custom.Get(item), out value);
        }

        /// <summary>Read the visible drop's local item data.</summary>
        public static ItemResult Read(ItemRecord schema, ItemDrop drop, out string value)
        {
            try { return ReadCore(schema, drop, out value); }
            catch (Exception error) { value = null; return Fault("Read",error); }
        }

        private static ItemResult ReadCore(ItemRecord schema, ItemDrop drop, out string value)
        {
            value = null;
            if (!Session.Ready) return ItemResult.Unusable;
            return drop ? Read(schema, B.Drop.Get(drop), out value) : ItemResult.Absent;
        }

        /// <summary>Read a drop or item stand (-1) or armor stand slot. Supply the displayed prefab's item as a template.
        /// Invalid when the game's load of the item from the object throws; the service stays on.</summary>
        public static ItemResult Read(ItemRecord schema, ZDO zdo, D template, int slot, out string value)
        {
            try { return ReadCore(schema, zdo, template, slot, out value); }
            catch (Exception error) { value = null; return Fault("Read",error); }
        }

        private static ItemResult ReadCore(ItemRecord schema, ZDO zdo, D template, int slot, out string value)
        {
            value = null;
            if (!Session.Ready) return ItemResult.Unusable;
            if (zdo == null || template == null) return ItemResult.Absent;
            D scratch = B.Clone.Call(template);
            B.Custom.Get(scratch).Clear();
            var load = B.Load.Call;
            var loaded = ItemBoundary.Load(() => load(scratch, zdo, slot));
            return loaded == ItemResult.Ok ? Read(schema, scratch, out value) : loaded;
        }

        /// <summary>Read an occupied item stand using a detached copy of the supplied template.</summary>
        public static ItemResult Read(ItemRecord schema, ItemStand stand, D template, out string value)
        {
            try { return ReadCore(schema, stand, template, out value); }
            catch (Exception error) { value = null; return Fault("Read",error); }
        }

        private static ItemResult ReadCore(ItemRecord schema, ItemStand stand, D template, out string value)
        {
            value = null;
            if (!Session.Ready) return ItemResult.Unusable;
            if (!stand || !B.StandView.Get(stand) || !B.StandOccupied.Call(stand)) return ItemResult.Absent;
            return Read(schema, B.Zdo.Call(B.StandView.Get(stand)), template, -1, out value);
        }

        /// <summary>Read an occupied armor stand slot using a detached copy of the supplied template.</summary>
        public static ItemResult Read(ItemRecord schema, ArmorStand stand, int slot, D template, out string value)
        {
            try { return ReadCore(schema, stand, slot, template, out value); }
            catch (Exception error) { value = null; return Fault("Read",error); }
        }

        private static ItemResult ReadCore(ItemRecord schema, ArmorStand stand, int slot, D template, out string value)
        {
            value = null;
            if (!Session.Ready) return ItemResult.Unusable;
            if (slot < 0 || slot >= (B.ArmorKeys.Get()?.Length ?? 0)) return ItemResult.Invalid;
            if (!stand || !B.ArmorView.Get(stand) || !B.ArmorOccupied.Call(stand,slot)) return ItemResult.Absent;
            return Read(schema, B.Zdo.Call(B.ArmorView.Get(stand)), template, slot, out value);
        }

        /// <summary>Resolve a previously seen item across whole-stack grid moves. Capture again before editing. It follows
        /// recorded moves only: Ok means the chain ends at an item, not that the item is still in an inventory. Capture
        /// checks that.</summary>
        public static ItemResult Resolve(D item, out D current)
        {
            current = null;
            if (!Session.Ready) return ItemResult.Unusable;
            while (item != null && Moves.TryGetValue(item, out var moved)) item = moved.Next;
            current = item;
            return item == null ? ItemResult.Absent : ItemResult.Ok;
        }

        /// <summary>Capture a compare-and-set snapshot in the local bag or the supplied container. Absent with a snapshot:
        /// the item is there without this record, and the snapshot can add one through Commit. Absent without one: no
        /// container was given and there is no local player. UnknownVersion also returns a snapshot, which cannot be edited.
        /// Stale: the item is not in that inventory. Capture does not check ownership; Commit does. Nor does it check whether
        /// the chest's stored contents are newer than its live list: Commit then answers Stale, also for a new capture, until
        /// the game has read them, within about a second or once the chest is closed on this machine. Then capture again and
        /// commit again.</summary>
        public static ItemResult Capture(ItemRecord schema, D item, out ItemRef snapshot, Container container = null)
        {
            try { return CaptureCore(schema, item, out snapshot, container); }
            catch (Exception error) { snapshot = null; return Fault("Capture",error); }
        }

        private static ItemResult CaptureCore(ItemRecord schema, D item, out ItemRef snapshot, Container container)
        {
            snapshot = null;
            if (!Session.Ready) return ItemResult.Unusable;
            var player = Player;
            if (!ReferenceEquals(container,null) && !container) return ItemResult.Stale;
            if (!container && !player) return ItemResult.Absent;
            var bag = new Bag(player, container);
            return Session.Capture(bag, item, schema, out snapshot);
        }

        /// <summary>Snapshot a prefab or detached item and its returned payload before attempting a socket swap. The
        /// template must have a prefab (Invalid otherwise). The copy is unequipped, keeps the template's other custom data,
        /// and gets <paramref name="value"/> as its record, or loses the record when value is null. A value that is not
        /// well-formed text returns Invalid. A record of another version returns UnknownVersion.</summary>
        public static ItemResult PrepareReturn(ItemRecord schema, D template, string value, out ReturnedItem output)
        {
            try { return PrepareReturnCore(schema, template, value, out output); }
            catch (Exception error) { output = null; return Fault("PrepareReturn",error); }
        }

        /// <summary>Prepare one unit directly from a registered prefab, retaining its save identity. Invalid for a missing
        /// prefab; otherwise as the other overload.</summary>
        public static ItemResult PrepareReturn(ItemRecord schema, ItemDrop prefab, string value, out ReturnedItem output)
        {
            output = null;
            if (!Session.Ready) return ItemResult.Unusable;
            if (!prefab) return ItemResult.Invalid;
            try
            {
                var template = B.Clone.Call(B.Drop.Get(prefab));
                B.Prefab.Set(template, prefab.gameObject);
                return PrepareReturnCore(schema,template,value,out output);
            }
            catch (Exception error) { return Fault("PrepareReturn",error); }
        }

        private static ItemResult PrepareReturnCore(ItemRecord schema, D template, string value, out ReturnedItem output)
        {
            output = null;
            if (!Session.Ready) return ItemResult.Unusable;
            if (template == null || !B.Prefab.Get(template)) return ItemResult.Invalid;
            var detached = B.Clone.Call(template);
            B.Equipped.Set(detached, false);
            return Session.Prepare(schema, detached, B.Custom.Get(detached), value, out output);
        }

        private sealed class Bag : ItemBag
        {
            private readonly Player _player;
            private readonly Container _container;
            private readonly Inventory _bag;
            private readonly bool _upgraded;
            private List<D> _publish;
            internal Bag(Player player, Container container)
            {
                _player = player;
                _container = container;
                _bag = container ? B.ContainerBag.Call(container) : B.PlayerBag.Call(player);
            }
            internal Bag(Inventory upgraded)
            {
                _bag = upgraded;
                _upgraded = true;
            }
            internal override object Identity => _bag;
            internal override bool Owned => !ReferenceEquals(_container, null)
                ? _container && B.ContainerOwner.Call(_container) && B.ContainerBag.Call(_container) == _bag
                : _player && _player == Player && B.PlayerOwner.Call(_player) && B.PlayerBag.Call(_player) == _bag;
            internal override bool StoredIsLive => ReferenceEquals(_container, null) || ShowsStored(_container);
            internal override bool Contains(object item) => B.List.Call(_bag).Contains((D)item);
            internal override object Revision(object item) =>
                (B.Quality.Get((D)item), B.World.Get((D)item), B.Prefab.Get((D)item), B.Position.Get((D)item));
            internal override int Count(object item) => B.Stack.Get((D)item);
            internal override bool Equipped(object item) => B.Equipped.Get((D)item);
            internal override Dictionary<string,string> Data(object item) => B.Custom.Get((D)item);
            internal override void PrepareCommit(bool inserting)
            {
                _ = B.Changed.Call;
                _publish = B.List.Call(_bag);
                if (inserting && _publish.Capacity == _publish.Count) _publish.Capacity = checked(_publish.Count + 1);
            }
            internal override void SetCount(object item, int count)
            {
                B.Stack.Set((D)item, count);
                if (count == 0) _publish.Remove((D)item);
            }
            internal override IEnumerable<object> Candidates(object item, RuleAnswer answer) =>
                Search(_bag,(D)item,Matches(_bag,(D)item).ToArray(),CustomFinder()).InOrder(answer);
            internal override int Room(object target) => Space((D)target);
            internal override object PrepareReturn(object template, object freed)
            {
                if (freed == null && B.Empty.Call(_bag) <= 0) return null;
                var copy = B.Clone.Call((D)template);
                B.Stack.Set(copy, 1);
                var pos = freed != null ? B.Position.Get((D)freed) : B.Slot.Call(_bag, false);
                if (!ValidCell(_bag,pos,(D)freed)) return null;
                B.Position.Set(copy,pos);
                return copy;
            }
            internal override void Insert(object prepared) => _publish.Add((D)prepared);
            internal override void Changed() => B.Changed.Call(_bag, _upgraded, false);
            internal override Action Listeners => I.OnChanged.Resolved == null ? null : B.OnChanged.Get(_bag);
            internal override void AfterChanged() => AfterInventory(_bag);
        }

        private static readonly (string name, GameField<Humanoid,D> field)[] Slots =
        {
            ("right", B.Right), ("left", B.Left), ("right", B.HiddenRight), ("left", B.HiddenLeft),
            ("chest", B.Chest), ("legs", B.Leg), ("helmet", B.Helmet), ("shoulder", B.Shoulder),
            ("utility", B.Utility), ("ammo", B.Ammo), ("trinket", B.Trinket)
        };
        private static readonly ConditionalWeakTable<UnityEngine.GameObject, string> PrefabNames =
            new ConditionalWeakTable<UnityEngine.GameObject, string>();
        private static bool Fixed(D item, out float weight, out float armour)
        {
            weight = armour = 0;
            if (!Session.HasFixedStats || item == null) return false;
            var prefab = B.Prefab.Get(item);
            return prefab && Session.TryFixedStats(PrefabNames.GetValue(prefab, p => p.name), out weight, out armour);
        }

        private static void Armour(D __instance, ref float __result)
        {
            try { if (Fixed(__instance, out _, out var value)) __result = value; }
            catch (Exception error) { Fault("reading a fixed armour",error); }
        }

        private static void Weight(D __instance, int stackOverride, ref float __result)
        {
            try
            {
                if (Fixed(__instance, out var unit, out _))
                    __result = unit * (stackOverride < 0 ? B.Stack.Get(__instance) : stackOverride);
            }
            catch (Exception error) { Fault("reading a fixed weight",error); }
        }

        private static void UnitWeight(D __instance, ref float __result)
        {
            try { if (Fixed(__instance, out var value, out _)) __result = value; }
            catch (Exception error) { Fault("reading a fixed weight",error); }
        }

        private static string GridSlot(D item)
        {
            var pos = B.Position.Get(item);
            return Bind.Resolved<FieldInfo>(I.GridX).GetValue(pos) + "," + Bind.Resolved<FieldInfo>(I.GridY).GetValue(pos);
        }

        private static string Slot(Player player, D item)
        {
            foreach (var slot in Slots) if (slot.field.Get(player) == item) return slot.name;
            return null;
        }

        internal static void Install()
        {
            Session = new ItemSession(Callbacks.Guard) { Health = new ItemBoundary() };
            if (!Api.IsUsable(ServiceNames.Items)) return;
            void Hook(MethodDependency target, string name, bool prefix, bool finalizer = false)
            {
                var method = typeof(Items).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
                var hook = finalizer ? Hooks.Finalizer(ServiceCatalog.Items, target, method, HarmonyLib.Priority.Last) : prefix ? Hooks.Prefix(ServiceCatalog.Items, target, method) : Hooks.Postfix(ServiceCatalog.Items, target, method);
                if (hook == null) throw new InvalidOperationException("Could not install " + target.Id);
            }
            var stats = new[] {
                Hooks.Postfix(ServiceCatalog.Items, I.Weight, PatchMethod(nameof(Weight))),
                Hooks.Postfix(ServiceCatalog.Items, I.UnitWeight, PatchMethod(nameof(UnitWeight))),
                Hooks.Postfix(ServiceCatalog.Items, I.Armour, PatchMethod(nameof(Armour)))
            };
            Session.FixedStatsEnabled = stats.All(h => h != null);
            if (!Session.FixedStatsEnabled)
            {
                foreach (var hook in stats) hook?.Dispose();
                VolundPlugin.Warn("Volund: fixed item stats unavailable. Item records remain active.");
            }
            Hook(I.Equip, nameof(OnEquip), true);
            Hook(I.Equip, nameof(AfterEquipment), false);
            Hook(I.Unequip, nameof(AfterEquipment), false);
            Hook(I.Changed, nameof(AfterInventory), false);
            Hook(I.Place, nameof(OnPlace), true);
            Hook(I.Place, nameof(AfterPlace), false);
            Hook(I.Move, nameof(BeforeMove), true);
            Hook(I.Move, nameof(AfterMove), false);
            if (Hooks.Transpiler(ServiceCatalog.Items,I.AutoStack,typeof(Items).GetMethod(nameof(WorldStack),
                BindingFlags.NonPublic | BindingFlags.Static)) == null) throw new InvalidOperationException("World merge hook failed");
            Hook(I.CanAdd,nameof(CanAdd),false);
            Hook(I.GroundSplit,nameof(GroundSplit),true);
            if (Hooks.Transpiler(ServiceCatalog.Items,I.Craft,typeof(Items).GetMethod(nameof(CraftEdges),
                BindingFlags.NonPublic | BindingFlags.Static)) == null) throw new InvalidOperationException("Upgrade hook failed");
            Hook(I.Slot,nameof(FactoryCell),true);
            Hook(I.Craft,nameof(BeginCraft),true);
            Hook(I.Craft,nameof(EndCraft),false,true);
            Hook(I.Add, nameof(BeginAdd), true);
            Hook(I.Add, nameof(EndAdd), false, true);
            Hook(I.AddAt, nameof(BeginAddAt), true);
            Hook(I.AddAt, nameof(EndAdd), false, true);
            foreach (var target in new[] { I.Add,I.AddAt })
                if (Hooks.Transpiler(ServiceCatalog.Items,target,PatchMethod(nameof(AddEdges))) == null)
                    throw new InvalidOperationException("Inventory allocation hook failed");
            InstallChests();
            InstallStand(I.StandAttach,I.StandQueue,nameof(StandEdge));
            InstallStand(I.ArmorAttach,I.ArmorQueue,nameof(ArmorEdge));
            Session.Enabled = true;
        }

        private static void InstallStand(MethodDependency attach, FieldDependency queue, string rewrite)
        {
            if (attach.Resolved == null || queue.Resolved == null) return;
            Hooks.Transpiler(ServiceCatalog.Items,attach,PatchMethod(rewrite),
                error => ItemBoundary.SwitchOff(attach.Id,"installing the hook on " + attach.Id,error));
        }

        private static void InstallChests()
        {
            if (new Dependency[] { I.ContainerView,I.StoredItems,HoldDependencies.Read,I.ContainerLoad,I.ContainerSave }.Any(d => d.Resolved == null)) return;
            var load = Hooks.Postfix(ServiceCatalog.Items,I.ContainerLoad,PatchMethod(nameof(AfterChestLoad)),
                failure: error => IgnoreStored(I.ContainerLoad,"installing the hook on " + I.ContainerLoad.Id,error));
            if (load == null) return;
            var save = Hooks.Postfix(ServiceCatalog.Items,I.ContainerSave,PatchMethod(nameof(AfterChestSave)),
                failure: error => IgnoreStored(I.ContainerSave,"installing the hook on " + I.ContainerSave.Id,error));
            _followsChests = save != null;
            if (save == null) load.Dispose();
        }

        private sealed class Contents { internal byte[] Bytes; }
        private static readonly ConditionalWeakTable<Container,Contents> Shown = new ConditionalWeakTable<Container,Contents>();
        private static bool _followsChests;

        private static void IgnoreStored(Dependency part, string what, Exception error)
        {
            _followsChests = false;
            ItemBoundary.SwitchOff(part.Id,what,error);
        }

        private static byte[] Stored(Container chest) =>
            B.StoredBytes.Call(B.Zdo.Call(B.ContainerView.Get(chest)),B.StoredItems.Get(),null);

        private static void AfterChestLoad(Container __instance, bool __result)
        {
            try { if (_followsChests && __result) Shown.GetOrCreateValue(__instance).Bytes = Stored(__instance); }
            catch (Exception error) { IgnoreStored(I.ContainerLoad,"following a chest's load",error); }
        }

        private static void AfterChestSave(Container __instance)
        {
            try { if (_followsChests) Shown.GetOrCreateValue(__instance).Bytes = Stored(__instance); }
            catch (Exception error) { IgnoreStored(I.ContainerSave,"following a chest's save",error); }
        }

        private static bool ShowsStored(Container chest)
        {
            try { return !_followsChests || !Shown.TryGetValue(chest,out var shown) || StoredBytes.Same(Stored(chest),shown.Bytes); }
            catch (Exception error)
            {
                IgnoreStored(I.StoredItems,"reading a chest's stored contents",error);
                return true;
            }
        }

        internal static void InstallEquipCompletion()
        {
            if (Hooks.Transpiler(ServiceCatalog.EquipCompletion, I.AdvanceQueue, PatchMethod(nameof(QueueEquipEdge))) == null)
                throw new InvalidOperationException("Equip completion hook failed");
        }

        private static readonly GameMethod<Func<Humanoid,D,bool,bool>> Equip = Bind.Method<Func<Humanoid,D,bool,bool>>(I.Equip);
        private static readonly QueuedEquip Completing = new QueuedEquip();

        private static IEnumerable<CodeInstruction> QueueEquipEdge(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            int count = 0;
            for (int i = 0; i < body.Count; i++)
            {
                var code = body[i];
                if (code.Calls((MethodInfo)I.Equip.Resolved))
                {
                    string load = i >= 3 ? body[i - 3].opcode.Name : "";
                    if ((load != "ldloc" && !load.StartsWith("ldloc.", StringComparison.Ordinal)) ||
                        !body[i - 2].LoadsField((FieldInfo)I.ActionItem.Resolved) || body[i - 1].opcode != OpCodes.Ldc_I4_1)
                        throw new InvalidOperationException("Queued equip item source changed.");
                    yield return new CodeInstruction(body[i - 3].opcode, body[i - 3].operand).MoveLabelsFrom(code);
                    code.opcode = OpCodes.Call;
                    code.operand = PatchMethod(nameof(FinishQueuedEquip));
                    count++;
                }
                yield return code;
            }
            if (count != 1) throw new InvalidOperationException("Expected one queued EquipItem call.");
        }

        private static bool FinishQueuedEquip(Humanoid owner, D item, bool effects, object action)
        {
            Completing.Begin(owner, item, action);
            try { return Equip.Call(owner, item, effects); }
            finally { Completing.End(); }
        }

        /// <summary>Consume the current native queue completion during admission to EquipItem. True only while the game's
        /// timed-equip queue is calling EquipItem, for the same owner, item and action objects; the first true consumes
        /// it.</summary>
        public static bool TakeEquipCompletion(Humanoid owner, D item, object action) => Completing.Take(owner, item, action);

        private static void AfterEquipment(Humanoid __instance)
        {
            try { if (Session.Ready && __instance == Player) _dirty = true; }
            catch (Exception error) { Fault("following an equipment change",error); }
        }
        private static void AfterInventory(Inventory __instance)
        {
            try { if (Session.Ready && Player && B.PlayerBag.Call(Player) == __instance) _dirty = true; }
            catch (Exception error) { Fault("following an inventory change",error); }
        }
        private static bool OnEquip(Humanoid __instance, D item)
        {
            if (!Session.Ready || item == null || !Player || __instance != Player || !B.PlayerOwner.Call(Player)) return true;
            var player = Player;
            var bag = B.PlayerBag.Call(player);
            return Session.MayEquip(B.Custom.Get(item), "equip", schema => schema.Active && player &&
                player == Player && B.PlayerOwner.Call(player) && B.List.Call(bag).Contains(item));
        }

        private sealed class Placement
        {
            internal D Target;
            internal int Count;
        }
        private static bool OnPlace(Inventory __instance, D item, int amount, int x, int y, out Placement __state)
        {
            __state = null;
            if (!Session.Ready || item == null) return true;
            var target = B.At.Call(__instance, x, y);
            int count = B.Stack.Get(item);
            if (target == null && amount >= count) return true;
            __state = new Placement { Target = target, Count = count };
            return Session.Allow(B.Custom.Get(item), target == null ? null : B.Custom.Get(target), amount);
        }
        private static void AfterPlace(Inventory __instance, D item, int x, int y, Placement __state)
        {
            if (!Session.Ready || __state == null || B.Stack.Get(item) >= __state.Count ||
                !Player || !B.PlayerOwner.Call(Player) || B.PlayerBag.Call(Player) != __instance) return;
            Emit(__state.Target == null ? ItemEventKind.Split : ItemEventKind.Merged,
                __state.Target ?? B.At.Call(__instance,x,y), "inventory");
        }
        private static IEnumerable<CodeInstruction> WorldStack(IEnumerable<CodeInstruction> original)
        {
            var il = original.ToList();
            int matches = 0;
            for (int n = 4; n < il.Count; n++)
            {
                if (il[n].opcode != OpCodes.Bgt && il[n].opcode != OpCodes.Bgt_S) continue;
                if (!il[n-2].LoadsField((FieldInfo)I.Stack.Resolved) || !il[n-3].LoadsField((FieldInfo)I.Drop.Resolved)) continue;
                if (!il[n-4].opcode.Name.StartsWith("ldloc",StringComparison.Ordinal)) continue;
                il.InsertRange(n+1,new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(il[n-4].opcode,il[n-4].operand),
                    new CodeInstruction(OpCodes.Call,typeof(Items).GetMethod(nameof(WorldPair),BindingFlags.Static|BindingFlags.NonPublic)),
                    new CodeInstruction(OpCodes.Brfalse,il[n].operand) });
                matches++;
            }
            if (matches != 1) throw new InvalidOperationException("Expected one whole-drop capacity comparison");
            return il;
        }

        private static bool WorldPair(ItemDrop destination, ItemDrop source)
        {
            if (!Session.Ready) return true;
            return Session.WorldMerge(B.Custom.Get(B.Drop.Get(source)),B.Custom.Get(B.Drop.Get(destination)));
        }

        private static bool GroundSplit(Humanoid __instance, D item, int amount) =>
            !Session.Ready || item == null || __instance != Player ||
            Session.MaySplit(B.Custom.Get(item),B.Stack.Get(item),amount);

        private static IEnumerable<CodeInstruction> StandEdge(IEnumerable<CodeInstruction> instructions) =>
            ReplaceCheck(instructions,I.StandOccupied,nameof(StandTaken));
        private static IEnumerable<CodeInstruction> ArmorEdge(IEnumerable<CodeInstruction> instructions) =>
            ReplaceCheck(instructions,I.ArmorOccupied,nameof(ArmorTaken));

        private static IEnumerable<CodeInstruction> ReplaceCheck(IEnumerable<CodeInstruction> instructions, MethodDependency occupied, string replacement)
        {
            var code = instructions.ToList();
            int check = Checking.HealthRewrite.CallIndex(code,i => i.Calls((MethodInfo)occupied.Resolved),occupied,1);
            code[check].opcode = OpCodes.Call;
            code[check].operand = PatchMethod(replacement);
            return code;
        }

        private static bool StandTaken(ItemStand stand)
        {
            if (B.StandOccupied.Call(stand)) return true;
            try
            {
                if (!Session.Ready) return false;
                var item = B.StandQueue.Get(stand);
                return !Session.MaySplit(B.Custom.Get(item),B.Stack.Get(item),1);
            }
            catch (Exception error)
            {
                Fault("asking the split rule for an item stand",error);
                return false;
            }
        }

        private static bool ArmorTaken(ArmorStand stand, int slot)
        {
            if (B.ArmorOccupied.Call(stand,slot)) return true;
            try
            {
                if (!Session.Ready) return false;
                var item = B.ArmorQueue.Get(stand);
                return !Session.MaySplit(B.Custom.Get(item),B.Stack.Get(item),1);
            }
            catch (Exception error)
            {
                Fault("asking the split rule for an armor stand",error);
                return false;
            }
        }

        private sealed class Craft
        {
            internal Inventory Bag;
            internal D Original;
            internal Dictionary<string,string> Data;
            internal Player Owner;
            internal bool Reserved;
            internal bool Creating;
            internal Vector2i Position;
            internal Dictionary<string,string> Expected;
        }
        private static Craft _craft;
        private static bool BeginCraft(InventoryGui __instance, Player player, out Craft __state)
        {
            __state = _craft;
            _craft = null;
            if (!Session.Ready) return true;
            var item = B.Upgrade.Get(__instance);
            if (item == null || !Managed(item)) return true;
            if (!player || player != Player || !B.PlayerOwner.Call(player)) return false;
            var bag = B.PlayerBag.Call(player);
            if (B.Stack.Get(item) != 1 || !ValidCell(bag,B.Position.Get(item),item) ||
                !Session.UpgradeData(B.Custom.Get(item),out var data)) return false;
            _craft = new Craft { Bag = bag, Owner = player, Original = item, Data = data,
                Position = B.Position.Get(item), Expected = new Dictionary<string,string>(B.Custom.Get(item)) };
            return true;
        }
        private static void EndCraft(Craft __state) => _craft = __state;

        private static IEnumerable<CodeInstruction> CraftEdges(IEnumerable<CodeInstruction> instructions)
        {
            int removes = 0, factories = 0, breaks = 0;
            foreach (var code in instructions)
            {
                if (code.Calls((MethodInfo)I.Remove.Resolved))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = PatchMethod(nameof(ReserveOld));
                    removes++;
                }
                else if (code.Calls((MethodInfo)I.Factory.Resolved))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = PatchMethod(nameof(CreateReplacement));
                    factories++;
                }
                else if (code.LoadsField((FieldInfo)I.BreakRefund.Resolved))
                {
                    if (breaks++ == 0) yield return new CodeInstruction(OpCodes.Call,PatchMethod(nameof(CompleteBreak)));
                }
                yield return code;
            }
            if (removes != 1 || factories != 4 || breaks != 2)
                throw new InvalidOperationException("Unrecognized crafting replacement paths");
        }
        private static MethodInfo PatchMethod(string name) => typeof(Items).GetMethod(name,BindingFlags.NonPublic | BindingFlags.Static);
        private static bool Current(Craft craft) => Session.Ready && craft.Owner && craft.Owner == Player &&
            B.PlayerOwner.Call(craft.Owner) && B.PlayerBag.Call(craft.Owner) == craft.Bag &&
            ValidCell(craft.Bag,craft.Position,craft.Original) && B.Stack.Get(craft.Original) == 1 &&
            ItemSession.Equal(craft.Expected,B.Custom.Get(craft.Original));

        private static bool ReserveOld(Inventory bag,D original)
        {
            if (_craft == null || _craft.Bag != bag || _craft.Original != original) return B.Remove.Call(bag,original);
            _craft.Reserved = true;
            return Current(_craft);
        }
        private static void CompleteBreak()
        {
            var craft = _craft;
            if (craft == null || !craft.Reserved) return;
            _craft = null;
            if (Current(craft)) B.Remove.Call(craft.Bag,craft.Original);
        }

        private static D CreateReplacement(Inventory bag,string name,int count,int quality,int variant,long crafter,
            string crafterName,Vector2i pos,bool cheated,bool pickedUp,bool dropIfFull)
        {
            var craft = _craft;
            if (craft == null || !craft.Reserved || bag != craft.Bag)
                return B.Factory.Call(bag,name,count,quality,variant,crafter,crafterName,pos,cheated,pickedUp,dropIfFull);
            if (!Current(craft) || !Equals(pos,craft.Position) || count != 1) return null;
            craft.Creating = true;
            try { return B.Factory.Call(bag,name,count,quality,variant,crafter,crafterName,pos,cheated,pickedUp,false); }
            finally { craft.Creating = false; }
        }
        private static bool FactoryCell(Inventory __instance,ref Vector2i __result)
        {
            try
            {
                if (_craft?.Creating != true || _craft.Bag != __instance) return true;
                __result = _craft.Position;
                return false;
            }
            catch (Exception error)
            {
                Fault("placing an upgraded item",error);
                return true;
            }
        }
        private static bool ValidCell(Inventory bag, Vector2i pos, D expected)
        {
            int x = (int)Bind.Resolved<FieldInfo>(I.GridX).GetValue(pos);
            int y = (int)Bind.Resolved<FieldInfo>(I.GridY).GetValue(pos);
            return ItemBag.InBounds(x,y,B.Width.Call(bag),B.Height.Call(bag)) && B.At.Call(bag,x,y) == expected;
        }
        private static int Space(D item) => B.Max.Get(B.Shared.Get(item)) - B.Stack.Get(item);
        private static bool Managed(D item) => B.Custom.Get(item).Keys.Any(key => key.StartsWith("volund.item/",StringComparison.Ordinal));
        private static IEnumerable<D> Matches(Inventory bag, D source)
        {
            string name = B.Name.Get(B.Shared.Get(source));
            return B.List.Call(bag).Where(i => i != source && B.Quality.Get(i) == B.Quality.Get(source) &&
                B.World.Get(i) == B.World.Get(source) && B.Name.Get(B.Shared.Get(i)) == name && B.SameType.Call(i,source));
        }
        private static bool CustomFinder() => Harmony.GetPatchInfo((MethodInfo)I.FreeStack.Resolved)?.Owners.Count > 0;
        private static StackSearch<D> Search(Inventory bag,D source,D[] matches,bool patched) => new StackSearch<D>(matches,
            patched ? () => B.Find.Call(bag,B.Name.Get(B.Shared.Get(source)),B.Quality.Get(source),B.World.Get(source)) : (Func<D>)null);

        private static PickupPlan<D> Plan(Inventory bag,D source,int count,Vector2i? requested,bool everyCell,out Vector2i cell)
        {
            cell = default;
            if (!Session.Ready) return null;
            if (!Managed(source))
            {
                string name = B.Name.Get(B.Shared.Get(source));
                if (!B.List.Call(bag).Any(target => B.Name.Get(B.Shared.Get(target)) == name && Managed(target))) return null;
            }
            StackSearch<D> search;
            int cells;
            bool custom = CustomFinder();
            var slot = B.Slot.Call;
            var topFirst = B.TopFirst.Call;
            try
            {
                search = Search(bag,source,Matches(bag,source).ToArray(),custom);
                cell = requested ?? slot(bag,topFirst(bag,source));
                cells = everyCell ? B.Empty.Call(bag) : 1;
            }
            catch (Exception error)
            {
                GameCalls.Forgive(ServiceNames.Items,"The inventory's search for a stack or a cell",error);
                return PickupPlan<D>.Refused;
            }
            int stackSize = B.Max.Get(B.Shared.Get(source));
            cells = PickupPlan<D>.CellsCounted(count,cells,stackSize,custom || Managed(source));
            long emptyRoom = PickupPlan<D>.EmptyRoom(ValidCell(bag,cell,null),cells,stackSize);
            return new PickupPlan<D>(count,search,Space,
                (target,passedOver) => Session.MayJoin(B.Custom.Get(source),B.Custom.Get(target),passedOver),emptyRoom);
        }
        private static void CanAdd(Inventory __instance,D item,int stack,ref bool __result)
        {
            if (!__result || item == null) return;
            try { __result = Plan(__instance,item,stack <= 0 ? B.Stack.Get(item) : stack,null,stack > 0,out _)?.Fits ?? true; }
            catch (Exception error) { Fault("checking room for a pickup",error); }
        }
        private static void BeforeMove(Inventory __instance, Inventory fromInventory, D item, int amount, int x, int y, out bool __state)
        {
            __state = Session.Ready && __instance == fromInventory && item != null && amount == B.Stack.Get(item)
                && B.At.Call(__instance, x, y) == null;
        }
        private static void AfterMove(Inventory __instance, Inventory fromInventory, D item, int x, int y, bool __result, bool __state)
        {
            if (!__state || !Session.Ready || !__result || fromInventory != __instance || B.Stack.Get(item) != 0) return;
            var target = B.At.Call(__instance, x, y);
            if (target != null && target != item)
            {
                Session.Follow(item,target);
                Moves.GetOrCreateValue(item).Next = target;
            }
            _dirty = true;
        }

        private sealed class Addition
        {
            internal Addition Previous;
            internal Inventory Bag;
            internal D Source;
            internal PickupPlan<D> Plan;
            internal Vector2i Cell;
            internal readonly Dictionary<D,int> Counts = new Dictionary<D,int>();
        }
        private static Addition _addition;
        private static bool BeginAdd(Inventory __instance, D item, out Addition __state) =>
            BeginAddition(__instance,item,null,out __state);

        private static bool BeginAddAt(Inventory __instance, D item, Vector2i pos, ref bool __result, out Addition __state)
        {
            var craft = _craft;
            if (craft?.Creating != true || craft.Bag != __instance) return BeginAddition(__instance,item,pos,out __state);
            __state = null;
            __result = false;
            if (!Equals(pos,craft.Position) || B.Prefab.Get(item) != B.Prefab.Get(craft.Original) || !Current(craft)) return false;
            var list = B.List.Call(__instance);
            int index = list.IndexOf(craft.Original);
            if (index < 0) return false;
            foreach (var pair in craft.Data) B.Custom.Get(item)[pair.Key] = pair.Value;
            B.Position.Set(item,pos);
            var bag = new Bag(__instance);
            bag.PrepareCommit(false);
            list[index] = item;
            craft.Creating = false;
            _craft = null;
            __result = true;
            Session.Announce(bag);
            return false;
        }

        private static bool BeginAddition(Inventory bag,D item,Vector2i? pos,out Addition state)
        {
            state = null;
            try
            {
                state = new Addition { Bag = bag, Source = item, Previous = _addition };
                _addition = state;
                state.Plan = Plan(bag,item,B.Stack.Get(item),pos,false,out state.Cell);
                return state.Plan == null || (Session.Ready && state.Plan.Fits);
            }
            catch (Exception error)
            {
                Fault("planning a pickup",error);
                return true;
            }
        }

        private static void EndAdd(Addition __state)
        {
            if (__state == null) return;
            try
            {
                _addition = __state.Previous;
                if (!Session.Ready || __state.Counts.Count == 0 || !Player ||
                    !B.PlayerOwner.Call(Player) || B.PlayerBag.Call(Player) != __state.Bag) return;
                foreach (var pair in __state.Counts)
                    if (B.Stack.Get(pair.Key) > pair.Value) Emit(ItemEventKind.Merged,pair.Key,"inventory");
            }
            catch (Exception error) { Fault("reporting merged stacks",error); }
        }

        private static IEnumerable<CodeInstruction> AddEdges(IEnumerable<CodeInstruction> instructions)
        {
            int finds = 0;
            foreach (var code in instructions)
            {
                if (code.Calls((MethodInfo)I.FreeStack.Resolved))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = PatchMethod(nameof(PickTarget));
                    finds++;
                }
                else if (code.Calls((MethodInfo)I.Slot.Resolved))
                {
                    code.opcode = OpCodes.Call;
                    code.operand = PatchMethod(nameof(PickCell));
                }
                yield return code;
            }
            if (finds != 1) throw new InvalidOperationException("Expected a single automatic stack lookup");
        }

        private static D PickTarget(Inventory bag,string name,int quality,float level) =>
            Planned(bag,out var target) ? target : B.Find.Call(bag,name,quality,level);

        private static bool Planned(Inventory bag,out D target)
        {
            target = null;
            try
            {
                var state = _addition;
                if (state?.Bag != bag || state.Plan == null) return false;
                target = state.Plan.Next();
                if (target != null && !state.Counts.ContainsKey(target)) state.Counts[target] = B.Stack.Get(target);
                return true;
            }
            catch (Exception error)
            {
                Fault("choosing a stack",error);
                target = null;
                return false;
            }
        }
        private static Vector2i PickCell(Inventory bag,bool topFirst) =>
            _addition?.Bag == bag && _addition.Plan != null ? _addition.Cell : B.Slot.Call(bag,topFirst);

        private static void Emit(ItemEventKind kind, D item, string slot)
        {
            if (item == null || Session.Guard.InCallback) return;
            Session.Notify(kind, item, B.Custom.Get(item), slot == "inventory" ? GridSlot(item) : slot);
        }

        private sealed class Observed
        {
            internal D Item;
            internal string Slot;
            internal string Grid;
            internal Dictionary<string,string> Data;
        }

        private static Dictionary<Guid,Observed> _previous = new Dictionary<Guid,Observed>();
        private static bool _dirty = true;
        private static Player _observedPlayer;
        private static int _observedRevision;
        internal static void Observe()
        {
            if (!Session.Ready || Session.Guard.InCallback || !Session.Records.Values.Any(r => r.Events != null)) return;
            if (!_dirty && _observedPlayer == Player && _observedRevision == Session.RegistrationRevision) return;
            _observedRevision = Session.RegistrationRevision;
            _dirty = false;
            _observedPlayer = Player;
            var current = new Dictionary<Guid,Observed>();
            var player = Player;
            if (player && B.PlayerOwner.Call(player))
            {
                foreach (var item in B.List.Call(B.PlayerBag.Call(player)))
                {
                    var data = B.Custom.Get(item);
                    if (!data.Keys.Any(Session.Records.ContainsKey)) continue;
                    current[Session.Identify(item)] = new Observed { Item = item, Slot = Slot(player,item),
                        Grid = GridSlot(item), Data = new Dictionary<string,string>(data) };
                }
            }
            var old = _previous;
            _previous = current;
            foreach (var pair in old)
            {
                var before = pair.Value;
                if (!current.TryGetValue(pair.Key, out var after))
                    Session.Notify(ItemEventKind.Left,before.Item,before.Data,before.Grid);
                if (before.Slot != null && after?.Slot != before.Slot)
                    Session.Notify(ItemEventKind.Unequipped,before.Item,before.Data,before.Slot);
            }
            foreach (var pair in current)
            {
                var after = pair.Value;
                if (!old.TryGetValue(pair.Key, out var before))
                    Session.Notify(ItemEventKind.Entered,after.Item,after.Data,after.Grid);
                if (after.Slot != null && before?.Slot != after.Slot)
                    Session.Notify(ItemEventKind.Equipped,after.Item,after.Data,after.Slot);
            }
        }
        internal static void Shutdown()
        {
            Session.Enabled = false;
            _previous.Clear();
            _addition = null;
            _craft = null;
            _observedPlayer = null;
            _dirty = true;
        }
    }
}
