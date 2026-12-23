using System;
using HarmonyLib;
using UnityEngine;
using Volund.Control;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund
{
    /// <summary>
    /// Reach factors on the local player's melee swings, per kind of weapon (service <see cref="ServiceNames.MeleeReach"/>).
    /// A handle multiplies the range of each horizontal or vertical swing the local player starts with an item of the held
    /// kind. The kind is the item's prefab, <c>ItemData.m_dropPrefab</c>, so a factor covers every copy of that weapon at
    /// any quality, variant or world level; a weapon without a prefab, the bare fists, is told apart by its <c>m_shared</c>
    /// data. The item and its shared data are never written. Hold one handle for each kind: several handles on one kind,
    /// also when taken on different copies, multiply together. The product is clamped to [0, 4] and is finite for every
    /// accepted set. A change applies from the next swing: a swing already started keeps its range. Area attacks and
    /// projectile spawn points keep the native range; on a melee swing the hit, a spawned piece's placement, the harvest
    /// point and the snow-shovel point all move with the factor. A later postfix on <c>Attack.Start</c> that sets the range
    /// replaces the factor.
    /// </summary>
    public static class MeleeReach
    {
        /// <summary>
        /// Holds <paramref name="factor"/> on swings of <paramref name="weapon"/>'s kind by the local player, whichever copy
        /// of the weapon the player swings. Null when the service is not usable or shut down, the player is not the local
        /// player, the weapon or its shared data is null, the source is invalid, the factor is not finite and non-negative,
        /// or the call comes from inside a Volund callback.
        /// </summary>
        public static ReachHandle Hold(Player player, ItemDrop.ItemData weapon, Source source, float factor) =>
            Game.MeleeReachDriver.Hold(player, weapon, source, factor);

        /// <summary>The factor applied to <paramref name="player"/>'s next swing of <paramref name="weapon"/>'s kind (1 with
        /// none). Every copy of a weapon reads the same.</summary>
        public static float Factor(Player player, ItemDrop.ItemData weapon) => Game.MeleeReachDriver.Product(player, weapon);
    }

    /// <summary>A held reach factor. Dispose it on every path that ends the effect; check <see cref="IsActive"/>.</summary>
    public sealed class ReachHandle : IDisposable
    {
        internal readonly SpeedFactors.Entry Entry;
        internal ReachHandle(SpeedFactors.Entry entry) { Entry = entry; }

        /// <summary>False once disposed or ended by Volund (<see cref="EndReason"/>).</summary>
        public bool IsActive => !Entry.Ended.HasValue;

        /// <summary>Why it ended, or null while held.</summary>
        public HoldEnd? EndReason => Entry.Ended;

        /// <summary>The held factor, applied from the next swing. Setting an invalid value (not finite, negative) or setting
        /// it after the end is ignored.</summary>
        public float Factor
        {
            get => Entry.Factor;
            set => Game.MeleeReachDriver.Set(this, value);
        }

        /// <summary>Ends the factor. Safe to call twice.</summary>
        public void Dispose() => Game.MeleeReachDriver.End(this);
    }
}

namespace Volund.Game
{
    internal static class MeleeReachDriver
    {
        private static readonly GameStaticField<Player> s_local = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private static readonly GameField<ItemDrop.ItemData, GameObject> s_prefab =
            Bind.Field<ItemDrop.ItemData, GameObject>(ItemDependencies.Prefab);
        private static readonly GameField<ItemDrop.ItemData, ItemDrop.ItemData.SharedData> s_shared =
            Bind.Field<ItemDrop.ItemData, ItemDrop.ItemData.SharedData>(ItemDependencies.Shared);
        private static readonly GameField<Attack, float> s_range = Bind.Field<Attack, float>(PlayerDependencies.AttackRange);
        private static readonly GameField<Attack, Attack.AttackType> s_type = Bind.Field<Attack, Attack.AttackType>(PlayerDependencies.AttackType);

