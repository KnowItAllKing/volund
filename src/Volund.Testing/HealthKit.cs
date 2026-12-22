using System;
using System.Collections.Generic;
using Volund.Control;
using Volund.Contracts;

namespace Volund.Testing
{
    /// <summary>Drive one owner-local target through the same ranked rules and payment guard used in game.</summary>
    public sealed class HealthKit
    {
        private readonly DamageDeliveries<HealthKit,object> _deliveries = new DamageDeliveries<HealthKit,object>();
        private readonly CallbackGuard _guard;
        private readonly DamageRules _rules;
        private readonly HealthFloors _floors;
        private CreditLedger _ledger = new CreditLedger();
        private CreditSummary _summary = new CreditSummary();
        private byte[] _published;
        private double _realtime;
        internal abstract class Record
        {
            internal const string SummaryKey = CreditSummary.Key;
            private const string CorpseKey = CreditLedger.Key, DeathKey = "volund.health.death.v1";
            internal abstract double Elapsed { get; }
            internal abstract void UseOwnerLedger();
            protected abstract byte[] Read(string key);
            protected abstract void Write(string key, byte[] bytes);
            internal float Hp
            {
                get => Read("health") is byte[] bytes && bytes.Length == 4 ? BitConverter.ToSingle(bytes,0) : 100;
                set => Write("health",BitConverter.GetBytes(value));
            }
            internal byte[] Published
            {
                get => Read(SummaryKey);
                set => Write(SummaryKey,value);
            }
            internal abstract CreditSummary ReadSummary(double now);
            internal LethalHit Lethal
            {
                get
                {
                    var bytes = Read(DeathKey);
                    return bytes != null && LethalHit.TryRead(System.Text.Encoding.UTF8.GetString(bytes),out var hit) ? hit : default;
                }
                set => Write(DeathKey,System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant(
                    $"{value.HitId:N}|{value.Kind}|{value.AttackerId}|{value.ToolTier}|{value.Marker}")));
            }
            internal byte[] Corpse
            {
                get => Read(CorpseKey);
                set => Write(CorpseKey,value);
            }
        }
        private Record record;
        internal sealed class OwnerMemory
        {
            internal int Revision = -1;
            internal CreditLedger Ledger;
            internal CreditSummary Summary;
        }
        internal int OwnerRevision { get; private set; }
        internal void Attach(Record saved, OwnerMemory memory, int revision)
        {
            OwnerRevision = revision;
            record = saved;
            _realtime = saved.Elapsed;
            _lethal = saved.Lethal;
            _published = saved.Published;
            if (memory != null && memory.Revision == revision)
            {
                _ledger = memory.Ledger; _summary = memory.Summary;
            }
            else
            {
                TransferToNewOwner();
                if (memory != null) { memory.Revision = revision; memory.Ledger = _ledger; memory.Summary = _summary; }
            }
        }
        private LethalHit _lethal;
        internal Net.KillDelivery Delivery { get; set; }
        private readonly Dictionary<object,(string Name, bool Local)> players = new Dictionary<object,(string,bool)>();
        private readonly HashSet<string> attackerFlags = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>Name-keyed native attacker flags in the model.</summary>
        public IReadOnlyCollection<string> AttackerFlags => attackerFlags;
        /// <summary>Calls to the local player's native kill receiver in the model.</summary>
        public int LocalRegistrations { get; private set; }
        /// <summary>Routed native kill registrations for other players in the model.</summary>
        public int RemoteRegistrations { get; private set; }
        /// <summary>Include a named attacker in the simulated game's player list.</summary>
        public void AddPlayer(object body, string name, bool local) => players.Add(body, (name, local));

        /// <summary>Set false to model the game with damage credit unavailable: hits are not recorded, and a hit carrying a
        /// credit tag is refused and returns 0.</summary>
        public bool CreditEnabled { get; set; } = true;
        /// <summary>World timestamp supplied by the scenario.</summary>
        public double WorldTime { get; set; }
        /// <summary>Session key supplied for a simulated victim.</summary>
        public ObjectKey Victim { get; set; }
        /// <summary>Replicated player identity of the victim.</summary>
        public long VictimPlayerId { get; set; }
        /// <summary>Level of the simulated victim at the next death.</summary>
        public int VictimLevel { get; set; } = 1;
        /// <summary>Whether the simulated victim is tamed.</summary>
        public bool VictimTamed { get; set; }
        /// <summary>Prefab hash of the simulated victim.</summary>
        public int Prefab { get; set; }
        /// <summary>Position of the simulated victim.</summary>
        public System.Numerics.Vector3 Position { get; set; }
        /// <summary>Number of times this owner changed its published summary, clearing it included.</summary>
        public int Writes { get; private set; }

