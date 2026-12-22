using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Bench.Harness;
using HarmonyLib;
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

        private static Humanoid s_owner;
        private static ItemDrop.ItemData s_item;
        private static Player.MinorActionData s_action;
        private static readonly List<bool> s_answers = new List<bool>();

        public override string Name => "items";

        public override void Register(Registrar r)
        {
            r.WithTestOutages(CompletionOutage, CompletionOutageBody, 90f);
            r.HostOnly(CompletionOutage, "puts the local equip-completion service into a test outage");
            r.Scenario(ForeignThrow, ForeignThrowBody, 60f);
            r.HostOnly(ForeignThrow, "makes the local game's inventory notice throw for a local chest");
            r.FixturePrefab(Chest);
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
                ctx.Assert(problems.Lines.Count == 1 && problems.Lines[0].StartsWith("Warning") &&
                    problems.Lines[0].Contains("Inventory.Changed threw InvalidOperationException") && problems.Lines[0].Contains("the service stays on"),
                    "exactly one Volund warning, of the one throw, and no error: " + string.Join(" / ", problems.Lines));
            }
        }
    }
}
