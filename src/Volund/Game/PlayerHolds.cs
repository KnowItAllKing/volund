using System;
using HarmonyLib;
using UnityEngine;
using Volund.Control;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund
{
    /// <summary>
    /// Speed factors on the local player's native jog and sprint speed (service <see cref="ServiceNames.PlayerSpeed"/>).
    /// A handle multiplies both while it is held. Several handles multiply together; the product is clamped to [0, 4]
    /// and is finite for every accepted set. While a motion lease holds the player (<see cref="PlayerMotion.Controls"/>)
    /// every factor is suspended: the lease holder owns the movement, including a lease that walks the player
    /// (<see cref="MotionCommand.Walk"/>). Handles stay held through the suspension and apply again when the lease ends.
    /// </summary>
    public static class PlayerSpeed
    {
        /// <summary>
        /// Holds <paramref name="factor"/> on the local player. Null when the service is not usable or shut down, the
        /// player is not the local player, the source is invalid, the factor is not finite and non-negative, or the call
        /// comes from inside a Volund callback.
        /// </summary>
        public static SpeedHandle Hold(Player player, Source source, float factor) => Game.PlayerHoldsDriver.HoldSpeed(player, source, factor);

        /// <summary>The factor applied to <paramref name="player"/>'s native jog and sprint speed now (1 with none).</summary>
        public static float Factor(Player player) => Game.PlayerHoldsDriver.SpeedProduct(player);
    }

    /// <summary>A held speed factor. Dispose it on every path that ends the effect; check <see cref="IsActive"/>.</summary>
    public sealed class SpeedHandle : IDisposable
    {
        internal readonly SpeedFactors.Entry Entry;
        internal SpeedHandle(SpeedFactors.Entry entry) { Entry = entry; }

        /// <summary>False once disposed or ended by Volund (<see cref="EndReason"/>).</summary>
        public bool IsActive => !Entry.Ended.HasValue;

        /// <summary>Why it ended, or null while held.</summary>
        public HoldEnd? EndReason => Entry.Ended;

        /// <summary>The held factor. Setting an invalid value (not finite, negative) or setting it after the end is ignored.</summary>
        public float Factor
        {
            get => Entry.Factor;
            set => Game.PlayerHoldsDriver.SetSpeed(this, value);
        }

        /// <summary>Ends the factor. Safe to call twice.</summary>
        public void Dispose() => Game.PlayerHoldsDriver.EndSpeed(this);
    }

    /// <summary>
    /// Knockback factors on the pushback the local player receives (service <see cref="ServiceNames.PlayerKnockback"/>).
    /// A handle scales every pushback that passes through <c>Character.ApplyPushback(Vector3, float)</c> for the local
    /// player: hits, an area's push and the player's own weapon recoil. Several handles multiply together; the product is
    /// clamped to [0, 4] and is finite for every accepted set. Unlike <see cref="PlayerSpeed"/>, the factors are not
    /// suspended while a motion lease holds the player.
    /// </summary>
    public static class PlayerKnockback
    {
        /// <summary>
        /// Holds <paramref name="factor"/> on the local player. Null when the service is not usable or shut down, the
        /// player is not the local player, the source is invalid, the factor is not finite and non-negative, or the call
        /// comes from inside a Volund callback.
        /// </summary>
        public static KnockbackHandle Hold(Player player, Source source, float factor) => Game.PlayerHoldsDriver.HoldKnockback(player, source, factor);

        /// <summary>The factor applied to the pushback <paramref name="player"/> receives now (1 with none).</summary>
        public static float Factor(Player player) => Game.PlayerHoldsDriver.KnockbackProduct(player);
    }

    /// <summary>A held knockback factor. Dispose it on every path that ends the effect; check <see cref="IsActive"/>.</summary>
    public sealed class KnockbackHandle : IDisposable
    {
        internal readonly SpeedFactors.Entry Entry;
        internal KnockbackHandle(SpeedFactors.Entry entry) { Entry = entry; }

        /// <summary>False once disposed or ended by Volund (<see cref="EndReason"/>).</summary>
        public bool IsActive => !Entry.Ended.HasValue;

        /// <summary>Why it ended, or null while held.</summary>
        public HoldEnd? EndReason => Entry.Ended;

        /// <summary>The held factor. Setting an invalid value (not finite, negative) or setting it after the end is ignored.</summary>
        public float Factor
        {
            get => Entry.Factor;
            set => Game.PlayerHoldsDriver.SetKnockback(this, value);
        }

        /// <summary>Ends the factor. Safe to call twice.</summary>
        public void Dispose() => Game.PlayerHoldsDriver.EndKnockback(this);
    }

    /// <summary>
    /// The local player's crouch key, sneak state and jump (service <see cref="ServiceNames.PlayerPose"/>), and the
    /// <see cref="MotionPose.LowSlide"/> Drive pose. Three separate holds, so a consumer states each effect for exactly as
    /// long as it needs it: the visible crouch animation follows grounded low-slide Drives; <see cref="SuppressSneak"/>
    /// keeps the player from counting as sneaking (on every peer) while held; <see cref="ClaimJump"/> makes a jump
    /// press one native jump, never a dodge, even before the motion lease starts.
    /// Every call is refused (null) when the service is not usable or shut down, the player is not the local player, the
    /// source is invalid or already holding, or the call comes from inside a Volund callback.
    /// </summary>
    public static class PlayerPose
    {
        /// <summary>
        /// Claims the crouch key: while held, the game's crouch toggle (sneaking) stays off and each crouch press goes to
        /// the best-ranked claim, with whether the player was on the ground at that press (<see cref="CrouchClaim.TryTakePress"/>).
        /// While a traversal input frame takes input, crouch presses are consumed by it and no claim receives them.
        /// The toggle is cleared when the claim is taken; <see cref="CrouchClaim.WasLatched"/> says whether it was set, and
        /// <see cref="CrouchClaim.Cancel"/> can give it back when the activation that took the claim is refused.
        /// </summary>
        public static CrouchClaim ClaimCrouch(Player player, Source source) => Game.PlayerHoldsDriver.Claim(player, source);

        /// <summary>While held, the local player does not count as sneaking. Replicas running Volund apply it once they
        /// receive the owner's published session flag; on other machines the player can still count as sneaking.</summary>
        public static PoseHold SuppressSneak(Player player, Source source) => Game.PlayerHoldsDriver.Sneak(player, source);

        /// <summary>While held, a jump press that reaches the pose service is one native jump, never the guard or crouch
        /// dodge. An active traversal input frame takes jump presses first, and while a motion hold keeps the player still a
        /// plain jump press is dropped before it reaches the claim.</summary>
        public static PoseHold ClaimJump(Player player, Source source) => Game.PlayerHoldsDriver.Jump(player, source);

        /// <summary>The game's crouch toggle (sneak latch) of <paramref name="player"/>. False when unknown.</summary>
        public static bool CrouchLatched(Player player) => Game.PlayerHoldsDriver.Latched(player);

        /// <summary>
        /// True while <paramref name="player"/> is kept from sneaking by this service: on its owner, a sneak hold or a
        /// grounded low-slide Drive; on a replica, the owner's published flag.
        /// </summary>
        public static bool SneakSuppressed(Player player) => Game.PlayerHoldsDriver.Suppressed(player);
    }

    /// <summary>A claim on the crouch key. Dispose it on every path that ends the effect; check <see cref="IsActive"/>.</summary>
    public sealed class CrouchClaim : IDisposable
    {
        internal readonly CrouchClaims.Entry Entry;
        internal readonly Player Player;
        internal readonly CrouchClaims Claims;
        internal CrouchClaim(CrouchClaims claims, CrouchClaims.Entry entry, Player player)
        { Claims = claims; Entry = entry; Player = player; }

        /// <summary>False once disposed or ended by Volund (<see cref="EndReason"/>).</summary>
        public bool IsActive => !Entry.Ended.HasValue;

        /// <summary>Why it ended, or null while held.</summary>
        public HoldEnd? EndReason => Entry.Ended;

        /// <summary>Whether the game's crouch toggle was set when the claim was taken (it is cleared then).</summary>
        public bool WasLatched => Entry.WasLatched;

        /// <summary>Take the oldest press delivered to this claim, and whether the player was on the ground at that press. Up
        /// to eight presses are kept; a ninth drops the oldest. False, with grounded false, when the claim has ended or holds
        /// no press.</summary>
        public bool TryTakePress(out bool grounded) => Game.PlayerHoldsDriver.TakePress(this, out grounded);

        /// <summary>Ends the claim. Safe to call twice.</summary>
        public void Dispose() => Game.PlayerHoldsDriver.EndClaim(this, restore: false);

        /// <summary>Ends the claim. If the crouch toggle was set when the claim was taken, sets it again, provided the service
        /// is still usable, the player is still the local player and no other crouch claim remains on it. No effect once the
        /// claim has ended.</summary>
        public void Cancel() => Game.PlayerHoldsDriver.EndClaim(this, restore: true);
    }

    /// <summary>A sneak or jump hold. Dispose it on every path that ends the effect; check <see cref="IsActive"/>.</summary>
    public sealed class PoseHold : IDisposable
    {
        internal readonly PlayerFlags Set;
        internal readonly PlayerFlags.Entry Entry;
        internal PoseHold(PlayerFlags set, PlayerFlags.Entry entry) { Set = set; Entry = entry; }

        /// <summary>False once disposed or ended by Volund (<see cref="EndReason"/>).</summary>
        public bool IsActive => !Entry.Ended.HasValue;

        /// <summary>Why it ended, or null while held.</summary>
        public HoldEnd? EndReason => Entry.Ended;

        /// <summary>Ends the hold. Safe to call twice.</summary>
        public void Dispose() => Set.End(Entry, HoldEnd.Released);
    }
}

