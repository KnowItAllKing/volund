using System.Collections.Generic;
using System.Linq;
using Bench.Harness;
using HarmonyLib;
using UnityEngine;
using ValheimGame = global::Game;

namespace Volund.Scenarios.Framework
{
    public sealed class HeldDeath
    {
        private static bool s_held;

        private static bool HoldSpawnPoint(ref bool __result)
        {
            if (!s_held) return true;
            __result = false;
            return false;
        }

        private Vector3? deathPoint;

        private HeldDeath(Player player) => Character = player;

        public Player Character { get; }

        public static HeldDeath Open(TestContext ctx, Scope scope, string label)
        {
            var player = Player.m_localPlayer;
            if (!player)
            {
                ctx.Fail("no local player to die");
                return null;
            }
            var death = new HeldDeath(player);
            var ragdollsBefore = new HashSet<Ragdoll>(Object.FindObjectsByType<Ragdoll>(FindObjectsSortMode.None));
            var tombsBefore = new HashSet<TombStone>(Object.FindObjectsByType<TombStone>(FindObjectsSortMode.None));
            var savedSkills = player.GetSkills().GetSkillList().Select(k => (k.m_info.m_skill, k.m_level, k.m_accumulator)).ToList();
            scope.Undo("restore skills, death pin, ragdoll and tombstones after the held death", () =>
            {
                foreach (var r in Object.FindObjectsByType<Ragdoll>(FindObjectsSortMode.None))
                {
                    var rv = r ? r.GetComponent<ZNetView>() : null;
                    if (r && !ragdollsBefore.Contains(r) && rv && rv.IsValid() && rv.IsOwner()) ZNetScene.instance.Destroy(r.gameObject);
                }
                foreach (var t in Object.FindObjectsByType<TombStone>(FindObjectsSortMode.None))
                {
                    var tv = t ? t.GetComponent<ZNetView>() : null;
                    if (t && !tombsBefore.Contains(t) && tv && tv.IsValid() && tv.IsOwner()) ZNetScene.instance.Destroy(t.gameObject);
                }
                if (Minimap.instance && death.deathPoint.HasValue) Minimap.instance.RemovePin(death.deathPoint.Value, 1f);
                var now = Player.m_localPlayer;
                if (now == null) return;
                foreach (var k in now.GetSkills().GetSkillList())
                {
                    var old = savedSkills.FirstOrDefault(x => x.m_skill == k.m_info.m_skill);
                    if (old.m_skill == k.m_info.m_skill) { k.m_level = old.m_level; k.m_accumulator = old.m_accumulator; }
                }
            });
            var harmony = new Harmony(ScenarioPlugin.Guid + ".held-death." + label);
            scope.Undo("release the respawn screen", () =>
            {
                s_held = false;
                harmony.UnpatchSelf();
            });
            s_held = true;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ValheimGame), "FindSpawnPoint"),
                prefix: new HarmonyMethod(typeof(HeldDeath), nameof(HoldSpawnPoint)));
            return death;
        }

        public void Kill(TestContext ctx)
        {
            ctx.ClearInventory();
            deathPoint = Character.transform.position;
            Hits.Land(Character, Hits.Melee(null, Character, new HitData.DamageTypes { m_blunt = 100000f }));
        }

        public void Release() => s_held = false;
    }
}