        private CreditLedger OwnerLedger
        {
            get { record?.UseOwnerLedger(); return _ledger; }
        }
        /// <summary>Read the synchronous owner report or this machine's frozen corpse copy.</summary>
        public KillReport Kill => record?.Corpse is byte[] frozen ? CreditLedger.Decode(frozen).Report(record.Lethal)
            : Owned && _lethal.HitId != Guid.Empty ? OwnerLedger.Report(_lethal) : null;
        /// <summary>Append contributions to the supplied list. Unlike the game, a null list throws.</summary>
        public int ReadContributions(List<Contribution> into)
        {
            if (record?.Corpse is byte[] frozen) return CreditLedger.Decode(frozen).Read(into);
            if (Owned) return OwnerLedger.Read(into);
            return ReplicatedSummary().Read(into);
        }
        private CreditSummary ReplicatedSummary() => record?.ReadSummary(WorldTime) ?? CreditSummary.Decode(_published,WorldTime);
        internal byte[] Frozen() => Kill == null ? null : CreditLedger.EncodeFrozen(Kill);
        /// <summary>Register an owner health floor. Each peer asks <paramref name="applies"/> once for each creature object,
        /// when the floor is registered (for creatures already loaded) or when the creature loads, and keeps the answer for
        /// that object's loaded life, including after its ownership moves. A later change on the creature is not seen until
        /// a floor on that peer is registered or disposed, or the creature loads again as a new object. After changing what
        /// the predicate reads, dispose the floor and register it again.</summary>
        public IDisposable Floor(Source source, Predicate<object> applies, float minimum) => _floors.Add(source, applies, minimum);

        /// <summary>Supply the observed result of an effect application. Rejection preserves existing credit.</summary>
        public void ApplyEffect(int hash, long playerId, bool accepted)
            => ObserveEffect(hash,playerId,CreditEffectChange.HitAdd,accepted);