namespace Volund.Game
{
    internal static class PlayerHoldsDriver
    {
        private static readonly GameStaticField<Player> s_local = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private static readonly GameField<Character, ZNetView> s_view = Bind.Field<Character, ZNetView>(MotionDependencies.NView);
        private static readonly GameMethod<Func<ZNetView, bool>> s_valid = Bind.Method<Func<ZNetView, bool>>(MotionDependencies.ZNetViewIsValid);
        private static readonly GameMethod<Func<ZNetView, bool>> s_owner = Bind.Method<Func<ZNetView, bool>>(MotionDependencies.ZNetViewIsOwner);
        private static readonly GameMethod<Func<ZNetView, ZDO>> s_zdo = Bind.Method<Func<ZNetView, ZDO>>(HealthDependencies.GetZdo);
        private static readonly GameMethod<Func<ZDO, int, int, int>> s_getInt = Bind.Method<Func<ZDO, int, int, int>>(PlayerDependencies.ZdoGetInt);
        private static readonly GameMethod<Action<ZDO, int, int, bool>> s_setInt = Bind.Method<Action<ZDO, int, int, bool>>(PlayerDependencies.ZdoSetInt);
        private static readonly GameMethod<Action<ZDO, int>> s_session = Bind.Method<Action<ZDO, int>>(PlayerDependencies.ZdoSessionHash);
        private static readonly GameField<Player, bool> s_latch = Bind.Field<Player, bool>(PlayerDependencies.CrouchToggled);
        private static readonly GameField<Character, ZSyncAnimation> s_zanim = Bind.Field<Character, ZSyncAnimation>(MotionDependencies.ZAnim);
        private static readonly GameMethod<Func<string, int>> s_getHash = Bind.Method<Func<string, int>>(MotionDependencies.AnimatorGetHash);
        private static readonly GameMethod<Action<ZSyncAnimation, int, bool>> s_setBool = Bind.Method<Action<ZSyncAnimation, int, bool>>(MotionDependencies.AnimatorSetBool);
        private static readonly GameMethod<Func<Character, bool>> s_onGround = Bind.Method<Func<Character, bool>>(MotionDependencies.IsOnGround);
        private static readonly GameMethod<Func<Character, bool>> s_inAttack = Bind.Method<Func<Character, bool>>(PlayerDependencies.InAttack);
        private static readonly GameMethod<Func<Character, bool>> s_drawingBow = Bind.Method<Func<Character, bool>>(PlayerDependencies.IsDrawingBow);
        private static readonly GameMethod<Func<Character, bool>> s_blocking = Bind.Method<Func<Character, bool>>(PlayerDependencies.IsBlocking);
        private static readonly GameMethod<Func<Character, bool>> s_inDodge = Bind.Method<Func<Character, bool>>(PlayerDependencies.InDodge);
        private static readonly GameMethod<Func<Character, bool>> s_staggering = Bind.Method<Func<Character, bool>>(PlayerDependencies.IsStaggering);
        private static readonly GameMethod<Action<Character, bool>> s_jump = Bind.Method<Action<Character, bool>>(PlayerDependencies.Jump);

