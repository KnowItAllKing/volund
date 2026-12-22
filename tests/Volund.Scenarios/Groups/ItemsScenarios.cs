using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Bench.Harness;
using HarmonyLib;
using UnityEngine;
using Volund.Scenarios.Framework;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.ItemsScenarios))]

namespace Volund.Scenarios.Groups
{
    public sealed class ItemsScenarios : ScenarioGroup
    {
        private const string CompletionOutage = "volund.items.equip-completion-outage";
        private const string OutageReason = "items.equip-completion-outage";
        private const float CompletionMargin = 5f;

        private static readonly string[] TimedEquipCandidates =
            { "ArmorLeatherChest", "ArmorBronzeChest", "ArmorIronChest", "HelmetBronze", "ArmorRagsChest" };

        private static readonly Source OutageSource = new Source("volund.test", "items");

        private const string ForeignThrow = "volund.items.foreign-throw";
        private const string Chest = "piece_chest_wood", Sword = "SwordBronze", Wood = "Wood";
        private const int WoodCount = 5;
        private static Inventory s_throwAt;
        private static bool s_throwNext;
        private static int s_throwRuns, s_throws;

        private const string BatchRoom = "volund.items.batch-room", GroundMerge = "volund.items.ground-merge",
            StandSplit = "volund.items.stand-split", PatchedSearch = "volund.items.patched-search",
            StaleChest = "volund.items.stale-chest", RecordEvents = "volund.items.record-events";
        private const string Filler = "Club", Coal = "Coal", ItemStandPrefab = "itemstandh", ArmorStandPrefab = "ArmorStand", Armour = "ArmorBronzeChest";
        private const int FreeCells = 5, StackCells = 2, LastPart = 4;
        private const float MergeReach = 6f;
        private const float StandWait = 5f, StandRest = .5f;
        private const float ReadWait = 3f, OpenWait = 2.5f;
        private static int s_searchRuns;

        private static Humanoid s_owner;
        private static ItemDrop.ItemData s_item;
        private static Player.MinorActionData s_action;
        private static readonly List<bool> s_answers = new List<bool>();

        public override string Name => "items";

        public override void Register(Registrar r)
        {
            r.WithTestOutages(CompletionOutage, CompletionOutageBody, 90f);
            r.HostOnly(CompletionOutage, "puts the local equip-completion service into a test outage");
            r.Scenario(ForeignThrow, ForeignThrowBody, 130f);
            r.HostOnly(ForeignThrow, "makes the local game's inventory notice throw for a local chest");
            r.Scenario(BatchRoom, BatchRoomBody, 60f);
            r.HostOnly(BatchRoom, "fills a chest this machine owns");
            r.Scenario(GroundMerge, GroundMergeBody, 60f);
            r.HostOnly(GroundMerge, "merges drops this machine owns");
            r.Scenario(StandSplit, StandSplitBody, 90f);
            r.HostOnly(StandSplit, "fills stands this machine owns from the local player's bag");
            r.Scenario(PatchedSearch, PatchedSearchBody, 60f);
            r.HostOnly(PatchedSearch, "patches the local game's search for a stack");
            r.Scenario(StaleChest, StaleChestBody, 60f);
            r.HostOnly(StaleChest, "writes newer contents into a chest this machine owns");
            r.Scenario(RecordEvents, RecordEventsBody, 60f);
            r.HostOnly(RecordEvents, "edits and wears an item in the local player's bag");
            r.FixturePrefab(Chest);
            r.FixturePrefab(ItemStandPrefab);
            r.FixturePrefab(ArmorStandPrefab);
        }

        private static void SeeEquip(Humanoid __instance, ItemDrop.ItemData item)
        {
            if (s_action == null || !ReferenceEquals(__instance, s_owner) || !ReferenceEquals(item, s_item)) return;
            s_answers.Add(Items.TakeEquipCompletion(__instance, item, s_action));
        }

        private static string TimedEquipPrefab(TestContext ctx, out float duration)
        {
            duration = 0f;
            foreach (string name in TimedEquipCandidates)
            {
                var drop = ZNetScene.instance ? ZNetScene.instance.GetPrefab(name)?.GetComponent<ItemDrop>() : null;
                if (drop == null)
                {
                    ctx.Log($"candidate {name}: not in the loaded game");
                    continue;
                }
                float read = drop.m_itemData.m_shared.m_equipDuration;
                ctx.Log($"candidate {name}: m_equipDuration {read.ToString("R", CultureInfo.InvariantCulture)} s");
                if (read <= 0f) continue;
                duration = read;
                return name;
            }
            return null;
        }

        private static bool QueueEquip(TestContext ctx, Player player, ItemDrop.ItemData item, string what)
        {
            player.GetActionProgress(out _, out _, out Player.MinorActionData before);
            if (before != null)
            {
                ctx.Fail($"fixture: {what}: the action queue is not empty before the equip");
                return false;
            }
            s_answers.Clear();
            player.UseItem(null, item, true);
            player.GetActionProgress(out _, out _, out Player.MinorActionData queued);
            if (queued == null || queued.m_type != Player.MinorActionData.ActionType.Equip || !ReferenceEquals(queued.m_item, item))
            {
                ctx.Fail($"fixture: {what}: UseItem queued no timed equip of the item");
                return false;
            }
            s_action = queued;
            return true;
        }