        /// <summary>Attribute the observed native result. Poison compares its dose and remaining damage after application.
        /// The kit keeps the 16 latest appliers and drops the oldest; the game first drops appliers of effects that are no
        /// longer active.</summary>
        public void ObserveEffect(int hash,long playerId,CreditEffectChange change,bool present,float dose=0,float remaining=0)
        {
            var applier = StatusCredit.Applier(change,present,playerId,dose,remaining);
            if (!applier.HasValue || !CreditEnabled || !Ready(this)) return;
            OwnerLedger.AppliedEffect(hash, applier.Value, WorldTime);
            _summary.Effect(hash,applier.Value,WorldTime);
            Flush();
        }
        /// <summary>Record zero-damage movement with an optional contributing object.</summary>
        public bool RecordContribution(CreditTag tag, ObjectKey contributor = default)
        {
            if (!CreditEnabled || _guard.InCallback || _guard.ShutdownPending || !Ready(this) || !tag.Fits) return false;
            OwnerLedger.Add(tag.PlayerId, contributor, ContributionKind.Displacement, tag.Key, tag.Marker, "", WorldTime, 0);
            _summary.Add(tag.PlayerId,ContributionKind.Displacement,WorldTime,0);
            Flush();
            return true;
        }
        /// <summary>Advance the publication timer independently of world-clock corrections. On a body in a
        /// <see cref="NetKit"/> the timer follows the kit's clock and <paramref name="seconds"/> is ignored.</summary>
        public void Advance(double seconds)
        {
            if (!(seconds >= 0) || double.IsInfinity(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
            _realtime = record?.Elapsed ?? _realtime + seconds;
            _floors.RetryPending();
            Flush();
        }
        private void Flush()
        {
            if (Owned && Publish(_summary,WorldTime,_realtime,record,ref _published)) Writes++;
        }
        internal static bool Publish(CreditSummary summary, double now, double elapsed, Record target, ref byte[] previous)
        {
            summary.Expire(now);
            if (!summary.Due(elapsed)) return false;
            var next = summary.Encode(now);
            bool changed = !next.AsSpan().SequenceEqual(target != null ? target.Published : previous);
            if (changed && target != null) target.Published = next;
            previous = next;
            summary.Published(elapsed);
            return changed;
        }
        /// <summary>Rebuild the owner memory, as a new owner would, from the last published summary this kit holds.</summary>
        public void TransferToNewOwner()
        {
            _ledger = new CreditLedger();
            _summary = ReplicatedSummary();
            _summary.Inherit(_ledger);
        }
        /// <summary>Warnings emitted by the guarded callbacks.</summary>
        public readonly List<string> Warnings = new List<string>();
        /// <summary>Whether the simulated local peer owns this object.</summary>
        public bool Owned = true;
        /// <summary>Whether the target still exists during damage or healing.</summary>
        public bool Exists = true;
        /// <summary>Current simulated hit points.</summary>
        public float Health
        {
            get => record?.Hp ?? localHealth;
            private set { localHealth = value; if (record != null) record.Hp = value; }
        }
        private float localHealth;
        /// <summary>Maximum hit points of the simulated target.</summary>
        public float Maximum { get; set; }
        /// <summary>Source of the last heal that passed the target and amount checks. It is set even when the payment
        /// refuses or nothing is restored.</summary>
        public Source LastHeal { get; private set; }

        /// <summary>Create a target at the supplied maximum health.</summary>
        public HealthKit(float health = 100) : this(null, health) { }

        /// <summary>Share the item session's callback guard when testing a debit backed by item records.</summary>
        public HealthKit(ItemsKit items, float health = 100) : this(health, items?.Session.Guard) { }

        internal HealthKit(float health, CallbackGuard guard)
        {
            Maximum = Health = health;
            _guard = guard ?? new CallbackGuard(Warnings.Add);
            _rules = new DamageRules(_guard, Warnings.Add);
            _floors = new HealthFloors(_guard, Warnings.Add);
            _floors.Remember(this, s => ReferenceEquals(this,s) && Exists);
        }

        /// <summary>Register a damage rule for one stage and return its removal handle. A second rule with the same source
        /// at the same stage is ignored with a warning.</summary>
        public IDisposable Intercept(Source source, DamageStage stage, Func<DamageCause,float,DamageChange> rule) =>
            _rules.Add(source, stage, rule);

        private bool Ready(object subject) => ReferenceEquals(this, subject) && Owned && Exists && Health > 0;

        /// <summary>One incoming hit. Supply the retained fraction after base-game resistance/shields, or skip the early stage for a direct tick.
        /// The same <paramref name="identity"/> stands for the same hit object: while its hit runs, another call with it does
        /// nothing, and once that hit has ended the next call is a new hit with a new ID, as in the game.</summary>
        public float Hit(string kind, float amount, float retained = 1, bool direct = false, object attacker = null, bool statusTick = false, object identity = null)
        {
            return HitWithCredit(kind, amount, null, retained, direct, attacker, statusTick, identity);
        }

        /// <summary>Simulate a hit with the attacker's observed player ID and the status effect hash when applicable. Only
        /// <paramref name="attacker"/> gives the hit an attacker; <paramref name="contributor"/> only sets the recorded
        /// contributor key. The same <paramref name="identity"/> is handled as by <see cref="Hit"/>.</summary>
        public float HitWithCredit(string kind, float amount, CreditTag? credit, float retained = 1, bool direct = false,
            object attacker = null, bool statusTick = false, object identity = null, long attackerPlayerId = 0,
            ObjectKey contributor = default, string skill = "", int effect = 0)
        {
            if (!Ready(this) || credit.HasValue && (!CreditEnabled || !credit.Value.Fits) || !CreditLedger.Fits(skill, 32)) return 0;
            if (_floors.Any) _floors.Minimum(this, Ready);
            if (!Ready(this)) return 0;
            var delivery = identity == null ? new DamageDelivery() : _deliveries.Next(this, identity);
            if (delivery.InProgress) return 0;
            long player = credit?.PlayerId ?? (statusTick && CreditEnabled ? OwnerLedger.Applier(effect) : attackerPlayerId);
            var cause = new DamageCause(this, attacker, kind, 0, attacker != null, delivery.Id, null, statusTick,
                CreditEnabled ? skill : "", CreditEnabled ? player : 0);
            if (!direct && attacker != null && players.TryGetValue(attacker, out var named)) attackerFlags.Add(named.Name);
            if (!direct) amount = _rules.Run(DamageStage.BeforeResistance, cause, amount, Ready, delivery);
            if (!(amount > 0) || !Ready(this) || !delivery.BeginApply())
            {
                delivery.EndUnbegun();
                if (delivery.Ended) delivery.SplitPayment = null;
                return 0;
            }
            try
            {
                if (cause.IsFall)
                {
                    amount = _rules.Run(DamageStage.FallBeforeShields, cause, amount, Ready, delivery);
                    amount = Limit(amount, out _);
                }
                amount *= retained;
                if (!Ready(this)) return 0;
                delivery.Scaled(amount);
                if (amount <= 0.1f) return 0;
                amount = _rules.Run(DamageStage.Final, cause, amount, Ready, delivery);
                amount = Limit(amount, out var minimum);
                if (!Ready(this)) return 0;
                delivery.Applied = true;
                float before = Health;
                Health = Math.Max(minimum, before - amount);
                if (before > 0 && Health == 0)
                {
                    foreach (var registered in players.Values)
                    {
                        if (!attackerFlags.Contains(registered.Name)) continue;
                        if (registered.Local) LocalRegistrations++;
                        else RemoteRegistrations++;
                    }
                }
                if (CreditEnabled && Health < before)
                {
                    var path = StatusCredit.Kind(statusTick,cause.IsFall,attacker != null,credit.HasValue);
                    OwnerLedger.Add(player, contributor, path, credit?.Key ?? "", credit?.Marker ?? "", skill, WorldTime, before - Health);
                    _summary.Add(player,path,WorldTime,before-Health);
                    if (Health == 0)
                    {
                        LethalHit.TryRead($"{delivery.Id:N}|{kind}|{contributor.User}:{contributor.Id}|0|", out _lethal);
                        _ledger.Freeze(delivery.Id, Victim, Prefab, VictimPlayerId, WorldTime, Position,
                            (VictimLevel, Maximum, VictimTamed));
                        if (record != null) record.Lethal = _lethal;
                        Delivery?.Submit(Kill);
                        _summary.Clear();
                    }
                    Flush();
                }
                return before - Health;
            }
            finally
            {
                delivery.SplitPayment = null;
                delivery.Settle(_guard, Warnings.Add);
            }
        }

        /// <summary>Run <see cref="DamageStage.BeforeStatusDamage"/> once for a routed hit whose fire, spirit and poison
        /// are <paramref name="offered"/>, already after resistance, armour and the damage-taken rate. Returns the parts after
        /// the rules, on the scale of <paramref name="offered"/>, with <see cref="DamageSplit.PoisonRemaining"/> unchanged,
        /// or default when the target is not ready before or after the rules. The game's burning, spirit and poison calls
        /// receive each part divided by the victim's damage-taken rate, capped at <see cref="float.MaxValue"/>. The cause is built as <see cref="HitWithCredit"/>
        /// builds it. A split and the next <see cref="Hit"/> with the same <paramref name="identity"/> are one hit with one ID,
        /// each with its own payment, as in the game. A second split before that hit has ended offers nothing; one after it
        /// belongs to a new hit. An offer with no fire, spirit or poison returns
        /// at once and runs no rule, so a later split for the same identity still runs, as in the game. Receipts settle when
        /// this call returns and report true when the target is still ready after the rules, so the kit cannot model a
        /// change of owner during the hit's <see cref="DamageStage.Final"/>, which in game settles a partly paid receipt
        /// false. The kit models no effect and no tick. Throws <see cref="ArgumentOutOfRangeException"/> for a negative or
        /// non-finite part or remainder.</summary>
        public DamageSplit SplitHit(string kind, DamageSplit offered, object attacker = null, CreditTag? credit = null,
            long attackerPlayerId = 0, string skill = "", object identity = null)
        {
            foreach (float part in new[] { offered.Fire, offered.Spirit, offered.Poison, offered.PoisonRemaining })
                if (!(part >= 0) || float.IsInfinity(part)) throw new ArgumentOutOfRangeException(nameof(offered));
            if (!Ready(this) || credit.HasValue && (!CreditEnabled || !credit.Value.Fits) || !CreditLedger.Fits(skill, 32)) return default;
            if (!(offered.Total > 0)) return offered;
            var delivery = identity == null ? new DamageDelivery() : _deliveries.Next(this, identity);
            var payment = delivery.SplitPayment ??= new DamageDelivery();
            long player = credit?.PlayerId ?? attackerPlayerId;
            var cause = new DamageCause(this, attacker, kind, 0, attacker != null, delivery.Id, null, false,
                CreditEnabled ? skill : "", CreditEnabled ? player : 0);
            try
            {
                var after = _rules.RunSplit(cause, offered, Ready, payment, delivery);
                if (!Ready(this)) return default;
                payment.Applied = true;
                return after;
            }
            finally
            {
                payment.Settle(_guard, Warnings.Add);
            }
        }

        private float Limit(float amount, out float minimum)
        {
            minimum = Math.Min(Health, _floors.Minimum(this, Ready));
            return minimum > 0 ? Math.Min(amount, Health - minimum) : amount;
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
