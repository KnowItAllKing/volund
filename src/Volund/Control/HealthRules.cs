using System;

namespace Volund
{
    /// <summary>Owner-side points in the combat pipeline.</summary>
    public enum DamageStage
    {
        /// <summary>After block, immediately before resistance and armour on a routed hit.</summary>
        BeforeResistance,
        /// <summary>Scaled HP damage after shields and the game's minimum-hit threshold.</summary>
        Final,
        /// <summary>Generic fall damage at normal ApplyDamage prefix priority, before low-priority shields.</summary>
        FallBeforeShields
    }

    /// <summary>Victim and attacker are Characters in game and test subjects off game. Kind uses the game's HitType name.
    /// A cause you construct holds whatever you pass.</summary>
    public readonly struct DamageCause
    {
        /// <summary>Character receiving the hit.</summary>
        public readonly object Victim;
        /// <summary>Resolved attacker, or null when absent or unloaded.</summary>
        public readonly object Attacker;
        /// <summary>Vanilla HitType name.</summary>
        public readonly string Kind;
        /// <summary>Vanilla tool tier transported with the hit.</summary>
        public readonly short ToolTier;
        /// <summary>Whether the native hit carries an attacker ID, including an unloaded attacker.</summary>
        public readonly bool HasAttacker;
        /// <summary>Identity assigned on receipt. The death record keeps it, and copies it to the corpse when this machine
        /// owns the corpse.</summary>
        public readonly Guid HitId;
        /// <summary>Optional marker supplied with a direct hit.</summary>
        public readonly string Marker;
        /// <summary>Vanilla Fall, including consumer-issued falls.</summary>
        public bool IsFall => Kind == "Fall";
        /// <summary>Issued by a supported status tick on its owner.</summary>
        public readonly bool IsStatusTick;
        /// <summary>An attackerless hit outside a status tick.</summary>
        public bool IsEnvironmental => !HasAttacker && !IsStatusTick;

        /// <summary>Skill carried by the hit, or empty. Empty in the game whenever damage credit is unavailable. Null on a
        /// default value.</summary>
        public readonly string Skill;
        /// <summary>Player ID attributed by the owner, or zero. Zero in the game whenever damage credit is unavailable.</summary>
        public readonly long CreditPlayerId;

        /// <summary>Create a cause for an off-game rule or test.</summary>
        public DamageCause(object victim, object attacker, string kind, short toolTier, bool hasAttacker, Guid hitId = default, string marker = null, bool statusTick = false)
        {
            Victim = victim;
            Skill = string.Empty;
            CreditPlayerId = 0;
            Attacker = attacker;
            Kind = kind;
            ToolTier = toolTier;
            HasAttacker = hasAttacker;
            HitId = hitId;
            Marker = marker;
            IsStatusTick = statusTick;
        }

        /// <summary>Create a cause with the owner's attribution.</summary>
        public DamageCause(object victim, object attacker, string kind, short toolTier, bool hasAttacker, Guid hitId,
            string marker, bool statusTick, string skill, long creditPlayerId)
            : this(victim, attacker, kind, toolTier, hasAttacker, hitId, marker, statusTick)
        {
            Skill = skill ?? string.Empty;
            CreditPlayerId = creditPlayerId;
        }
    }

    /// <summary>A proposed replacement amount in HP, optionally conditional on a debit.</summary>
    public readonly struct DamageChange
    {
        internal readonly float Remaining;
        internal readonly bool Changes;
        internal readonly Control.ConsumerFunc<bool> Payment;
        internal readonly Control.ConsumerAction<bool> Settlement;
        internal readonly EquipmentEdit Equipment;
        private DamageChange(float remaining, Func<bool> pay, Action<bool> settled = null, EquipmentEdit equipment = null)
        {
            Settlement = settled == null ? null : new Control.ConsumerAction<bool>(settled);
            Equipment = equipment;
            Remaining = remaining;
            Changes = true;
            Payment = pay == null ? null : new Control.ConsumerFunc<bool>(pay);
        }

        /// <summary>Pay from worn item records after the rule callback returns, at Final or FallBeforeShields. Ignored at
        /// BeforeResistance, when <paramref name="remaining"/> is not below the current amount, or when the edit does not
        /// commit. Ownership is checked again before and after the commit.</summary>
        public static DamageChange PaidByEquipment(float remaining, EquipmentEdit edit) =>
            new DamageChange(remaining, null, equipment: edit ?? throw new ArgumentNullException(nameof(edit)));

        /// <summary>Leave the current amount for the next rule.</summary>
        public static DamageChange Keep => default;
        /// <summary>Replace positive incoming damage with a finite nonnegative amount. Zero absorbs the hit. Any other
        /// amount is ignored. After an earlier rule's debit was accepted for this hit, a replacement can only lower the damage.</summary>
        public static DamageChange Replace(float amount) => new DamageChange(amount, null);
        /// <summary>At Final or FallBeforeShields, reduce damage after an accepted debit. Ignored, without calling
        /// <paramref name="pay"/>, at BeforeResistance or when <paramref name="remaining"/> is not below the current amount.
        /// <paramref name="settled"/> runs only after an accepted debit and reports whether the hit reached its write or
        /// was fully mitigated.</summary>
        public static DamageChange Paid(float remaining, Func<bool> pay, Action<bool> settled = null) =>
            new DamageChange(remaining, pay ?? throw new ArgumentNullException(nameof(pay)), settled);
    }
}