        private static IEnumerator CompletionOutageBody(TestContext ctx)
        {
            var player = ctx.Player;
            if (player == null) { ctx.Fail("fixture: no local player"); yield break; }
            if (!Api.IsUsable(ServiceNames.EquipCompletion))
            {
                ctx.Fail("fixture: equip-completion is not usable at the start");
                yield break;
            }
            string prefab = TimedEquipPrefab(ctx, out float duration);
            if (prefab == null)
            {
                ctx.Fail("fixture: no candidate prefab has an equip duration above 0: " + string.Join(", ", TimedEquipCandidates));
                yield break;
            }
            float wait = duration + CompletionMargin;
            ctx.Log($"chosen {prefab}: m_equipDuration {duration.ToString("R", CultureInfo.InvariantCulture)} s, " +
                $"each wait {wait.ToString("0.###", CultureInfo.InvariantCulture)} s");

            using (var scope = Scope.Open(ctx))
            {
                var harmony = new Harmony(ScenarioPlugin.Guid + ".items.equip-completion");
                scope.Undo("EquipItem prefix", () =>
                {
                    harmony.UnpatchSelf();
                    s_owner = null;
                    s_item = null;
                    s_action = null;
                    s_answers.Clear();
                });
                harmony.Patch(AccessTools.Method(typeof(Humanoid), nameof(Humanoid.EquipItem)),
                    prefix: new HarmonyMethod(typeof(ItemsScenarios), nameof(SeeEquip)));

                scope.Undo("the timed-equip item", () => ctx.RemoveItem(prefab));
                var item = ctx.GiveItem(prefab);
                if (item == null) yield break;
                s_owner = player;
                s_item = item;

                using (TestOutages.Inject(OutageSource, ServiceNames.EquipCompletion, OutageReason))
                {
                    ctx.Assert(!Api.IsUsable(ServiceNames.EquipCompletion), "equip-completion unusable during the outage");
                    if (!QueueEquip(ctx, player, item, "during the outage")) yield break;
                    bool equipped = false;
                    yield return Waits.Until(ctx, () => player.IsItemEquiped(item), wait, "the queued equip completes during the outage", ok => equipped = ok);
                    if (!equipped) yield break;
                    ctx.AssertEqual(s_answers.Count, 1, "the prefix saw the completing EquipItem once during the outage");
                    ctx.Assert(s_answers.Count == 1 && !s_answers[0], "TakeEquipCompletion answers false during the outage");
                    ctx.Assert(player.IsItemEquiped(item), "the item is equipped during the outage");
                }

                ctx.Assert(Api.IsUsable(ServiceNames.EquipCompletion), "equip-completion usable once the outage ends");
                s_action = null;
                player.UseItem(null, item, true);
                bool unequipped = false;
                yield return Waits.Until(ctx, () => !player.IsItemEquiped(item), wait, "the queued unequip completes", ok => unequipped = ok);
                if (!unequipped) yield break;

                if (!QueueEquip(ctx, player, item, "after the outage")) yield break;
                bool again = false;
                yield return Waits.Until(ctx, () => player.IsItemEquiped(item), wait, "the queued equip completes after the outage", ok => again = ok);
                if (!again) yield break;
                ctx.AssertEqual(s_answers.Count, 1, "the prefix saw the completing EquipItem once after the outage");
                ctx.Assert(s_answers.Count == 1 && s_answers[0], "TakeEquipCompletion answers true for the completing equip after the outage");
            }
        }

        private static void ThrowInNotice(Inventory __instance)
        {
            if (!ReferenceEquals(__instance, s_throwAt)) return;
            s_throwRuns++;
            if (!s_throwNext) return;
            s_throwNext = false;
            s_throws++;
            throw new InvalidOperationException("thrown by the scenario inside Inventory.Changed");
        }

        private static IEnumerator ForeignThrowBody(TestContext ctx)
        {
            if (!Api.IsUsable(ServiceNames.Items)) { ctx.Fail("fixture: items is not usable at the start"); yield break; }
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var piece = ctx.SpawnPrefab(Chest, ctx.PointNearHome(5f, 60f));
                if (piece == null) yield break;
                FixtureScenery.Track(ctx, piece, Chest);
                var chest = piece.GetComponent<Container>();
                var view = piece.GetComponent<ZNetView>();
                if (chest == null || view == null) { ctx.Fail($"fixture: {Chest} has no Container or no ZNetView"); yield break; }
                bool ready = false;
                yield return Waits.Until(ctx, () => view.IsValid() && chest.IsOwner() && chest.GetInventory() != null, 5f, "the chest is owned here", ok => ready = ok);
                if (!ready) yield break;
                var bag = chest.GetInventory();
                scope.Undo("the chest's contents", () => { if (chest) bag.RemoveAll(); });
                var sword = bag.AddItem(Sword, 1, 1, 0, 0L, "", false);
                var wood = bag.AddItem(Wood, WoodCount, 1, 0, 0L, "", false);
                if (sword == null || wood == null) { ctx.Fail($"fixture: the chest took no {Sword} or no {Wood}"); yield break; }

                int asked = 0;
                bool allow = true;
                ctx.AssertEqual(Items.Session.Register(new Source("volund.test", "items-foreign-throw"), 1, out var schema,
                    split: (_, _) => { asked++; return allow; }), ItemResult.Ok, "the item record registers");
                if (schema == null) yield break;
                scope.Undo("the item record", schema.Dispose);

                ItemRef Take(ItemDrop.ItemData item)
                {
                    var result = Items.Capture(schema, item, out var snapshot, chest);
                    ctx.Assert(snapshot != null && (result == ItemResult.Ok || result == ItemResult.Absent), $"{item.m_shared.m_name} is captured in the chest ({result})");
                    return snapshot;
                }
                (string Value, int Wood) Saved()
                {
                    byte[] bytes = view.GetZDO().GetByteArray(ZDOVars.s_items);
                    if (bytes == null) return (null, 0);
                    var copy = new Inventory("read back", null, bag.GetWidth(), bag.GetHeight());
                    copy.Load(new ZPackage(bytes));
                    var savedSword = copy.GetItemAt(sword.m_gridPos.x, sword.m_gridPos.y);
                    var savedWood = copy.GetItemAt(wood.m_gridPos.x, wood.m_gridPos.y);
                    string value = null;
                    if (savedSword != null) Items.Read(schema, savedSword, out value);
                    return (value, savedWood?.m_stack ?? 0);
                }

                ctx.AssertEqual(Items.Session.Commit(Guid.NewGuid(), Take(wood), "fuel"), ItemResult.Ok, "the wood takes a record");
                var harmony = new Harmony(ScenarioPlugin.Guid + ".items.foreign-throw");
                scope.Undo("the throwing patch", () => { harmony.UnpatchSelf(); s_throwAt = null; s_throwNext = false; });
                s_throwAt = bag;
                harmony.Patch(AccessTools.DeclaredMethod(typeof(Inventory), "Changed"),
                    prefix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(ItemsScenarios), nameof(ThrowInNotice))) { priority = Priority.Last });

