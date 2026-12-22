using System;
using Volund.Control;

namespace Volund.Testing
{
    /// <summary>
    /// Off-game stand-in for <c>PlayerSpeed</c>, <c>PlayerKnockback</c>, <c>MeleeReach</c> and the holds of
    /// <c>PlayerPose</c> (crouch claim, sneak suppression, jump claim) on one local player. The factor composition and the
    /// hold rules are Volund's own code (<c>SpeedFactors</c>, <c>CrouchClaims</c>, <c>PlayerFlags</c>); the game's speed
    /// and pushback methods, the start of a swing, its crouch toggle, the grounded state at a press, a motion lease and the
    /// local-player change are scripted here.
    /// </summary>
    public sealed class PlayerHoldsKit
    {
        private readonly SpeedFactors _speeds = new SpeedFactors();
        private readonly SpeedFactors _knockbacks = new SpeedFactors();
        private readonly SpeedFactors _reaches = new SpeedFactors();
        private readonly CrouchClaims _claims = new CrouchClaims();
        private readonly PlayerFlags _sneaks = new PlayerFlags();
        private readonly PlayerFlags _jumps = new PlayerFlags();

        /// <summary>The scripted local player. <see cref="ChangePlayer"/> replaces it.</summary>
        public object Player { get; private set; } = new object();

        /// <summary>A motion lease holds the player: speed factors are suspended (the product reads 1).</summary>
        public bool LeaseHeld { get; set; }

        /// <summary>The game's crouch toggle (sneak latch).</summary>
        public bool Latched { get; set; }

        /// <summary>The player is on the ground (recorded with each crouch press).</summary>
        public bool Grounded { get; set; } = true;

        /// <summary>The services are usable (false: holds are refused, as in the game).</summary>
        public bool Usable { get; set; } = true;

        /// <summary>As <c>PlayerSpeed.Hold</c>. Null when unusable or the source or factor is invalid.</summary>
        public KitSpeed Hold(Source source, float factor)
        {
            if (!Usable) return null;
            var e = _speeds.Add(Player, source, factor);
            return e == null ? null : new KitSpeed(_speeds, e);
        }

        /// <summary>As <c>PlayerSpeed.Factor</c>.</summary>
        public float Factor => Usable ? _speeds.Product(Player, LeaseHeld) : 1f;

        /// <summary>The game's jog or sprint speed with the held factors applied (the postfix on its speed factor).</summary>
        public float Speed(float native) => native * Factor;

        /// <summary>As <c>PlayerKnockback.Hold</c>. Null when unusable or the source or factor is invalid.</summary>
        public KitKnockback HoldKnockback(Source source, float factor)
        {
            if (!Usable) return null;
            var e = _knockbacks.Add(Player, source, factor);
            return e == null ? null : new KitKnockback(_knockbacks, e);
        }

        /// <summary>As <c>PlayerKnockback.Factor</c>. A motion lease does not suspend it.</summary>
        public float KnockbackFactor => Usable ? _knockbacks.Product(Player, false) : 1f;

        /// <summary>The push force a pushback on the local player carries into the game's own scaling, with the held
        /// knockback factors applied (the prefix on <c>Character.ApplyPushback</c>).</summary>
        public float Pushback(float pushForce) => pushForce * KnockbackFactor;

        /// <summary>As <c>MeleeReach.Hold</c>. <paramref name="kind"/> stands for the item's prefab, which every copy of the
        /// weapon shares: pass the same object for each copy. Null when unusable, the kind is null, or the source or factor
        /// is invalid.</summary>
        public KitReach HoldReach(object kind, Source source, float factor)
        {
            if (!Usable || kind == null) return null;
            var e = _reaches.Add(Player, source, factor, kind);
            return e == null ? null : new KitReach(_reaches, e);
        }

        /// <summary>As <c>MeleeReach.Factor</c> for a weapon of <paramref name="kind"/>. A motion lease does not suspend it.</summary>
        public float ReachFactor(object kind) => Usable && kind != null ? _reaches.Product(Player, false, kind) : 1f;

        /// <summary>The range a swing with a weapon of <paramref name="kind"/> starts with (the postfix on
        /// <c>Attack.Start</c>): <paramref name="native"/> times the held factors for a horizontal or vertical swing
        /// (<paramref name="melee"/>), <paramref name="native"/> for any other attack or a kind with no factor held.</summary>
        public float SwingRange(object kind, float native, bool melee) =>
            melee && Usable && kind != null && _reaches.Holds(Player, kind) ? native * _reaches.Product(Player, false, kind) : native;

