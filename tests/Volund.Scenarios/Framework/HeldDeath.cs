using System.Collections.Generic;
using System.Linq;
using Bench.Harness;
using HarmonyLib;
using UnityEngine;
using ValheimGame = global::Game;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// The local player's death with its respawn held, held the way holds.payer-death holds it (BodyHoldScenarios). A death
    /// leaves the dead character, with the player's ID, for 10 s (Player.cs:3448); Game._RequestRespawn then destroys it and
    /// clears the connection's character (Game.cs:623-634), so the server reads player ID 0 for this connection. While the
    /// respawn is held, a prefix on Game.FindSpawnPoint finds no spawn point (Game.UpdateRespawn, Game.cs:728-733), so the 0
    /// lasts until <see cref="Release"/>. FindSpawnPoint is also what moves the reference position to the spawn point
    /// (Game.cs:533-595), so while the respawn is held it stays where the player died.
    /// </summary>
    /// <remarks>
    /// <see cref="Open"/> registers on the scope, undone on every path: the hold and its patch; the ragdolls and tombstones
    /// that appeared after it (owned ones); the death's map pin; and the skills the death took, restored on the character
    /// present then (none while the respawn is still held). <see cref="Kill"/> clears the inventory first, so the death
    /// leaves no tombstone holding items.
    /// </remarks>
    public sealed class HeldDeath
    {
        private static bool s_held;

        // Prefix on Game.FindSpawnPoint: no spawn point while a row holds the respawn screen (Game.cs:728-733).
        private static bool HoldSpawnPoint(ref bool __result)
        {
            if (!s_held) return true;
            __result = false;
            return false;
        }

        private Vector3? deathPoint;

        private HeldDeath(Player player) => Character = player;

        /// <summary>The character that dies.</summary>
        public Player Character { get; }

        /// <summary>
        /// Holds the respawn and registers the clean-up of the death to come; nothing dies yet. Null after a failure when
        /// there is no local player.
        /// </summary>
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

        /// <summary>
        /// Clears the inventory and lands one lethal hit with no attacker through Character.Damage (Character.cs:2244-2250),
        /// which this client applies to its own character.
        /// </summary>
        public void Kill(TestContext ctx)
        {
            ctx.ClearInventory();
            deathPoint = Character.transform.position;
            Hits.Land(Character, Hits.Melee(null, Character, new HitData.DamageTypes { m_blunt = 100000f }));
        }

        /// <summary>Lets the respawn through; the patch stays until the scope closes.</summary>
        public void Release() => s_held = false;
    }
}