        internal const string SneakKeyName = "volund.pose.no-sneak";
        private static readonly int SneakKey = StableHash(SneakKeyName);

        internal static int StableHash(string text)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (char ch in text) { h ^= ch; h *= 16777619; }
                return (int)h;
            }
        }

        private static readonly SpeedFactors s_speeds = new SpeedFactors();
        private static readonly SpeedFactors s_knockbacks = new SpeedFactors();
        private static readonly CrouchClaims s_claims = new CrouchClaims();
        private static readonly CrouchClaims s_traversalClaims = new CrouchClaims();
        private static readonly PlayerFlags s_sneaks = new PlayerFlags();
        private static readonly PlayerFlags s_jumps = new PlayerFlags();
        private static volatile bool s_speedUsable, s_poseUsable, s_knockbackUsable;
        private static bool s_speedHooked, s_poseHooked, s_knockbackHooked, s_closed;
        private static int s_hashCrouching;

        private static Player s_publishedOn;
        private static int s_published;

        internal static bool PoseUsable => s_poseUsable && s_poseHooked && !s_closed;
        private static bool SpeedOn => s_speedUsable && s_speedHooked && !s_closed;
        private static bool KnockbackOn => s_knockbackUsable && s_knockbackHooked && !s_closed;

        internal static void Install(bool headless)
        {
            s_closed = s_poseHooked = s_speedHooked = s_knockbackHooked = false;
            ServiceStates.Changed -= OnStatus;
            ServiceStates.Changed += OnStatus;
            s_speedUsable = Api.IsUsable(ServiceNames.PlayerSpeed);
            s_poseUsable = Api.IsUsable(ServiceNames.PlayerPose);
            s_knockbackUsable = Api.IsUsable(ServiceNames.PlayerKnockback);
            if (headless) return;
            try { InstallSpeed(); }
            catch (Exception e) { FaultSpeed("installing the player speed hooks", e); }
            try { InstallKnockback(); }
            catch (Exception e) { FaultKnockback("installing the player knockback hook", e); }
            try { InstallPose(); }
            catch (Exception e)
            {
                Hooks.Remove(ServiceCatalog.PlayerPose);
                FaultPose("installing the player pose hooks", e);
            }
        }

        private static void OnStatus(ServiceStatus s)
        {
            if (s.Service == ServiceNames.PlayerSpeed && !s.IsUsable) EndSpeedService();
            if (s.Service == ServiceNames.PlayerPose && !s.IsUsable) EndPoseService();
            if (s.Service == ServiceNames.PlayerKnockback && !s.IsUsable) EndKnockbackService();
            if (s.Service == ServiceNames.PlayerSpeed) s_speedUsable = s.IsUsable;
            if (s.Service == ServiceNames.PlayerPose) s_poseUsable = s.IsUsable;
            if (s.Service == ServiceNames.PlayerKnockback) s_knockbackUsable = s.IsUsable;
        }

        private static void InstallSpeed()
        {
            if (!s_speedUsable) return;
            var factor = AccessTools.Method(typeof(PlayerHoldsDriver), nameof(SpeedFactorPostfix));
            s_speedHooked = Hooks.Postfix(ServiceCatalog.PlayerSpeed, PlayerDependencies.JogSpeedFactor, factor) != null &&
                Hooks.Postfix(ServiceCatalog.PlayerSpeed, PlayerDependencies.RunSpeedFactor, factor) != null;
            if (!s_speedHooked) Hooks.Remove(ServiceCatalog.PlayerSpeed);
        }

        private static void InstallKnockback()
        {
            if (!s_knockbackUsable) return;
            s_knockbackHooked = Hooks.Prefix(ServiceCatalog.PlayerKnockback, TraversalDependencies.Push,
                AccessTools.Method(typeof(PlayerHoldsDriver), nameof(PushbackPrefix))) != null;
        }

        private static void InstallPose()
        {
            if (!s_poseUsable) return;
            s_hashCrouching = s_getHash.Call(PlayerDependencies.Crouching.Key);
            s_poseHooked =
                InstallControls(ServiceCatalog.PlayerPose) &&
                Hooks.Prefix(ServiceCatalog.PlayerPose, PlayerDependencies.UpdateCrouch, AccessTools.Method(typeof(PlayerHoldsDriver), nameof(UpdateCrouchPrefix))) != null &&
                Hooks.Postfix(ServiceCatalog.PlayerPose, PlayerDependencies.IsCrouching, AccessTools.Method(typeof(PlayerHoldsDriver), nameof(IsCrouchingPostfix))) != null;
            if (!s_poseHooked) Hooks.Remove(ServiceCatalog.PlayerPose);
        }

        private static bool InstallControls(Service service) =>
            Hooks.Prefix(service, TestInputDependencies.SetControls, AccessTools.Method(typeof(PlayerHoldsDriver), nameof(ControlsPrefix))) != null &&
            Hooks.Postfix(service, TestInputDependencies.SetControls, AccessTools.Method(typeof(PlayerHoldsDriver), nameof(ControlsPostfix))) != null;

        internal static bool EnsureTraversalControls() => s_poseHooked || InstallControls(ServiceCatalog.TraversalInput);

        private static bool Refused(Player player) => player == null || Callbacks.Guard.InCallback || !IsLocal(player);

        private static bool IsLocal(Player p) => p && ReferenceEquals(p, s_local.Get());

        private static void FaultSpeed(string what, Exception e)
        {
            s_speedUsable = false;
            EndSpeedService();
            ServiceStates.Fault(ServiceNames.PlayerSpeed, what, e);
        }

        private static void FaultKnockback(string what, Exception e)
        {
            s_knockbackUsable = false;
            EndKnockbackService();
            ServiceStates.Fault(ServiceNames.PlayerKnockback, what, e);
        }

        private static void FaultPose(string what, Exception e)
        {
            s_poseUsable = false;
            EndPoseService();
            ServiceStates.Fault(ServiceNames.PlayerPose, what, e);
        }

        private static void EndSpeedService() => s_speeds.EndAll(HoldEnd.ServiceFault);

        private static void EndKnockbackService() => s_knockbacks.EndAll(HoldEnd.ServiceFault);

        private static void EndPoseService()
        {
            s_claims.EndAll(HoldEnd.ServiceFault);
            s_sneaks.EndAll(HoldEnd.ServiceFault);
            s_jumps.EndAll(HoldEnd.ServiceFault);
            ClearPublished();
        }

        internal static SpeedHandle HoldSpeed(Player player, Source source, float factor)
        {
            if (!SpeedOn) return null;
            try
            {
                if (Refused(player)) return null;
                var e = s_speeds.Add(player, source, factor);
                return e == null ? null : new SpeedHandle(e);
            }
            catch (Exception e)
            {
                FaultSpeed("holding a speed factor", e);
                return null;
            }
        }

        internal static void SetSpeed(SpeedHandle h, float factor) => s_speeds.Set(h?.Entry, factor);

        internal static void EndSpeed(SpeedHandle h) => s_speeds.End(h?.Entry, HoldEnd.Released);

        internal static float SpeedProduct(Player player) =>
            SpeedOn && player ? s_speeds.Product(player, MotionDriver.Controls(player)) : 1f;

        private static void SpeedFactorPostfix(Player __instance, ref float __result)
        {
            if (s_speeds.Count == 0 || !s_speedUsable) return;
            try
            {
                __result *= s_speeds.Product(__instance, MotionDriver.Controls(__instance));
            }
            catch (Exception e)
            {
                FaultSpeed("applying a speed factor", e);
            }
        }

        internal static KnockbackHandle HoldKnockback(Player player, Source source, float factor)
        {
            if (!KnockbackOn) return null;
            try
            {
                if (Refused(player)) return null;
                var e = s_knockbacks.Add(player, source, factor);
                return e == null ? null : new KnockbackHandle(e);
            }
            catch (Exception e)
            {
                FaultKnockback("holding a knockback factor", e);
                return null;
            }
        }

        internal static void SetKnockback(KnockbackHandle h, float factor) => s_knockbacks.Set(h?.Entry, factor);

        internal static void EndKnockback(KnockbackHandle h) => s_knockbacks.End(h?.Entry, HoldEnd.Released);

        internal static float KnockbackProduct(Player player) =>
            KnockbackOn && player ? s_knockbacks.Product(player, false) : 1f;

        private static void PushbackPrefix(Character __instance, ref float pushForce)
        {
            if (s_knockbacks.Count == 0 || !s_knockbackUsable) return;
            try
            {
                if (ReferenceEquals(__instance, s_local.Get())) pushForce *= s_knockbacks.Product(__instance, false);
            }
            catch (Exception e)
            {
                FaultKnockback("scaling a pushback", e);
            }
        }

        internal static CrouchClaim Claim(Player player, Source source)
        {
            if (!PoseUsable) return null;
            try { return TakeCrouch(player, source, s_claims); }
            catch (Exception e) { FaultPose("claiming the crouch key", e); return null; }
        }

        internal static CrouchClaim TraversalCrouch(Player player, Source source) => TakeCrouch(player, source, s_traversalClaims);
        internal static void ClearTraversalLatch(Player p) => s_latch.Set(p, false);

        private static CrouchClaim TakeCrouch(Player p, Source source, CrouchClaims claims)
        {
            if (Refused(p)) return null;
            var entry = claims.Add(p, source, s_latch.Get(p));
            if (entry == null) return null;
            try { s_latch.Set(p, false); }
            catch { claims.End(entry, HoldEnd.ServiceFault); throw; }
            return new CrouchClaim(claims, entry, p);
        }

        internal static bool TakePress(CrouchClaim c, out bool grounded)
        {
            grounded = false;
            return c != null && c.Claims.TryTake(c.Entry, out grounded);
        }

        internal static void EndClaim(CrouchClaim c, bool restore)
        {
            if (c == null || c.Entry.Ended.HasValue) return;
            c.Claims.End(c.Entry, HoldEnd.Released);
            if (!restore || !c.WasLatched) return;
            bool traversal = c.Claims == s_traversalClaims;
            if (traversal ? !Api.IsUsable(ServiceNames.TraversalInput) : !PoseUsable) return;
            try
            {
                if (IsLocal(c.Player) && (!traversal || CreatureBodies.OwnsView(c.Player)) &&
                    !s_claims.Any(c.Player) && !s_traversalClaims.Any(c.Player)) s_latch.Set(c.Player, true);
            }
            catch (Exception e)
            {
                if (traversal) TraversalFrame.InputFault("giving the crouch toggle back", e);
                else FaultPose("giving the crouch toggle back", e);
            }
        }

        internal static PoseHold Sneak(Player player, Source source) => Flag(s_sneaks, player, source, "holding sneak suppression");

        internal static PoseHold Jump(Player player, Source source) => Flag(s_jumps, player, source, "claiming the jump");

        private static PoseHold Flag(PlayerFlags set, Player player, Source source, string what)
        {
            if (!PoseUsable) return null;
            try
            {
                if (Refused(player)) return null;
                var e = set.Add(player, source);
                return e == null ? null : new PoseHold(set, e);
            }
            catch (Exception e)
            {
                FaultPose(what, e);
                return null;
            }
        }

        internal static bool Latched(Player player)
        {
            if (!PoseUsable || !player) return false;
            try { return s_latch.Get(player); }
            catch (Exception e) { FaultPose("reading the crouch latch", e); return false; }
        }

        internal static bool Suppressed(Player player)
        {
            if (!PoseUsable || !player) return false;
            try { return IsLocal(player) ? LocalSuppressed(player) : ReplicaSuppressed(player); }
            catch (Exception e) { FaultPose("reading a player's sneak suppression", e); return false; }
        }

        private static bool LocalSuppressed(Player p) => s_sneaks.Any(p) || MotionDriver.LowSlideHeld(p);

        private static bool ReplicaSuppressed(Player p)
        {
            ZNetView view = s_view.Get(p);
            if (!view || !s_valid.Call(view)) return false;
            ZDO zdo = s_zdo.Call(view);
            return zdo != null && s_getInt.Call(zdo, SneakKey, 0) == 1;
        }

        private static void ControlsPrefix(Player __instance, Vector3 movedir, ref bool attack, ref bool attackHold,
            ref bool secondaryAttack, ref bool secondaryAttackHold, ref bool block, ref bool blockHold,
            ref bool jump, ref bool crouch, ref bool run, ref bool autoRun, ref bool dodge, out bool __state)
        {
            __state = false;
            bool holdJump = s_poseUsable && jump && MotionDriver.HoldingStill(__instance);
            if (!TraversalFrame.HasInput && !holdJump && (!s_poseUsable || (s_claims.Count == 0 && s_jumps.Count == 0))) return;
            var buttons = new TraversalButtons
            {
                Attack = attack, AttackHold = attackHold, Secondary = secondaryAttack, SecondaryHold = secondaryAttackHold,
                Block = block, BlockHold = blockHold, Jump = jump, Crouch = crouch, Run = run, AutoRun = autoRun, Dodge = dodge
            };
            if (!TraversalFrame.ReadControls(__instance, movedir, ref buttons, out bool traversal)) return;
            var filtered = buttons;
            try
            {
                if (holdJump && !buttons.Dodge && !buttons.Block && !buttons.BlockHold && !buttons.Crouch &&
                    !s_latch.Get(__instance) && !s_blocking.Call(__instance)) buttons.Jump = false;
                if (!traversal && s_poseUsable && s_claims.Any(__instance))
                {
                    if (buttons.Crouch) s_claims.Press(__instance, s_onGround.Call(__instance));
                    s_latch.Set(__instance, false);
                    buttons.Crouch = false;
                }
                if (s_poseUsable && buttons.Jump && s_jumps.Any(__instance))
                {
                    __state = true;
                    buttons.Jump = buttons.Dodge = false;
                }
            }
            catch (Exception e)
            {
                FaultPose("reading the crouch and jump controls", e);
                __state = false;
                if (!traversal) return;
                buttons = filtered;
            }
            attack = buttons.Attack;
            attackHold = buttons.AttackHold;
            secondaryAttack = buttons.Secondary;
            secondaryAttackHold = buttons.SecondaryHold;
            block = buttons.Block;
            blockHold = buttons.BlockHold;
            jump = buttons.Jump;
            crouch = buttons.Crouch;
            run = buttons.Run;
            autoRun = buttons.AutoRun;
            dodge = buttons.Dodge;
        }

        private static void ControlsPostfix(Player __instance, bool __state)
        {
            if (!__state || !s_poseUsable) return;
            try
            {
                if (s_jumps.Any(__instance)) s_jump.Call(__instance, false);
            }
            catch (Exception e)
            {
                FaultPose("replacing a dodge with a jump", e);
            }
        }

        private static bool UpdateCrouchPrefix(Player __instance)
        {
            if (!s_poseUsable || !MotionDriver.LowSlideHeld(__instance)) return true;
            try
            {
                ZSyncAnimation zanim = s_zanim.Get(__instance);
                if (zanim != null)
                    s_setBool.Call(zanim, s_hashCrouching, (MotionDriver.HasPoseSupport || s_onGround.Call(__instance)) && !s_inAttack.Call(__instance) &&
                        !s_drawingBow.Call(__instance) && !s_blocking.Call(__instance) && !s_inDodge.Call(__instance) &&
                        !s_staggering.Call(__instance));
                return false;
            }
            catch (Exception e)
            {
                FaultPose("showing the low-slide pose", e);
                return true;
            }
        }

        private static void IsCrouchingPostfix(Player __instance, ref bool __result)
        {
            if (!__result || !s_poseUsable) return;
            try
            {
                if (IsLocal(__instance) ? LocalSuppressed(__instance) : ReplicaSuppressed(__instance)) __result = false;
            }
            catch (Exception e)
            {
                FaultPose("reading whether a player sneaks", e);
            }
        }

        internal static void Observe()
        {
            if (s_publishedOn != null && (!s_poseUsable || s_closed)) ClearPublished();
            bool speed = s_speedUsable && s_speeds.Count > 0;
            bool knockback = s_knockbackUsable && s_knockbacks.Count > 0;
            bool pose = s_poseUsable && (s_claims.Count > 0 || s_sneaks.Count > 0 || s_jumps.Count > 0 || s_publishedOn != null ||
                                         MotionDriver.LowSlideActive);
            if (!speed && !knockback && !pose && s_traversalClaims.Count == 0) return;
            Player local;
            try { local = s_local.Get(); }
            catch (Exception e)
            {
                if (speed) FaultSpeed("reading the local player", e);
                if (knockback) FaultKnockback("reading the local player", e);
                if (pose) FaultPose("reading the local player", e);
                return;
            }
            if (!local) local = null;
            if (speed) s_speeds.EndOthers(local);
            if (knockback) s_knockbacks.EndOthers(local);
            s_traversalClaims.EndOthers(local);
            if (!pose) return;
            s_claims.EndOthers(local);
            s_sneaks.EndOthers(local);
            s_jumps.EndOthers(local);
            try
            {
                if (s_publishedOn != null && s_publishedOn != local) ClearPublished();
                if (s_publishedOn != null && s_publishedOn != local) return;
                int want = local != null && LocalSuppressed(local) ? 1 : 0;
                if (want == (s_publishedOn != null ? s_published : 0)) return;
                if (local != null && Publish(local, want)) { s_publishedOn = want == 1 ? local : null; s_published = want; }
            }
            catch (Exception e)
            {
                FaultPose("publishing the sneak flag", e);
            }
        }

        private static bool Publish(Player p, int value)
        {
            ZNetView view = s_view.Get(p);
            if (!view || !s_valid.Call(view) || !s_owner.Call(view)) return false;
            ZDO zdo = s_zdo.Call(view);
            if (zdo == null) return false;
            if (s_getInt.Call(zdo, SneakKey, 0) != value)
            {
                s_session.Call(zdo, SneakKey);
                s_setInt.Call(zdo, SneakKey, value, false);
            }
            return true;
        }

        private static void ClearPublished()
        {
            Player p = s_publishedOn;
            if (p == null) return;
            if (!p) { s_publishedOn = null; return; }
            try
            {
                ZNetView view = s_view.Get(p);
                if (!view || !s_valid.Call(view) || !s_owner.Call(view) || Publish(p, 0)) s_publishedOn = null;
            }
            catch (Exception e)
            {
                s_publishedOn = null;
                VolundPlugin.Warn("Volund: could not take back the no-sneak flag: " + e.Message);
            }
        }

        internal static void Shutdown()
        {
            s_closed = true;
            ServiceStates.Changed -= OnStatus;
            s_speeds.EndAll(HoldEnd.Shutdown);
            s_knockbacks.EndAll(HoldEnd.Shutdown);
            s_claims.EndAll(HoldEnd.Shutdown);
            s_traversalClaims.EndAll(HoldEnd.Shutdown);
            s_sneaks.EndAll(HoldEnd.Shutdown);
            s_jumps.EndAll(HoldEnd.Shutdown);
            ClearPublished();
        }
    }
}