namespace Volund.Control
{
    internal sealed class DamageDelivery
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal string Marker;
        internal bool StatusTick;
        internal CreditTag? Credit;
        internal long TickPlayer;
        internal float Floor;
        private int _stages;
        internal bool Applied;
        private bool _beganApply;
        internal bool BeginApply()
        {
            if (_beganApply) return false;
            _beganApply = true;
            return true;
        }
        internal bool PaymentAccepted;
        private System.Collections.Generic.List<ConsumerAction<bool>> _receipts;

        internal void Accepted(ConsumerAction<bool> receipt)
        {
            PaymentAccepted = true;
            if (receipt != null) (_receipts ??= new System.Collections.Generic.List<ConsumerAction<bool>>()).Add(receipt);
        }

        internal void Scaled(float amount)
        {
            if (PaymentAccepted && amount <= 0.1f) Applied = true;
        }

        internal void Settle(CallbackGuard guard, Action<string> warn)
        {
            var receipts = _receipts;
            _receipts = null;
            if (receipts == null) return;
            foreach (var receipt in receipts)
            {
                receipt.Notify(guard, Applied, out string error);
                if (error != null) warn("Damage settlement: " + error);
            }
        }
        internal bool Enter(DamageStage stage)
        {
            int bit = 1 << (int)stage;
            if ((_stages & bit) != 0) return false;
            _stages |= bit;
            return true;
        }
    }

    internal sealed class DamageRules
    {
        private sealed class Rule : IDisposable
        {
            internal ConsumerFunc<DamageCause, float, DamageChange> Callback;
            internal RankedSet<Rule> Set;
            internal CallbackGuard Guard;
            public void Dispose() => Guard.Defer(() => Set.Remove(this));
        }

        private readonly RankedSet<Rule> _early = new RankedSet<Rule>(), _final = new RankedSet<Rule>();
        private readonly RankedSet<Rule> _fall = new RankedSet<Rule>();
        private readonly CallbackGuard _guard;
        private readonly Action<string> _warn;

        internal DamageRules(CallbackGuard guard, Action<string> warn)
        {
            _guard = guard;
            _warn = warn;
        }

        internal IDisposable Add(Source source, DamageStage stage, Func<DamageCause, float, DamageChange> callback)
        {
            if (!source.IsValid) throw new ArgumentException("A damage rule needs a source.", nameof(source));
            var set = Set(stage);
            var rule = new Rule { Set = set, Guard = _guard, Callback = new ConsumerFunc<DamageCause,float,DamageChange>(callback) };
            _guard.DeferRegistration(() => { if (!set.Add(source, rule)) _warn("Duplicate damage rule " + source); });
            return rule;
        }

        private RankedSet<Rule> Set(DamageStage stage) => stage switch
        {
            DamageStage.Final => _final,
            DamageStage.FallBeforeShields => _fall,
            DamageStage.BeforeResistance => _early,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };

        internal float Run(DamageStage stage, DamageCause cause, float amount, Func<object, bool> owned, DamageDelivery delivery = null)
        {
            if (!owned(cause.Victim)) return 0;
            delivery ??= new DamageDelivery();
            if (!delivery.Enter(stage)) return 0;
            if (_guard.InCallback || _guard.ShutdownPending) return amount;
            foreach (var entry in Set(stage).Snapshot)
            {
                if (!(amount > 0)) break;
                if (!entry.Value.Callback.Call(_guard, cause, amount, owned, cause.Victim, out var change, out string error))
                    return _guard.ShutdownPending && owned(cause.Victim) ? amount : 0;
                if (error != null) { _warn(entry.Source + ": " + error); continue; }
                if (!change.Changes || !(change.Remaining >= 0) || float.IsInfinity(change.Remaining)) continue;
                if (change.Equipment != null)
                {
                    if (stage == DamageStage.BeforeResistance || change.Remaining >= amount ||
                        change.Equipment.Commit() != ItemResult.Ok) continue;
                    delivery.Accepted(null);
                    if (!owned(cause.Victim)) return 0;
                }
                if (change.Payment != null)
                {
                    if (stage == DamageStage.BeforeResistance || change.Remaining >= amount) continue;
                    bool proceed = change.Payment.Call(_guard, owned, cause.Victim, out bool paid, out error);
                    if (paid) delivery.Accepted(change.Settlement);
                    if (!proceed)
                    {
                        if (!_guard.ShutdownPending || !owned(cause.Victim)) return 0;
                        return paid ? change.Remaining : amount;
                    }
                    if (error != null) _warn(entry.Source + ": " + error);
                    if (!paid) continue;
                }
                amount = delivery.PaymentAccepted ? Math.Min(amount, change.Remaining) : change.Remaining;
            }
            return amount;
        }

        internal bool HasFallRules => _fall.Count != 0;

        internal void Clear() { _early.Clear(); _final.Clear(); _fall.Clear(); }
    }
}
