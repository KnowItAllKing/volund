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
        FallBeforeShields,
        /// <summary>On a routed hit, after resistance and armour, where the game takes fire, spirit and poison off the hit
        /// to feed the burning, spirit and poison effects. The amount is <see cref="DamageCause.Split"/>'s
        /// <see cref="DamageSplit.Total"/>. Each part is multiplied by the victim's damage-taken rate at the hit, which the
        /// effect's ticks may not match if the rate, wetness or tick timing change. Runs on the victim's owner once per
        /// routed hit with a positive part, before <see cref="Final"/> runs for the same hit. Never on a status tick or a
        /// TryDamage hit. A lowered amount lowers each part by the same fraction, and a part lowered to 0 starts or feeds
        /// no effect. The game still drops a first fire or spirit dose below its minimum tick, and a poison dose below
        /// <see cref="DamageSplit.PoisonRemaining"/>. A hit carrying a burning or poison status effect of its own starts
        /// or refreshes that effect before this stage, unless the victim's own damage modifiers make it immune to that
        /// effect's damage type; this stage cannot stop it. The stage is off, and its rules are kept and not called, while
        /// health is not usable or the <c>health</c> status lists a failure with <c>DependencyFailure.EntryId</c>
        /// <c>health.split</c>.</summary>
        BeforeStatusDamage
    }

    /// <summary>Fire, spirit and poison of a routed hit at <see cref="DamageStage.BeforeStatusDamage"/>, after resistance
    /// and armour and multiplied by the victim's damage-taken rate at the hit. Default at every other stage. A split you
    /// construct holds whatever you pass.</summary>
    public readonly struct DamageSplit
    {
        /// <summary>Fire the hit would add to the victim's burning effect, as left by earlier rules at this stage.</summary>
        public readonly float Fire;
        /// <summary>Spirit the hit would add to the victim's spirit effect, as left by earlier rules at this stage.</summary>
        public readonly float Spirit;
        /// <summary>Poison dose the hit would give the victim, as left by earlier rules at this stage.</summary>
        public readonly float Poison;
        /// <summary>What the running poison still has to deal, on the same scale, or 0 when none runs. The game drops a
        /// smaller dose and keeps the running poison, and an equal or larger dose replaces it. Payment does not change this
        /// value. Lowering the dose to exactly this value can round below it, so aim above it to keep a dose.</summary>
        public readonly float PoisonRemaining;
        /// <summary>Fire plus spirit plus poison: the amount the rule receives.</summary>
        public float Total => Fire + Spirit + Poison;

        /// <summary>Create a split for an off-game rule or test.</summary>
        public DamageSplit(float fire, float spirit, float poison, float poisonRemaining = 0)
        {
            Fire = fire;
            Spirit = spirit;
            Poison = poison;
            PoisonRemaining = poisonRemaining;
        }

        internal DamageSplit Scaled(float after, float total) =>
            new DamageSplit(Scale(Fire, after, total), Scale(Spirit, after, total), Scale(Poison, after, total), PoisonRemaining);

        internal static float Scale(float part, float after, float total) =>
            part == 0 ? 0 : (float)Math.Min((double)part * after / total, float.MaxValue);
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
        /// <summary>Issued by a supported status tick on its owner. False for a tick whose part of health is off, for example
        /// while the service's failures list <c>health.tick.wet</c>.</summary>
        public readonly bool IsStatusTick;
        /// <summary>An attackerless hit outside a status tick.</summary>
        public bool IsEnvironmental => !HasAttacker && !IsStatusTick;

        /// <summary>Skill carried by the hit, or empty. Empty in the game whenever damage credit is unavailable. Null on a
        /// default value.</summary>
        public readonly string Skill;
        /// <summary>Player ID attributed by the owner, or zero. Zero in the game whenever damage credit is unavailable.</summary>
        public readonly long CreditPlayerId;
        /// <summary>The hit's fire, spirit and poison at <see cref="DamageStage.BeforeStatusDamage"/>, as left by earlier
        /// rules at that stage. Default at every other stage.</summary>
        public readonly DamageSplit Split;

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

        private DamageCause(in DamageCause cause, DamageSplit split)
        {
            this = cause;
            Split = split;
        }

        /// <summary>Copy this cause with <paramref name="split"/>, for an off-game rule or test.</summary>
        public DamageCause WithSplit(DamageSplit split) => new DamageCause(this, split);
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

        /// <summary>Pay from worn item records after the rule callback returns, at Final, FallBeforeShields or
        /// BeforeStatusDamage. Ignored at BeforeResistance, when <paramref name="remaining"/> is not below the current
        /// amount, or when the edit does not commit. Ownership is checked again before and after the commit. At
        /// BeforeStatusDamage, a receipt reports whether the lowered parts reached the game's effect calls or every part was
        /// paid to 0.</summary>
        public static DamageChange PaidByEquipment(float remaining, EquipmentEdit edit) =>
            new DamageChange(remaining, null, equipment: edit ?? throw new ArgumentNullException(nameof(edit)));

        /// <summary>Leave the current amount for the next rule.</summary>
        public static DamageChange Keep => default;
        /// <summary>Replace positive incoming damage with a finite nonnegative amount. Zero absorbs the hit. Any other
        /// amount is ignored. After an earlier rule's debit was accepted for this hit, a replacement can only lower the damage.</summary>
        public static DamageChange Replace(float amount) => new DamageChange(amount, null);
        /// <summary>At Final, FallBeforeShields or BeforeStatusDamage, reduce damage after an accepted debit. Ignored,
        /// without calling <paramref name="pay"/>, at BeforeResistance or when <paramref name="remaining"/> is not below the
        /// current amount. <paramref name="settled"/> runs only after an accepted debit and reports whether the hit reached
        /// its write or was fully mitigated; false when one of Volund's own steps failed and the reduction was lost. At BeforeStatusDamage, <paramref name="settled"/> reports whether the lowered
        /// parts reached the game's effect calls or every part was paid to 0.</summary>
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
        internal DamageDelivery SplitPayment;
        private int _stages;
        internal bool Applied;
        private bool _beganApply;
        internal bool Ruling;
        internal bool Ended { get; private set; }
        internal bool InProgress => !Ended && (_beganApply || Ruling);
        internal bool BeginApply()
        {
            if (Ended || InProgress) return false;
            _beganApply = true;
            return true;
        }
        internal void EndUnbegun()
        {
            if (!InProgress) Ended = true;
        }
        internal bool PaymentAccepted;
        private System.Collections.Generic.List<(ConsumerAction<bool> Receipt, bool Lost)> _receipts;
        private int _stageFirst;

        internal void Accepted(ConsumerAction<bool> receipt)
        {
            PaymentAccepted = true;
            if (receipt != null) (_receipts ??= new System.Collections.Generic.List<(ConsumerAction<bool>, bool)>()).Add((receipt, false));
        }

        internal void BeginStage() => _stageFirst = _receipts?.Count ?? 0;

        /// <summary>The stage broke off and its gate hands back the amount from before it, so its payments bought nothing.</summary>
        internal void LoseStage()
        {
            if (_receipts == null) return;
            for (int i = _stageFirst; i < _receipts.Count; i++) _receipts[i] = (_receipts[i].Receipt, true);
        }

        internal void Scaled(float amount)
        {
            if (PaymentAccepted && amount <= 0.1f) Applied = true;
        }

        internal void Settle(CallbackGuard guard, Action<string> warn)
        {
            var receipts = _receipts;
            _receipts = null;
            Exception fault = null;
            if (receipts != null) foreach (var (receipt, lost) in receipts)
            {
                try
                {
                    receipt.Notify(guard, Applied && !lost, out string error);
                    if (error != null) warn("Damage settlement: " + error);
                }
                catch (Exception e) { fault ??= e; }
            }
            Ended = true;
            if (fault != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault).Throw();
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
        private readonly RankedSet<Rule> _fall = new RankedSet<Rule>(), _split = new RankedSet<Rule>();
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
            DamageStage.BeforeStatusDamage => _split,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };

        internal DamageSplit RunSplit(DamageCause cause, DamageSplit offered, Func<object, bool> owned, DamageDelivery delivery = null,
            DamageDelivery hit = null)
        {
            float total = offered.Total;
            float after = RunSplitTotal(cause, offered, owned, delivery, hit);
            return after == total ? offered : offered.Scaled(after, total);
        }

        internal float RunSplitTotal(DamageCause cause, DamageSplit offered, Func<object, bool> owned, DamageDelivery delivery,
            DamageDelivery hit = null) =>
            Run(DamageStage.BeforeStatusDamage, cause, offered.Total, owned, delivery, offered, hit);

        internal float Run(DamageStage stage, DamageCause cause, float amount, Func<object, bool> owned, DamageDelivery delivery = null,
            DamageSplit? offered = null, DamageDelivery hit = null)
        {
            float total = amount;
            if (!owned(cause.Victim)) return 0;
            delivery ??= new DamageDelivery();
            if (!delivery.Enter(stage)) return 0;
            if (_guard.InCallback || _guard.ShutdownPending) return amount;
            delivery.BeginStage();
            hit ??= delivery;
            hit.Ruling = true;
            try
            {
                foreach (var entry in Set(stage).Snapshot)
                {
                    if (!(amount > 0)) break;
                    var seen = offered.HasValue ? cause.WithSplit(amount == total ? offered.Value : offered.Value.Scaled(amount, total)) : cause;
                    float given = offered.HasValue ? seen.Split.Total : amount;
                    if (!entry.Value.Callback.Call(_guard, seen, given, owned, cause.Victim, out var change, out string error))
                        return _guard.ShutdownPending && owned(cause.Victim) ? amount : 0;
                    if (error != null) { _warn(entry.Source + ": " + error); continue; }
                    if (!change.Changes || !(change.Remaining >= 0) || float.IsInfinity(change.Remaining) || change.Remaining == given) continue;
                    if (change.Equipment != null)
                    {
                        if (stage == DamageStage.BeforeResistance || change.Remaining >= given ||
                            change.Equipment.Commit() != ItemResult.Ok) continue;
                        delivery.Accepted(null);
                        if (!owned(cause.Victim)) return 0;
                    }
                    if (change.Payment != null)
                    {
                        if (stage == DamageStage.BeforeResistance || change.Remaining >= given) continue;
                        bool open, paid = false;
                        try { open = change.Payment.Call<object>(_guard, null, null, out paid, out error); }
                        finally { if (paid) delivery.Accepted(change.Settlement); }
                        if (!owned(cause.Victim)) return 0;
                        if (!open) return paid ? change.Remaining : amount;
                        if (error != null) _warn(entry.Source + ": " + error);
                        if (!paid) continue;
                    }
                    amount = delivery.PaymentAccepted ? Math.Min(amount, change.Remaining) : change.Remaining;
                }
                return amount;
            }
            catch
            {
                delivery.LoseStage();
                throw;
            }
            finally { hit.Ruling = false; }
        }

        internal bool HasFallRules => _fall.Count != 0;
        internal bool HasSplitRules => _split.Count != 0;

        internal void Clear() { _early.Clear(); _final.Clear(); _fall.Clear(); _split.Clear(); }
    }
}