                void Round(string what, bool throws)
                {
                    int count = wood.m_stack;
                    asked = s_throwRuns = s_throws = 0;
                    ctx.Assert(Saved().Value != what, what + ": the chest's saved bytes do not hold the edit before it is made");
                    var target = Take(sword);
                    s_throwNext = throws;
                    var result = Items.Session.Commit(Guid.NewGuid(), target, what);
                    ctx.Log($"{what}: the patch ran {s_throwRuns} time(s) in the edit's notice and threw {s_throws} time(s)");
                    ctx.AssertEqual(s_throwRuns, 1, what + ": the patch ran once in the edit's notice");
                    ctx.AssertEqual(s_throws, throws ? 1 : 0, what + ": the patch's throws");
                    ctx.AssertEqual(result, ItemResult.Ok, what + ": the edit's answer");
                    ctx.AssertEqual(Api.GetState(ServiceNames.Items), ServiceState.Available, what + ": items after the edit");
                    ctx.AssertEqual(Saved().Value, what, what + ": the chest's saved bytes hold the edit");

                    string next = what + "-next";
                    allow = false;
                    ctx.AssertEqual(Items.Session.Commit(Guid.NewGuid(), Take(sword), next, Take(wood), "fuel", 1), ItemResult.Refused, what + ": the rule refuses the next edit");
                    ctx.AssertEqual(asked, 1, what + ": the rule was asked");
                    ctx.AssertEqual(wood.m_stack, count, what + ": a refused edit takes no wood");
                    allow = true;
                    ctx.AssertEqual(Items.Session.Commit(Guid.NewGuid(), Take(sword), next, Take(wood), "fuel", 1), ItemResult.Ok, what + ": the rule allows the next edit");
                    ctx.AssertEqual(asked, 2, what + ": the rule was asked again");
                    ctx.AssertEqual(Saved(), (next, count - 1), what + ": the chest's saved bytes hold the next edit");
                    ctx.Log($"{what}: in all the patch ran {s_throwRuns} time(s) and threw {s_throws} time(s)");
                    ctx.AssertEqual(s_throwRuns, 2, what + ": the patch ran in both notices");
                    ctx.AssertEqual(s_throws, throws ? 1 : 0, what + ": no further throw");
                }