        /// <summary>As <c>PlayerPose.ClaimCrouch</c>: clears the latch and reports whether it was set.</summary>
        public KitClaim ClaimCrouch(Source source)
        {
            if (!Usable) return null;
            var e = _claims.Add(Player, source, Latched);
            if (e == null) return null;
            Latched = false;
            return new KitClaim(this, _claims, e);
        }

        /// <summary>As <c>PlayerPose.SuppressSneak</c>.</summary>
        public KitHold SuppressSneak(Source source) => Flag(_sneaks, source);

        /// <summary>As <c>PlayerPose.ClaimJump</c>.</summary>
        public KitHold ClaimJump(Source source) => Flag(_jumps, source);

        private KitHold Flag(PlayerFlags set, Source source)
        {
            if (!Usable) return null;
            var e = set.Add(Player, source);
            return e == null ? null : new KitHold(set, e);
        }

        /// <summary>Whether a native sneak (crouch animation) would count as sneaking now.</summary>
        public bool Sneaking(bool nativeCrouch) => nativeCrouch && !(Usable && _sneaks.Any(Player));

        /// <summary>One crouch press through the game's controls: to the best-ranked claim, or the native toggle without one.</summary>
        public void PressCrouch()
        {
            if (Usable && _claims.Any(Player)) { _claims.Press(Player, Grounded); Latched = false; }
            else Latched = !Latched;
        }

        /// <summary>One jump press with guard (or crouch) held: "jump" with a jump claim, otherwise the game's "dodge".</summary>
        public string PressGuardJump() => Usable && _jumps.Any(Player) ? "jump" : "dodge";

        internal void Restore(KitClaim claim)
        {
            if (Usable && claim.WasLatched && !_claims.Any(Player)) Latched = true;
        }

        /// <summary>The local player changed (death, logout, respawn): holds on the old one end.</summary>
        public void ChangePlayer()
        {
            Player = new object();
            _speeds.EndOthers(Player);
            _knockbacks.EndOthers(Player);
            _reaches.EndOthers(Player);
            _claims.EndOthers(Player);
            _sneaks.EndOthers(Player);
            _jumps.EndOthers(Player);
        }

        /// <summary>The services fault: everything ends and the game's behaviour applies again.</summary>
        public void Fault()
        {
            Usable = false;
            _speeds.EndAll(HoldEnd.ServiceFault);
            _knockbacks.EndAll(HoldEnd.ServiceFault);
            _reaches.EndAll(HoldEnd.ServiceFault);
            _claims.EndAll(HoldEnd.ServiceFault);
            _sneaks.EndAll(HoldEnd.ServiceFault);
            _jumps.EndAll(HoldEnd.ServiceFault);
        }

        /// <summary>Volund shuts down: ends every hold with HoldEnd.Shutdown and sets Usable to false. Setting Usable to true
        /// again lets the kit admit new holds, which the game would not.</summary>
        public void Shutdown()
        {
            Usable = false;
            _speeds.EndAll(HoldEnd.Shutdown);
            _knockbacks.EndAll(HoldEnd.Shutdown);
            _reaches.EndAll(HoldEnd.Shutdown);
            _claims.EndAll(HoldEnd.Shutdown);
            _sneaks.EndAll(HoldEnd.Shutdown);
            _jumps.EndAll(HoldEnd.Shutdown);
        }
    }

    /// <summary>The kit's speed handle (mirrors <c>SpeedHandle</c>).</summary>
    public sealed class KitSpeed : IDisposable
    {
        private readonly SpeedFactors _set;
        private readonly SpeedFactors.Entry _e;
        internal KitSpeed(SpeedFactors set, SpeedFactors.Entry e) { _set = set; _e = e; }
        /// <summary>Whether the handle can still affect the simulated player.</summary>
        public bool IsActive => !_e.Ended.HasValue;
        /// <summary>Reason the handle ended, or null while active.</summary>
        public HoldEnd? EndReason => _e.Ended;
        /// <summary>Requested multiplier on native movement speed. Setting a negative or non-finite value, or setting it after
        /// the handle ends, leaves the previous value.</summary>
        public float Factor { get => _e.Factor; set => _set.Set(_e, value); }
        /// <summary>Release this handle and stop applying its effect.</summary>
        public void Dispose() => _set.End(_e, HoldEnd.Released);
    }