        private static readonly SpeedFactors s_reaches = new SpeedFactors();
        private static volatile bool s_usable;
        private static bool s_hooked, s_closed;

        private static bool On => s_usable && s_hooked && !s_closed;

        internal static void Install(bool headless)
        {
            s_closed = s_hooked = false;
            ServiceStates.Changed -= OnStatus;
            ServiceStates.Changed += OnStatus;
            s_usable = Api.IsUsable(ServiceNames.MeleeReach);
            if (headless || !s_usable) return;
            try
            {
                s_hooked = Hooks.Postfix(ServiceCatalog.MeleeReach, PlayerDependencies.AttackStart,
                    AccessTools.Method(typeof(MeleeReachDriver), nameof(StartPostfix)), Priority.Last) != null;
            }
            catch (Exception e)
            {
                Fault("installing the melee reach hook", e);
            }
        }

        private static void OnStatus(ServiceStatus s)
        {
            if (s.Service != ServiceNames.MeleeReach) return;
            if (!s.IsUsable) s_reaches.EndAll(HoldEnd.ServiceFault);
            s_usable = s.IsUsable;
        }

        private static void Fault(string what, Exception e)
        {
            s_usable = false;
            s_reaches.EndAll(HoldEnd.ServiceFault);
            ServiceStates.Fault(ServiceNames.MeleeReach, what, e);
        }

        private static bool IsLocal(Player p) => p && ReferenceEquals(p, s_local.Get());

        private static object Kind(ItemDrop.ItemData weapon)
        {
            var prefab = s_prefab.Get(weapon);
            var shared = s_shared.Get(weapon);
            return shared != null && prefab ? prefab : shared;
        }

        internal static ReachHandle Hold(Player player, ItemDrop.ItemData weapon, Source source, float factor)
        {
            if (!On) return null;
            try
            {
                if (player == null || weapon == null || Callbacks.Guard.InCallback || !IsLocal(player)) return null;
                var kind = Kind(weapon);
                if (kind == null) return null;
                var e = s_reaches.Add(player, source, factor, kind);
                return e == null ? null : new ReachHandle(e);
            }
            catch (Exception e)
            {
                Fault("holding a reach factor", e);
                return null;
            }
        }

        internal static void Set(ReachHandle h, float factor) => s_reaches.Set(h?.Entry, factor);

        internal static void End(ReachHandle h) => s_reaches.End(h?.Entry, HoldEnd.Released);

        internal static float Product(Player player, ItemDrop.ItemData weapon)
        {
            if (!On || !player || weapon == null) return 1f;
            try { return s_reaches.Product(player, false, Kind(weapon)); }
            catch (Exception e)
            {
                Fault("reading a reach factor", e);
                return 1f;
            }
        }

        private static void StartPostfix(Attack __instance, bool __result, Humanoid character, ItemDrop.ItemData weapon)
        {
            if (!__result || s_reaches.Count == 0 || !s_usable) return;
            try
            {
                if (!ReferenceEquals(character, s_local.Get()) || weapon == null) return;
                var kind = Kind(weapon);
                if (!s_reaches.Holds(character, kind)) return;
                var type = s_type.Get(__instance);
                if (type != Attack.AttackType.Horizontal && type != Attack.AttackType.Vertical) return;
                s_range.Ref(__instance) *= s_reaches.Product(character, false, kind);
            }
            catch (Exception e)
            {
                Fault("scaling a swing's reach", e);
            }
        }

        internal static void Observe()
        {
            if (!s_usable || s_reaches.Count == 0) return;
            Player local;
            try { local = s_local.Get(); }
            catch (Exception e)
            {
                Fault("reading the local player", e);
                return;
            }
            s_reaches.EndOthers(local ? local : null);
        }

        internal static void Shutdown()
        {
            s_closed = true;
            ServiceStates.Changed -= OnStatus;
            s_reaches.EndAll(HoldEnd.Shutdown);
        }
    }
}