                Round("control", throws: false);
                ctx.AssertEqual(problems.Lines.Count, 0, "control: no Volund warning or error: " + string.Join(" / ", problems.Lines));
                if (ctx.Failed) yield break;
                Round("throw", throws: true);
                yield return ThrowWarnings.One(ctx, problems, "Inventory.Changed");
            }
        }

        private static IEnumerator OwnChest(TestContext ctx, Scope scope, float degrees, Action<Container> found)
        {
            var piece = ctx.SpawnPrefab(Chest, ctx.PointNearHome(5f, degrees));
            if (piece == null) yield break;
            FixtureScenery.Track(ctx, piece, Chest);
            var chest = piece.GetComponent<Container>();
            var view = piece.GetComponent<ZNetView>();
            if (chest == null || view == null) { ctx.Fail($"fixture: {Chest} has no Container or no ZNetView"); yield break; }
            bool ready = false;
            yield return Waits.Until(ctx, () => view.IsValid() && chest.IsOwner() && chest.GetInventory() != null, 5f, "the chest is owned here", ok => ready = ok);
            if (!ready) yield break;
            scope.Undo("the chest's contents", () => { if (chest) chest.GetInventory().RemoveAll(); });
            found(chest);
        }

        private static bool Record(TestContext ctx, ItemRecord schema, ItemDrop.ItemData item, string value, Container chest = null)
        {
            Items.Capture(schema, item, out var snapshot, chest);
            var result = snapshot == null ? ItemResult.Absent : Items.Session.Commit(Guid.NewGuid(), snapshot, value);
            if (result != ItemResult.Ok) ctx.Fail($"fixture: {item.m_shared.m_name} took no record ({result})");
            return result == ItemResult.Ok;
        }

        private static string Recorded(ItemRecord schema, ItemDrop.ItemData item)
        {
            Items.Read(schema, item, out string value);
            return value;
        }

        private static IEnumerator BatchRoomBody(TestContext ctx)
        {
            if (!Api.IsUsable(ServiceNames.Items)) { ctx.Fail("fixture: items is not usable at the start"); yield break; }
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                Container chest = null;
                yield return OwnChest(ctx, scope, 60f, c => chest = c);
                if (chest == null) yield break;
                var bag = chest.GetInventory();
                var prefab = ObjectDB.instance.GetItemPrefab(Sword);
                if (prefab == null || prefab.GetComponent<ItemDrop>().m_itemData.m_shared.m_maxStackSize != 1)
                { ctx.Fail($"fixture: {Sword} is missing or stacks"); yield break; }
                ctx.AssertEqual(Items.Session.Register(new Source("volund.test", "items-batch-room"), 1, out var schema), ItemResult.Ok, "the item record registers");
                if (schema == null) yield break;
                scope.Undo("the item record", schema.Dispose);

                foreach (bool recorded in new[] { false, true })
                {
                    string what = recorded ? "recorded" : "control";
                    bag.RemoveAll();
                    var copy = bag.AddItem(Sword, 1, 1, 0, 0L, "", false);
                    if (copy == null) { ctx.Fail($"fixture: the chest took no {Sword}"); yield break; }
                    if (recorded && !Record(ctx, schema, copy, "kept", chest)) yield break;
                    for (int i = bag.GetEmptySlots(); i > FreeCells; i--) bag.AddItem(Filler, 1, 1, 0, 0L, "", false);
                    if (bag.GetEmptySlots() != FreeCells) { ctx.Fail($"fixture: {what}: the chest has {bag.GetEmptySlots()} free cells"); yield break; }

                    ctx.AssertEqual(bag.CanAddItem(prefab, FreeCells), true, what + $": room for {FreeCells}");
                    ctx.AssertEqual(bag.CanAddItem(prefab, FreeCells + 1), false, what + $": room for {FreeCells + 1}");
                    ctx.Assert(bag.AddItem(Sword, FreeCells, 1, 0, 0L, "", false) != null, what + ": the batch is added");
                    ctx.AssertEqual(bag.CountItems(copy.m_shared.m_name), FreeCells + 1, what + ": every sword is in the chest");
                    ctx.AssertEqual(bag.GetEmptySlots(), 0, what + ": the free cells are used");
                    ctx.AssertEqual(Recorded(schema, copy), recorded ? "kept" : null, what + ": the first sword's record");
                }

                foreach (bool recorded in new[] { false, true })
                {
                    string what = recorded ? "stacks, recorded" : "stacks, control";
                    bag.RemoveAll();
                    var wood = ObjectDB.instance.GetItemPrefab(Wood);
                    int size = wood == null ? 0 : wood.GetComponent<ItemDrop>().m_itemData.m_shared.m_maxStackSize;
                    if (size <= WoodCount + LastPart) { ctx.Fail($"fixture: {Wood} is missing or its stack is too small"); yield break; }
                    var copy = bag.AddItem(Wood, WoodCount, 1, 0, 0L, "", false);
                    if (copy == null || recorded && !Record(ctx, schema, copy, "kept", chest)) { ctx.Fail($"fixture: {what}: the first {Wood}"); yield break; }
                    if (!recorded) copy.m_stack = size;
                    var partly = bag.AddItem(Wood, size - LastPart, 1, 0, 0L, "", false);
                    for (int i = bag.GetEmptySlots(); i > StackCells; i--) bag.AddItem(Filler, 1, 1, 0, 0L, "", false);
                    if (partly == null || bag.GetEmptySlots() != StackCells)
                    { ctx.Fail($"fixture: {what}: the chest has {bag.GetEmptySlots()} free cells"); yield break; }
                    int before = bag.CountItems(copy.m_shared.m_name), first = copy.m_stack, room = StackCells * size + LastPart;

                    ctx.AssertEqual(bag.CanAddItem(wood, room), true, what + $": room for {room}");
                    ctx.AssertEqual(bag.CanAddItem(wood, room + 1), false, what + $": room for {room + 1}");
                    var drops = Drops(copy.m_shared.m_name);
                    ctx.Assert(bag.AddItem(Wood, room, 1, 0, 0L, "", false) != null, what + ": the batch is added");
                    yield return ctx.WaitFrames(2);
                    var fallen = Drops(copy.m_shared.m_name).Except(drops).ToList();
                    foreach (var drop in fallen) UndoDrop(scope, drop);
                    ctx.AssertEqual(fallen.Count, 0, what + ": nothing lies on the ground");
                    ctx.AssertEqual(bag.CountItems(copy.m_shared.m_name), before + room, what + ": every unit is in the chest");
                    ctx.AssertEqual(bag.GetEmptySlots(), 0, what + ": the free cells are used");
                    ctx.AssertEqual((copy.m_stack, Recorded(schema, copy)), (first, recorded ? "kept" : null), what + ": the first stack");
                }
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static List<ItemDrop> Drops(string name) => UnityEngine.Object.FindObjectsByType<ItemDrop>(FindObjectsSortMode.None)
            .Where(d => d.m_itemData.m_shared.m_name == name).ToList();

        private static void UndoDrop(Scope scope, ItemDrop drop) => scope.Undo("a drop", () =>
        {
            var view = drop ? drop.GetComponent<ZNetView>() : null;
            if (view && view.IsValid() && view.IsOwner()) ZNetScene.instance.Destroy(drop.gameObject);
        });

        private static IEnumerator GroundMergeBody(TestContext ctx)
        {
            if (!Api.IsUsable(ServiceNames.Items)) { ctx.Fail("fixture: items is not usable at the start"); yield break; }
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                Container chest = null;
                yield return OwnChest(ctx, scope, 60f, c => chest = c);
                if (chest == null) yield break;
                var coal = chest.GetInventory().AddItem(Coal, 1, 1, 0, 0L, "", false);
                if (coal == null || !coal.m_shared.m_autoStack || coal.m_shared.m_maxStackSize < 2)
                { ctx.Fail($"fixture: the chest took no {Coal}, or its drops do not merge"); yield break; }
                var merge = AccessTools.DeclaredMethod(typeof(ItemDrop), "AutoStackItems");

                int asked = 0;
                bool allow = false;
                ctx.AssertEqual(Items.Session.Register(new Source("volund.test", "items-ground-merge"), 1, out var schema,
                    merge: (_, _) => { asked++; return allow; }), ItemResult.Ok, "the item record registers");
                if (schema == null) yield break;
                scope.Undo("the item record", schema.Dispose);

                IEnumerator Round(string what, string record, bool accepts, bool merges, int asks)
                {
                    ItemDrop Lay(float side)
                    {
                        var drop = ItemDrop.DropItem(coal, 1, ctx.PointNearHome(9f, 150f) + new Vector3(side, .3f, 0f), Quaternion.identity);
                        drop.m_autoPickup = false;
                        UndoDrop(scope, drop);
                        return drop;
                    }
                    var target = Lay(-.3f);
                    var source = Lay(.3f);
                    asked = 0;
                    allow = accepts;
                    yield return Waits.FixedSteps(2);
                    if (Drops(coal.m_shared.m_name).Any(d => d != target && d != source &&
                        Vector3.Distance(d.transform.position, target.transform.position) < MergeReach))
                    { ctx.Fail($"fixture: {what}: another {Coal} drop lies near"); yield break; }
                    merge.Invoke(target, null);
                    yield return ctx.WaitFrames(2);
                    ctx.AssertEqual(asked, asks, what + ": the rule's calls");
                    ctx.AssertEqual(target.m_itemData.m_stack, merges ? 2 : 1, what + ": the first drop's units");
                    ctx.AssertEqual(Recorded(schema, target.m_itemData), record, what + ": the first drop's record");
                    ctx.AssertEqual((bool)source, !merges, what + ": the second drop is still there");
                    if (source)
                    {
                        ctx.AssertEqual(source.m_itemData.m_stack, 1, what + ": the second drop's units");
                        ctx.AssertEqual(Recorded(schema, source.m_itemData), record, what + ": the second drop's record");
                        ZNetScene.instance.Destroy(source.gameObject);
                    }
                    ZNetScene.instance.Destroy(target.gameObject);
                    yield return ctx.WaitFrames(2);
                }

                yield return Round("control", null, accepts: false, merges: true, asks: 0);
                if (!Record(ctx, schema, coal, "equal", chest)) yield break;
                yield return Round("refused", "equal", accepts: false, merges: false, asks: 1);
                yield return Round("accepted", "equal", accepts: true, merges: true, asks: 1);
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator StandSplitBody(TestContext ctx)
        {
            var player = ctx.Player;
            if (player == null) { ctx.Fail("fixture: no local player"); yield break; }
            if (!Api.IsUsable(ServiceNames.Items)) { ctx.Fail("fixture: items is not usable at the start"); yield break; }
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var asked = new List<(string Value, int Units)>();
                bool allow = false;
                ctx.AssertEqual(Items.Session.Register(new Source("volund.test", "items-stand-split"), 1, out var schema,
                    split: (value, units) => { asked.Add((value, units)); return allow; }), ItemResult.Ok, "the item record registers");
                if (schema == null) yield break;
                scope.Undo("the item record", schema.Dispose);

                IEnumerator Rounds(string kind, string prefab, MonoBehaviour stand, Func<ItemDrop.ItemData, bool> use, Func<bool> holds,
                    Func<string> held, Action clear)
                {
                    var queue = AccessTools.DeclaredField(stand.GetType(), "m_queuedItem");
                    scope.Undo(kind + "'s item in the bag", () => ctx.RemoveItem(prefab));
                    var item = ctx.GiveItem(prefab);
                    if (item == null || !Record(ctx, schema, item, "kept")) yield break;
                    item.m_stack = 2;

                    IEnumerator Attach(string what, bool accepts, int asks, bool taken, int left)
                    {
                        what = kind + ", " + what;
                        asked.Clear();
                        allow = accepts;
                        ctx.Assert(use(item), what + ": the stand answers the player");
                        ctx.Assert(ReferenceEquals(queue.GetValue(stand), item), what + ": the item is queued");
                        yield return Waits.Until(ctx, () => !stand.IsInvoking("UpdateAttach"), StandWait, what + ": the game's repeating call has stopped");
                        yield return ctx.WaitRealtime(StandRest);
                        ctx.AssertEqual(asked.Count, asks, what + ": the rule's calls");
                        ctx.Assert(asked.TrueForAll(a => a == ("kept", 1)), what + ": the rule was asked for one unit of the record");
                        ctx.Assert(queue.GetValue(stand) == null, what + ": nothing is queued");
                        ctx.AssertEqual(holds(), taken, what + ": the stand holds the item");
                        if (taken) ctx.AssertEqual(held(), "kept", what + ": the stand's record");
                        ctx.AssertEqual(player.GetInventory().ContainsItem(item), left > 0, what + ": the item is in the bag");
                        if (left > 0) ctx.AssertEqual((item.m_stack, Recorded(schema, item)), (left, "kept"), what + ": the bag's units and record");
                    }

                    yield return Attach("refused", accepts: false, asks: 1, taken: false, left: 2);
                    if (ctx.Failed) yield break;
                    yield return Attach("accepted", accepts: true, asks: 1, taken: true, left: 1);
                    clear();
                    yield return Waits.Until(ctx, () => !holds(), StandWait, kind + ": the stand is empty again");
                    if (ctx.Failed) yield break;
                    yield return Attach("last unit", accepts: false, asks: 0, taken: true, left: 0);
                }

                ItemDrop.ItemData Template(string prefab) => ObjectDB.instance.GetItemPrefab(prefab).GetComponent<ItemDrop>().m_itemData;

                var piece = ctx.SpawnPrefab(ItemStandPrefab, ctx.PointNearHome(4f, 60f));
                if (piece == null) yield break;
                FixtureScenery.Track(ctx, piece, ItemStandPrefab);
                var stand = piece.GetComponentInChildren<ItemStand>();
                if (stand == null) { ctx.Fail($"fixture: {ItemStandPrefab} has no ItemStand"); yield break; }
                yield return Rounds("item stand", Sword, stand, item => stand.UseItem(player, item), stand.HaveAttachment,
                    () => { Items.Read(schema, stand, Template(Sword), out string value); return value; }, stand.DestroyAttachment);
                if (ctx.Failed) yield break;

                piece = ctx.SpawnPrefab(ArmorStandPrefab, ctx.PointNearHome(4f, 120f));
                if (piece == null) yield break;
                FixtureScenery.Track(ctx, piece, ArmorStandPrefab);
                var armor = piece.GetComponentInChildren<ArmorStand>();
                int slot = armor == null ? -1 : armor.m_slots.FindIndex(s => s.m_switch &&
                    (s.m_supportedTypes.Count == 0 || s.m_supportedTypes.Contains(ItemDrop.ItemData.ItemType.Chest)));
                if (slot < 0) { ctx.Fail($"fixture: {ArmorStandPrefab} has no slot for chest armour"); yield break; }
                yield return Rounds("armor stand", Armour, armor, item => armor.m_slots[slot].m_switch.UseItem(player, item), () => armor.HaveAttachment(slot),
                    () => { Items.Read(schema, armor, slot, Template(Armour), out string value); return value; }, () => armor.DestroyAttachment(slot));
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static void SeeSearch() => s_searchRuns++;

        private static IEnumerator PatchedSearchBody(TestContext ctx)
        {
            if (!Api.IsUsable(ServiceNames.Items)) { ctx.Fail("fixture: items is not usable at the start"); yield break; }
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                Container chest = null;
                yield return OwnChest(ctx, scope, 60f, c => chest = c);
                if (chest == null) yield break;
                var bag = chest.GetInventory();
                ctx.AssertEqual(Items.Session.Register(new Source("volund.test", "items-patched-search"), 1, out var schema), ItemResult.Ok, "the item record registers");
                if (schema == null) yield break;
                scope.Undo("the item record", schema.Dispose);

                var harmony = new Harmony(ScenarioPlugin.Guid + ".items.patched-search");
                scope.Undo("the search's patch", harmony.UnpatchSelf);
                foreach (bool patched in new[] { false, true })
                {
                    string what = patched ? "patched" : "control";
                    if (patched) harmony.Patch(AccessTools.DeclaredMethod(typeof(Inventory), "FindFreeStackItem"),
                        postfix: new HarmonyMethod(typeof(ItemsScenarios), nameof(SeeSearch)));
                    bag.RemoveAll();
                    var recorded = bag.AddItem(Wood, WoodCount, 1, 0, 0L, "", false);
                    if (recorded == null || !Record(ctx, schema, recorded, "kept", chest)) { ctx.Fail($"fixture: {what}: no recorded {Wood}"); yield break; }
                    var plain = bag.AddItem(Wood, WoodCount, 1, 0, 0L, "", false);
                    var order = bag.GetAllItems();
                    if (order.Count != 2 || !ReferenceEquals(order[0], recorded) || !ReferenceEquals(order[1], plain))
                    { ctx.Fail($"fixture: {what}: the chest does not hold the recorded stack first and a plain one second"); yield break; }

                    s_searchRuns = 0;
                    ctx.Assert(bag.AddItem(Wood, 1, 1, 0, 0L, "", false) != null, what + ": the plain unit is added");
                    ctx.AssertEqual(s_searchRuns > 0, patched, what + ": the row's patch ran");
                    ctx.AssertEqual(bag.NrOfItems(), 2, what + ": no new cell is taken");
                    ctx.AssertEqual(plain.m_stack, WoodCount + 1, what + ": the plain stack's units");
                    ctx.AssertEqual((recorded.m_stack, Recorded(schema, recorded)), (WoodCount, "kept"), what + ": the recorded stack");
                }
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator StaleChestBody(TestContext ctx)
        {
            if (!Api.IsUsable(ServiceNames.Items)) { ctx.Fail("fixture: items is not usable at the start"); yield break; }
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                Container chest = null, other = null;
                yield return OwnChest(ctx, scope, 60f, c => chest = c);
                if (chest == null) yield break;
                yield return OwnChest(ctx, scope, 120f, c => other = c);
                if (other == null) yield break;
                var bag = chest.GetInventory();
                var record = chest.GetComponent<ZNetView>().GetZDO();
                ctx.AssertEqual(Items.Session.Register(new Source("volund.test", "items-stale-chest"), 1, out var schema), ItemResult.Ok, "the item record registers");
                if (schema == null) yield break;
                scope.Undo("the item record", schema.Dispose);
                scope.Undo("the chest's use", () =>
                {
                    if (!chest) return;
                    chest.SetInUse(false);
                    record.Set(ZDOVars.s_inUse, 0);
                });

                const string kept = "kept";
                bool Fill(Container into, string filler)
                {
                    var item = into.GetInventory().AddItem(Sword, 1, 1, 0, 0L, "", false);
                    if (item == null || into.GetInventory().AddItem(filler, 1, 1, 0, 0L, "", false) == null)
                    { ctx.Fail($"fixture: a chest took no {Sword} or no {filler}"); return false; }
                    return Record(ctx, schema, item, kept, into);
                }
                byte[] Bytes(Container of) => of.GetComponent<ZNetView>().GetZDO().GetByteArray(ZDOVars.s_items);
                List<string> Held(Inventory of) => of.GetAllItems()
                    .Select(i => $"{i.m_shared.m_name} x{i.m_stack} at {i.m_gridPos.x},{i.m_gridPos.y} [{Recorded(schema, i)}]").OrderBy(line => line, StringComparer.Ordinal).ToList();
                List<string> Stored(byte[] bytes)
                {
                    var copy = new Inventory("read back", null, bag.GetWidth(), bag.GetHeight());
                    copy.Load(new ZPackage(bytes));
                    return Held(copy);
                }
                ItemRef Take(string what)
                {
                    Items.Capture(schema, bag.GetAllItems().First(i => Recorded(schema, i) != null), out var snapshot, chest);
                    ctx.Assert(snapshot != null, what + " is captured");
                    return snapshot;
                }

                if (!Fill(chest, Filler) || !Fill(other, Coal)) yield break;
                byte[] first = (byte[])Bytes(chest).Clone(), second = (byte[])Bytes(other).Clone();

                IEnumerator Round(string what, byte[] newer, bool open)
                {
                    var expected = Stored(newer);
                    ctx.AssertEqual(Held(bag).Intersect(expected).Count(), 1, what + ": only the stack without a record differs");
                    void Refused(string when, ItemRef snapshot)
                    {
                        ctx.AssertEqual(Items.Session.Commit(Guid.NewGuid(), snapshot, "refused"), ItemResult.Stale, $"{what}: {when}");
                        ctx.Assert(StructuralComparisons.StructuralEqualityComparer.Equals(Bytes(chest), newer), $"{what}: {when}: the stored contents are still the newer ones");
                    }
                    if (open)
                    {
                        chest.SetInUse(true);
                        ctx.Assert(chest.IsInUse(), what + ": the chest is open");
                    }
                    var early = Take(what + ": the item before the write");
                    record.Set(ZDOVars.s_items, (byte[])newer.Clone());
                    Refused("a commit in the same frame", early);
                    Refused("a new capture in the same frame", Take(what + ": the item after the write"));
                    if (open)
                    {
                        yield return ctx.WaitRealtime(OpenWait);
                        Refused("a new capture while the chest is still open", Take(what + ": the item in the open chest"));
                        chest.SetInUse(false);
                    }
                    bool read = false;
                    yield return Waits.Until(ctx, () => Held(bag).SequenceEqual(expected), ReadWait, what + ": the game has read the newer contents", ok => read = ok);
                    if (!read) yield break;
                    var fresh = Take(what + ": the item the game has read");
                    ctx.AssertEqual(Items.Session.Commit(Guid.NewGuid(), fresh, what), ItemResult.Ok, what + ": a commit after the read");
                    var edited = expected.Select(line => line.Replace($"[{fresh.Value}]", $"[{what}]"));
                    ctx.AssertEqual(string.Join("; ", Stored(Bytes(chest))), string.Join("; ", edited), what + ": the stored contents after the commit");
                    ctx.AssertEqual(Items.Session.Commit(Guid.NewGuid(), Take(what + ": the edited item"), kept), ItemResult.Ok, what + ": the record is put back");
                }

                uint revision = record.DataRevision;
                record.Set(ZDOVars.s_inUse, 1);
                ctx.Assert(record.DataRevision != revision, "control: the record's revision has moved");
                ctx.AssertEqual(Items.Session.Commit(Guid.NewGuid(), Take("control: the item"), kept), ItemResult.Ok, "control: a commit after another change of the record");
                record.Set(ZDOVars.s_inUse, 0);

                yield return Round("closed", second, open: false);
                if (ctx.Failed) yield break;
                yield return Round("open", first, open: true);
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator RecordEventsBody(TestContext ctx)
        {
            var player = ctx.Player;
            if (player == null) { ctx.Fail("fixture: no local player"); yield break; }
            if (!Api.IsUsable(ServiceNames.Items)) { ctx.Fail("fixture: items is not usable at the start"); yield break; }
            var bag = player.GetInventory();
            if (bag.GetAllItems().Any(i => i.m_dropPrefab && i.m_dropPrefab.name == Armour)) { ctx.Fail($"fixture: the player already has {Armour}"); yield break; }
            var worn = bag.GetEquippedItems().ToList();
            int items = bag.NrOfItems();
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var heard = new[] { new List<string>(), new List<string>() };
                var schemas = new ItemRecord[2];
                for (int i = 0; i < schemas.Length; i++)
                {
                    var events = heard[i];
                    ctx.AssertEqual(Items.Session.Register(new Source("volund.test", "items-record-events-" + i), 1, out schemas[i],
                        events: e => events.Add($"{e.Kind} {e.Value} {e.Slot}")), ItemResult.Ok, "an item record registers");
                    if (schemas[i] == null) yield break;
                    scope.Undo("an item record", schemas[i].Dispose);
                }

                ItemDrop.ItemData item = null;
                scope.Undo("the player's gear", () =>
                {
                    if (item != null) player.UnequipItem(item, false);
                    ctx.RemoveItem(Armour);
                    foreach (var piece in worn) if (!player.IsItemEquiped(piece)) player.EquipItem(piece, false);
                });
                item = ctx.GiveItem(Armour);
                if (item == null) yield break;
                string cell = item.m_gridPos.x + "," + item.m_gridPos.y;

                IEnumerator Hear(string what, string[] first, string[] second)
                {
                    yield return ctx.WaitFrames(3);
                    ctx.AssertEqual(string.Join("; ", heard[0]), string.Join("; ", first), what + ": the first source's events");
                    ctx.AssertEqual(string.Join("; ", heard[1]), string.Join("; ", second), what + ": the second source's events");
                    foreach (var events in heard) events.Clear();
                }
                ItemResult Edit(string value, bool equipped)
                {
                    Items.Capture(schemas[0], item, out var snapshot);
                    if (snapshot == null) return ItemResult.Absent;
                    return equipped ? new EquipmentEdit(new[] { snapshot }, new[] { value }).Commit() : Items.Session.Commit(Guid.NewGuid(), snapshot, value);
                }
                var none = Array.Empty<string>();

                if (!Record(ctx, schemas[0], item, "one") || !Record(ctx, schemas[1], item, "other")) yield break;
                yield return Hear("both records added", new[] { "Entered one " + cell }, new[] { "Entered other " + cell });
                ctx.AssertEqual(Edit(null, false), ItemResult.Ok, "the first record is removed");
                yield return Hear("removed", new[] { "Left one " + cell }, none);
                ctx.AssertEqual(Edit("two", false), ItemResult.Ok, "the first record is added again");
                yield return Hear("added again", new[] { "Entered two " + cell }, none);
                if (ctx.Failed) yield break;

                yield return Waits.Until(ctx, () => !player.InAttack() && !player.InDodge(), 5f, "the player can put the item on");
                ctx.Assert(player.EquipItem(item, false), "the item is put on");
                yield return Hear("put on", new[] { "Equipped two chest" }, new[] { "Equipped other chest" });
                ctx.AssertEqual(Edit(null, true), ItemResult.Ok, "the worn item's first record is removed");
                yield return Hear("worn, removed", new[] { "Left two " + cell, "Unequipped two chest" }, none);
                ctx.AssertEqual(Edit("three", true), ItemResult.Ok, "the worn item's first record is added again");
                yield return Hear("worn, added again", new[] { "Entered three " + cell, "Equipped three chest" }, none);
                ctx.Assert(player.IsItemEquiped(item), "the item is still worn");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
            ctx.Assert(bag.NrOfItems() == items && new HashSet<ItemDrop.ItemData>(worn).SetEquals(bag.GetEquippedItems()), "the player's gear is as it was");
        }
    }
}
