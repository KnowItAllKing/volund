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

        private static Humanoid s_owner;
        private static ItemDrop.ItemData s_item;
        private static Player.MinorActionData s_action;
        private static readonly List<bool> s_answers = new List<bool>();

        public override string Name => "items";

        public override void Register(Registrar r)
        {
            r.WithTestOutages(CompletionOutage, CompletionOutageBody, 90f);
            r.HostOnly(CompletionOutage, "puts the local equip-completion service into a test outage");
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
    }
}
