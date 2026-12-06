using System;
using HarmonyLib;
using UnityEngine;
using Volund.Control;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund
{
    /// <summary>
    /// Scenario-driven movement input: replaces the local player's movement direction (world space, length 0..1) after
    /// the game reads the physical controls, as if the keys were held. For automated tests only; a mod's gameplay must
    /// not use it. When several sources set a direction the best-ranked one applies.
    /// </summary>
    public static class TestInput
    {
        /// <summary>Sets (or with null clears) <paramref name="source"/>'s movement direction. The direction is stored even
        /// when the service is unusable; the call then returns false. Also false for an invalid source. Setting again with the
        /// same GUID and name keeps the first priority; clear it and set it again to change priority.</summary>
        public static bool SetMoveDirection(Source source, Vector3? direction) => Game.TestInputDriver.Set(source, direction);

        /// <summary>The direction <paramref name="source"/> set, or null.</summary>
        public static Vector3? GetMoveDirection(Source source) => Game.TestInputDriver.Get(source);
    }
}

namespace Volund.Game
{
    internal static class TestInputDriver
    {
        private sealed class Slot
        {
            internal Vector3 Direction;
        }

        private static readonly GameStaticField<Player> s_localPlayer = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private static readonly GameField<Character, Vector3> s_moveDir = Bind.Field<Character, Vector3>(MotionDependencies.MoveDir);
        private static readonly RankedSet<Slot> s_slots = new RankedSet<Slot>();
        private static volatile bool s_usable;
        private static bool s_installed;

        internal static void Install(bool headless)
        {
            ServiceStates.Changed += s =>
            {
                if (s.Service == ServiceNames.TestInput) s_usable = s.IsUsable;
            };
            s_usable = Api.IsUsable(ServiceNames.TestInput);
            if (headless || !s_usable) return;
            s_installed = Hooks.Postfix(ServiceCatalog.TestInput, TestInputDependencies.SetControls,
                AccessTools.Method(typeof(TestInputDriver), nameof(SetControlsPostfix))) != null;
        }

        internal static bool Set(Source source, Vector3? direction)
        {
            if (!source.IsValid) return false;
            RankedSet<Slot>.Entry[] slots = s_slots.Snapshot;
            for (int i = 0; i < slots.Length; i++)
            {
                if (!slots[i].Source.SameKey(source)) continue;
                if (direction.HasValue) slots[i].Value.Direction = direction.Value;
                else s_slots.Remove(slots[i].Value);
                return s_usable && s_installed;
            }
            if (!direction.HasValue) return s_usable && s_installed;
            s_slots.Add(source, new Slot { Direction = direction.Value });
            return s_usable && s_installed;
        }

        internal static Vector3? Get(Source source)
        {
            foreach (RankedSet<Slot>.Entry e in s_slots.Snapshot)
                if (e.Source.SameKey(source)) return e.Value.Direction;
            return null;
        }

        private static void SetControlsPostfix(Player __instance)
        {
            RankedSet<Slot>.Entry[] slots = s_slots.Snapshot;
            if (slots.Length == 0 || !s_usable) return;
            try
            {
                if (!MotionDriver.Writable(__instance)) return;
                s_moveDir.Set(__instance, slots[0].Value.Direction);
            }
            catch (Exception e)
            {
                s_usable = false;
                ServiceStates.Fault(ServiceNames.TestInput, "replacing the movement input", e);
            }
        }
    }
}
