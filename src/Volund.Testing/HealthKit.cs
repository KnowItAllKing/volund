using System;
using System.Collections.Generic;
using Volund.Control;

namespace Volund.Testing
{
    /// <summary>Drive one owner-local target through the same ranked rules and payment guard used in game.</summary>
    public sealed class HealthKit
    {
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object,DamageDelivery> _deliveries =
            new System.Runtime.CompilerServices.ConditionalWeakTable<object,DamageDelivery>();
        private readonly CallbackGuard _guard;
        private readonly DamageRules _rules;
        /// <summary>Warnings emitted by the guarded callbacks.</summary>
        public readonly List<string> Warnings = new List<string>();
        /// <summary>Whether the simulated local peer owns this object.</summary>
        public bool Owned = true;
        /// <summary>Whether the target still exists during damage or healing.</summary>
        public bool Exists = true;
        /// <summary>Current simulated hit points.</summary>
        public float Health { get; private set; }
        /// <summary>Maximum hit points of the simulated target.</summary>
        public float Maximum { get; }
        /// <summary>Source of the last accepted healing attempt.</summary>
        public Source LastHeal { get; private set; }

        /// <summary>Create a target at the supplied maximum health.</summary>
        public HealthKit(float health = 100) : this(null, health) { }

        /// <summary>Share the item session's callback guard when testing a debit backed by item records.</summary>
        public HealthKit(ItemsKit items, float health = 100)
        {
            Maximum = Health = health;
            _guard = items?.Session.Guard ?? new CallbackGuard(Warnings.Add);
            _rules = new DamageRules(_guard, Warnings.Add);
        }

        /// <summary>Register a damage rule for one stage and return its removal handle.</summary>
        public IDisposable Intercept(Source source, DamageStage stage, Func<DamageCause,float,DamageChange> rule) =>
            _rules.Add(source, stage, rule);

        private bool Ready(object subject) => ReferenceEquals(this, subject) && Owned && Exists && Health > 0;

        /// <summary>One incoming hit. Supply the retained fraction after base-game resistance/shields, or skip the early stage for a direct tick.</summary>
        public float Hit(string kind, float amount, float retained = 1, bool direct = false, object attacker = null, bool statusTick = false, object identity = null)
        {
            if (!Ready(this)) return 0;
            var delivery = identity == null ? new DamageDelivery() : _deliveries.GetValue(identity, _ => new DamageDelivery());
            var cause = new DamageCause(this, attacker, kind, 0, attacker != null, delivery.Id, statusTick: statusTick);
            if (!direct) amount = _rules.Run(DamageStage.BeforeResistance, cause, amount, Ready, delivery);
            if (!(amount > 0) || !Ready(this) || !delivery.BeginApply()) return 0;
            try
            {
                if (cause.IsFall)
                {
                    amount = _rules.Run(DamageStage.FallBeforeShields, cause, amount, Ready, delivery);
                }
                amount *= retained;
                if (!Ready(this)) return 0;
                delivery.Scaled(amount);
                if (amount <= 0.1f) return 0;
                amount = _rules.Run(DamageStage.Final, cause, amount, Ready, delivery);
                if (!Ready(this)) return 0;
                delivery.Applied = true;
                float before = Health;
                Health = Math.Max(0, before - amount);
                return before - Health;
            }
            finally
            {
                delivery.Settle(_guard, Warnings.Add);
            }
        }

        /// <summary>Apply healing with the requested scaling and payment. Returns the actual gain.</summary>
        public float TryHeal(float amount, Source cause, HealScaling scaling = HealScaling.Respect, float scale = 1, Func<float,bool> tryPay = null, float diverted = 0)
        {
            if (!Ready(this) || _guard.InCallback || !cause.IsValid || !(amount > 0) || float.IsInfinity(amount)) return 0;
            LastHeal = cause;
            float before = Health;
            var payment = tryPay == null ? null : ConsumerFunc<float,Source,bool>.Narrowed<float>(tryPay);
            float remaining = HealAdmission.BeforeDiversion(scaling, amount, amount * Math.Max(0, scale));
            remaining = Math.Max(0, remaining - diverted);
            float admitted = HealAdmission.Admit(before, Maximum, HealAdmission.Amount(scaling, amount, remaining),
                payment, cause, _guard, subject => Ready(subject) && Health == before, this, Warnings.Add);
            Health += admitted;
            return Math.Max(0, Health - before);
        }
    }
}