    /// <summary>The kit's knockback handle (mirrors <c>KnockbackHandle</c>).</summary>
    public sealed class KitKnockback : IDisposable
    {
        private readonly SpeedFactors _set;
        private readonly SpeedFactors.Entry _e;
        internal KitKnockback(SpeedFactors set, SpeedFactors.Entry e) { _set = set; _e = e; }
        /// <summary>Whether the handle can still affect the simulated player.</summary>
        public bool IsActive => !_e.Ended.HasValue;
        /// <summary>Reason the handle ended, or null while active.</summary>
        public HoldEnd? EndReason => _e.Ended;
        /// <summary>Requested multiplier on the pushback force. Setting a negative or non-finite value, or setting it after
        /// the handle ends, leaves the previous value.</summary>
        public float Factor { get => _e.Factor; set => _set.Set(_e, value); }
        /// <summary>Release this handle and stop applying its effect.</summary>
        public void Dispose() => _set.End(_e, HoldEnd.Released);
    }

    /// <summary>The kit's reach handle (mirrors <c>ReachHandle</c>).</summary>
    public sealed class KitReach : IDisposable
    {
        private readonly SpeedFactors _set;
        private readonly SpeedFactors.Entry _e;
        internal KitReach(SpeedFactors set, SpeedFactors.Entry e) { _set = set; _e = e; }
        /// <summary>Whether the handle can still affect the simulated player.</summary>
        public bool IsActive => !_e.Ended.HasValue;
        /// <summary>Reason the handle ended, or null while active.</summary>
        public HoldEnd? EndReason => _e.Ended;
        /// <summary>Requested multiplier on the range of the next swing of the handle's kind. Setting a negative or
        /// non-finite value, or setting it after the handle ends, leaves the previous value.</summary>
        public float Factor { get => _e.Factor; set => _set.Set(_e, value); }
        /// <summary>Release this handle and stop applying its effect.</summary>
        public void Dispose() => _set.End(_e, HoldEnd.Released);
    }

    /// <summary>The kit's crouch claim (mirrors <c>CrouchClaim</c>).</summary>
    public sealed class KitClaim : IDisposable
    {
        private readonly PlayerHoldsKit _kit;
        private readonly CrouchClaims _set;
        private readonly CrouchClaims.Entry _e;
        internal KitClaim(PlayerHoldsKit kit, CrouchClaims set, CrouchClaims.Entry e) { _kit = kit; _set = set; _e = e; }
        /// <summary>Whether the handle can still affect the simulated player.</summary>
        public bool IsActive => !_e.Ended.HasValue;
        /// <summary>Reason the handle ended, or null while active.</summary>
        public HoldEnd? EndReason => _e.Ended;
        /// <summary>Whether crouch was latched when the claim began.</summary>
        public bool WasLatched => _e.WasLatched;
        /// <summary>Take the oldest press delivered to this claim, and whether the player was on the ground at that press. Up
        /// to eight presses are kept; a ninth drops the oldest. False, with grounded false, when the claim has ended or holds
        /// no press.</summary>
        public bool TryTakePress(out bool grounded) => _set.TryTake(_e, out grounded);
        /// <summary>Release this handle and stop applying its effect.</summary>
        public void Dispose() => _set.End(_e, HoldEnd.Released);

        /// <summary>Cancel the crouch claim. If it is still active, ends it and sets the latch again when it was set at the
        /// claim, the kit is usable and no other crouch claim remains.</summary>
        public void Cancel()
        {
            if (!IsActive) return;
            _set.End(_e, HoldEnd.Released);
            _kit.Restore(this);
        }
    }

    /// <summary>The kit's sneak or jump hold (mirrors <c>PoseHold</c>).</summary>
    public sealed class KitHold : IDisposable
    {
        private readonly PlayerFlags _set;
        private readonly PlayerFlags.Entry _e;
        internal KitHold(PlayerFlags set, PlayerFlags.Entry e) { _set = set; _e = e; }
        /// <summary>Whether the handle can still affect the simulated player.</summary>
        public bool IsActive => !_e.Ended.HasValue;
        /// <summary>Reason the handle ended, or null while active.</summary>
        public HoldEnd? EndReason => _e.Ended;
        /// <summary>Release this handle and stop applying its effect.</summary>
        public void Dispose() => _set.End(_e, HoldEnd.Released);
    }
}
