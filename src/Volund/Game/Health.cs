using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Volund.Control;
using Volund.Game;
using Volund.Registry;
using D = Volund.Registry.Dependencies.HealthDependencies;
using M = Volund.Registry.Dependencies.MotionDependencies;

namespace Volund
{
    /// <summary>Unavailable permits a native fallback. Submitted includes a game call which threw after entry.</summary>
    public enum HealthSubmission
    {
        /// <summary>Volund could not provide health services before the native call. The caller may use its fallback.</summary>
        Unavailable,
        /// <summary>The request failed its eligibility checks.</summary>
        Refused,
        /// <summary>The request entered the ordinary game path. When the call answers false, or a heal restored less than
        /// expected, the game's call may have thrown: that costs only this call, and the service stays on. It does not say
        /// whether the damage landed, so do not send the hit again on the strength of it: a repeat is a second hit.</summary>
        Submitted,
        /// <summary>The credit source, marker or hit skill is too long or not valid text. The GUID and name together
        /// (with '/' and '%' counted as three bytes) and the marker each take at most 64 UTF-8 bytes, the skill 32.</summary>
        CreditTooLarge
    }

    /// <summary>Damage and healing on a character owned by this machine. Call on the game thread.</summary>
    public static partial class Health
    {
        private static bool _installed;
        /// <summary>Whether owner health hooks are installed and usable. Check before submitting to choose a vanilla fallback.</summary>
        public static bool Installed => _installed && Api.IsUsable(ServiceNames.Health);
        private const string DeathKey = "volund.health.death.v1";
        private static readonly DamageRules Rules = new DamageRules(Callbacks.Guard, VolundPlugin.Warn);
        private static readonly LethalMarkers Markers = new LethalMarkers(VolundPlugin.Warn);
        private static readonly GameField<Character,ZNetView> View = Bind.Field<Character,ZNetView>(M.NView);
        private static readonly GameMethod<Func<ZNetView,bool>> Valid = Bind.Method<Func<ZNetView,bool>>(M.ZNetViewIsValid);
        private static readonly GameMethod<Func<ZNetView,bool>> Owner = Bind.Method<Func<ZNetView,bool>>(M.ZNetViewIsOwner);
        private static readonly GameMethod<Func<Character,bool>> Dead = Bind.Method<Func<Character,bool>>(M.IsDead);
        private static readonly GameMethod<Func<Character,float>> Hp = Bind.Method<Func<Character,float>>(D.HealthValue);
        private static readonly GameMethod<Action<Character,float,bool>> Heal = Bind.Method<Action<Character,float,bool>>(D.Heal);
        private static readonly GameMethod<Action<Character,HitData,bool,bool,HitData.DamageModifier>> Apply =
            Bind.Method<Action<Character,HitData,bool,bool,HitData.DamageModifier>>(D.Apply);
        private static readonly GameField<HitData,HitData.HitType> Kind = Bind.Field<HitData,HitData.HitType>(D.Kind);
        private static readonly GameField<HitData,short> Tier = Bind.Field<HitData,short>(D.Tier);
        private static readonly GameField<HitData,ZDOID> AttackerId = Bind.Field<HitData,ZDOID>(D.AttackerId);
        private static readonly GameMethod<Func<HitData,Character>> Attacker = Bind.Method<Func<HitData,Character>>(D.Attacker);
        private static readonly GameMethod<Func<HitData,bool>> HaveAttacker = Bind.Method<Func<HitData,bool>>(D.HaveAttacker);
        private static readonly GameField<HitData,HitData.DamageTypes> Channels = Bind.Field<HitData,HitData.DamageTypes>(D.Channels);
        private delegate string FormatId(ref ZDOID id);
        private static readonly GameMethod<FormatId> IdText = Bind.Method<FormatId>(D.FormatId);
        private delegate float TypedTotal(ref HitData.DamageTypes damage);
        private delegate void Scale(ref HitData.DamageTypes damage, float factor);
        private static readonly GameMethod<TypedTotal> Total = Bind.Method<TypedTotal>(D.TypedTotal);
        private static readonly GameMethod<Scale> Multiply = Bind.Method<Scale>(D.Scale);
        private static readonly GameMethod<Func<ZNetView,ZDO>> Zdo = Bind.Method<Func<ZNetView,ZDO>>(D.GetZdo);
        private static readonly GameMethod<Action<ZDO,string,string>> Write = Bind.Method<Action<ZDO,string,string>>(D.Write);
        private static readonly GameMethod<Func<ZDO,string,string,string>> Read = Bind.Method<Func<ZDO,string,string,string>>(D.Read);

        private static bool Present(ZNetView view) => view && Valid.Call(view);
        private static bool Owned(ZNetView view) => Present(view) && Owner.Call(view);
        private static bool Owned(object subject) => subject is Character c && c && Owned(View.Get(c));
        private static bool Ready(object subject) => Owned(subject) && !Dead.Call((Character)subject) && Hp.Call((Character)subject) > 0;
        private static readonly DamageDeliveries<Character,HitData> Deliveries = new DamageDeliveries<Character,HitData>();

        private static DamageDelivery Delivery(Character c, HitData hit) => Deliveries.Get(c, hit);

        private static DamageCause Cause(Character c, HitData hit, DamageDelivery delivery)
        {
            var attacker = Attacker.Call(hit);
            var cause = new DamageCause(c, attacker, Kind.Get(hit).ToString(), Tier.Get(hit), HaveAttacker.Call(hit), delivery.Id, delivery.Marker, delivery.StatusTick);
            return ServiceGate.Run(ServiceNames.DamageCredit, "reading the hit skill and credit", () =>
                new DamageCause(c, attacker, cause.Kind, cause.ToolTier, cause.HasAttacker, delivery.Id, delivery.Marker,
                    delivery.StatusTick, HitSkill(hit), CreditPlayer(hit, delivery)), cause);
        }

        /// <summary>Register an owner-side damage rule until disposal. Source priority and ordinal key determine its order.
        /// A second rule with the same source at the same stage is ignored with a warning. Registered inside a Volund
        /// callback, the rule takes effect when the callback returns.</summary>
        public static IDisposable Intercept(Source source, DamageStage stage, Func<DamageCause,float,DamageChange> rule) =>
            Rules.Add(source, stage, rule);

        private static readonly GameMethod<Action<Character,HitData>> RoutedHit = Bind.Method<Action<Character,HitData>>(D.Damage);

        /// <summary>Route an owned hit through the ordinary damage RPC.</summary>
        public static bool TryHit(Character target, HitData hit) => TryHit(target, hit, out _);

        /// <summary>Route an owned hit through the ordinary damage RPC. Returns true when the game call returned normally;
        /// <paramref name="status"/> is <see cref="HealthSubmission.Submitted"/> once the game was called, even if that call
        /// threw. An exception from the game or another mod costs that hit and leaves the service on. False with Submitted
        /// does not say whether the damage landed, so do not send the hit again on the strength of it.</summary>
        public static bool TryHit(Character target, HitData hit, out HealthSubmission status) =>
            Submit(target, hit, null, true, out status);

        /// <summary>Apply direct damage with an optional lethal-hit marker. A marker that is not well-formed text is replaced
        /// by an empty marker; the first one in a session logs a warning. Once the call has ended, the same
        /// <see cref="HitData"/> can be applied again: it is then a new hit with a new <see cref="DamageCause.HitId"/>, and it
        /// carries whatever the game and the rules changed in it the first time.</summary>
        public static bool TryDamage(Character target, HitData hit, string marker = null) =>
            TryDamage(target, hit, marker, out _);

        /// <summary>Apply owned direct damage. Returns true when the game call returned normally; <paramref name="status"/>
        /// is <see cref="HealthSubmission.Submitted"/> once the game was called, even if that call threw. An exception from
        /// the game or another mod costs that hit and leaves the service on. False with Submitted does not say whether the
        /// damage landed, so do not send the hit again on the strength of it. A marker that is not well-formed text is
        /// replaced by an empty marker; the first one in a session logs a warning. Once the call has ended, the same
        /// <see cref="HitData"/> can be applied again: it is then a new hit with a new <see cref="DamageCause.HitId"/>, and it
        /// carries whatever the game and the rules changed in it the first time.</summary>
        public static bool TryDamage(Character target, HitData hit, string marker, out HealthSubmission status) =>
            Submit(target, hit, marker, false, out status);

        private static bool Submit(Character target, HitData hit, string marker, bool routed, out HealthSubmission status, CreditTag? credit = null)
        {
            var outcome = HealthSubmission.Unavailable;
            bool ok = Installed && ServiceGate.Run(ServiceNames.Health, "submitting owned damage", () =>
            {
                if (hit == null || Callbacks.Guard.InCallback || Callbacks.Guard.ShutdownPending || !Ready(target))
                {
                    outcome = HealthSubmission.Refused;
                    return false;
                }
                if (routed)
                {
                    var send = RoutedHit.Call;
                    outcome = HealthSubmission.Submitted;
                    var previous = routedCredit;
                    routedCredit = credit.HasValue ? (target, credit) : default;
                    try { return HealthBoundary.Submit(Deliveries, target, hit, "Character.Damage", () => send(target, hit)); }
                    finally { routedCredit = previous; }
                }
                var apply = Apply.Call;
                var delivery = Deliveries.Next(target, hit);
                if (!delivery.InProgress)
                {
                    delivery.Marker = Markers.Accept(marker);
                    delivery.Credit = credit;
                }
                outcome = HealthSubmission.Submitted;
                return HealthBoundary.Submit(Deliveries, target, hit, "Character.ApplyDamage",
                    () => apply(target, hit, false, false, HitData.DamageModifier.Normal));
            }, false);
            status = outcome;
            return ok;
        }

        private sealed class HealRequest
        {
            internal Character Target;
            internal Source Cause;
            internal float Amount;
            internal HealScaling Scaling;
            internal bool Used;
            internal ConsumerFunc<float,Source,bool> Payment;
        }
        [ThreadStatic] private static HealRequest pendingHeal;
        [ThreadStatic] private static HealRequest currentHeal;

        /// <summary>Cause of an active Volund heal while the game's Heal method executes.</summary>
        public static Source HealingCause => currentHeal?.Cause ?? default;

        /// <summary>Return HP restored. <paramref name="tryPay"/>, if given, is asked inside the ordinary healing path with
        /// the capped gain, and only when that gain is above zero; returning false cancels the heal. If Volund's heal hook
        /// fails, the game heals its own amount without asking <paramref name="tryPay"/>.</summary>
        public static float TryHeal(Character target, float amount, Source cause, HealScaling scaling = HealScaling.Respect, bool showText = false,
            Func<float,bool> tryPay = null) => TryHeal(target, amount, cause, out _, scaling, showText, tryPay);

        /// <summary>Return observed HP gain and distinguish an unavailable provider from a refused heal.
        /// <see cref="HealthSubmission.Submitted"/> can come with a gain of 0, for example when the payment refuses or the
        /// target is at full health. An exception from the game or another mod costs that heal and leaves the service on;
        /// the gain is what the target really gained, also when its owner changed during the heal. If <paramref name="tryPay"/> had accepted before such an exception, it
        /// has paid: a gain of 0 with Submitted is the sign to give the payment back.</summary>
        public static float TryHeal(Character target, float amount, Source cause, out HealthSubmission status,
            HealScaling scaling = HealScaling.Respect, bool showText = false, Func<float,bool> tryPay = null)
        {
            status = HealthSubmission.Unavailable;
            if (!Installed) return 0;
            var outcome = HealthSubmission.Unavailable;
            var payment = tryPay == null ? null : ConsumerFunc<float,Source,bool>.Narrowed<float>(tryPay);
            float gained = ServiceGate.Run(ServiceNames.Health, "healing an owned character", () =>
            {
                if (!cause.IsValid || !(amount > 0) || float.IsInfinity(amount) || Callbacks.Guard.InCallback ||
                    Callbacks.Guard.ShutdownPending || !Ready(target))
                {
                    outcome = HealthSubmission.Refused;
                    return 0f;
                }
                var heal = Heal.Call;
                float before = Hp.Call(target);
                var previous = pendingHeal;
                pendingHeal = new HealRequest { Target = target, Cause = cause, Amount = amount, Scaling = scaling, Payment = payment };
                try
                {
                    outcome = HealthSubmission.Submitted;
                    GameCalls.Try(ServiceNames.Health, "Character.Heal", () => heal(target, amount, showText));
                }
                finally { pendingHeal = previous; }
                return target && Present(View.Get(target)) ? Math.Max(0, Hp.Call(target) - before) : 0f;
            }, 0f);
            status = outcome;
            return gained;
        }

        private static void BeginHeal(Character __instance, out HealRequest __state)
        {
            __state = currentHeal;
            var request = pendingHeal;
            pendingHeal = currentHeal = null;
            try { if (request?.Target == __instance) currentHeal = request; }
            catch (Exception e) { HealthBoundary.Fault("beginning a heal", e); }
        }

        private static void EndHeal(HealRequest __state) => currentHeal = __state;

        private static readonly GameField<Character,float> LastHealth = Bind.Field<Character,float>(D.LastHealth);
        private static readonly GameMethod<Func<Character,float>> MaxHp = Bind.Method<Func<Character,float>>(D.MaxHp);

        private static void BeforeDiversion(Character __instance, ref float hp)
        {
            try
            {
                if (Installed && currentHeal != null && ReferenceEquals(currentHeal.Target, __instance))
                    hp = HealAdmission.BeforeDiversion(currentHeal.Scaling, currentHeal.Amount, hp);
            }
            catch (Exception e) { HealthBoundary.Fault("scaling a heal", e); }
        }

        private static float AdmitHeal(float scaled, Character target, float before)
        {
            try
            {
                var request = currentHeal;
                if (request == null || !ReferenceEquals(request.Target, target)) return scaled;
                if (request.Used || Callbacks.Guard.InCallback) return 0;
                request.Used = true;
                return HealthBoundary.AdmitHeal(scaled, () =>
                    HealAdmission.Admit(before, MaxHp.Call(target), HealAdmission.Amount(request.Scaling, request.Amount, scaled),
                        request.Payment, request.Cause, Callbacks.Guard, c => Ready(c) && Hp.Call((Character)c) == before,
                        target, VolundPlugin.Warn, health => RememberHealth(target, health)));
            }
            catch (Exception e)
            {
                HealthBoundary.Fault("admitting a heal", e);
                return scaled;
            }
        }

        private static IEnumerable<CodeInstruction> HealIL(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            return Rewrite(instructions, D.RpcHeal, code => RewriteHeal(code, generator));
        }

        private static List<CodeInstruction> RewriteHeal(List<CodeInstruction> code, ILGenerator generator)
        {
            int first = Anchor(code, D.MaxHp) - 4;
            if (code[first].opcode != OpCodes.Ldloc_0 || code[first + 1].opcode != OpCodes.Ldarg_2 ||
                code[first + 2].opcode != OpCodes.Add)
                throw new InvalidOperationException("health.rpcheal: expected current health plus the heal amount.");
            var start = new CodeInstruction(OpCodes.Ldarg_2).MoveLabelsFrom(code[first]);
            Label proceed = generator.DefineLabel();
            AddLabel(code[first], proceed);
            code.InsertRange(first, new[] { start, new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldloc_0),
                CodeInstruction.Call(typeof(Health), nameof(AdmitHeal)), new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Starg_S, (byte)2), new CodeInstruction(OpCodes.Ldc_R4, 0f),
                new CodeInstruction(OpCodes.Bgt, proceed), new CodeInstruction(OpCodes.Ret) });
            return code;
        }

        private static MethodInfo Patch(string name) => typeof(Health).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
        internal static void Install()
        {
            _ = RoutedHit.Call;
            _ = Apply.Call;
            var s = ServiceCatalog.Health;
            s_floorsInstalled = D.LoadedCharacters.Resolved != null &&
                Hooks.Postfix(s, D.CharacterAwake, Patch(nameof(CharacterLoaded)),
                    failure: e => SwitchFloorsOff("installing the character load hook", e)) != null;
            InstallPart(s, D.Stats, nameof(StatsIL));
            InstallPart(s, D.Wet, nameof(WetIL));
            InstallPart(s, D.Poison, nameof(PoisonIL));
            InstallPart(s, D.Burning, nameof(BurningIL));
            InstallPart(s, D.Smoke, nameof(SmokeIL));
            Hooks.Prefix(s, D.RpcDamage, Patch(nameof(DecodeStatus)), Priority.First);
            Hooks.Transpiler(s, D.RpcDamage, Patch(nameof(EarlyIL)));
            InstallRoutedEnd(s);
            Hooks.Prefix(s, D.Apply, Patch(nameof(BeginApply)), Priority.First);
            Hooks.Prefix(s, D.Apply, Patch(nameof(FallPrefix)), Priority.Normal);
            Hooks.Transpiler(s, D.Apply, Patch(nameof(FinalIL)));
            Hooks.Finalizer(s, D.Apply, Patch(nameof(EndApply)));
            Hooks.Postfix(s, D.SetHealth, Patch(nameof(ClearOnRecovery)));
            Hooks.Postfix(s, D.CharacterRagdoll, Patch(nameof(RagdollCreated)));
            Hooks.Postfix(s, D.HumanoidRagdoll, Patch(nameof(RagdollCreated)));
            if (!Application.isBatchMode) InstallTomb(s);
            Hooks.Prefix(s, D.Heal, Patch(nameof(BeginHeal)), Priority.First);
            Hooks.Finalizer(s, D.Heal, Patch(nameof(EndHeal)));
            Hooks.Prefix(s, D.RpcHeal, Patch(nameof(BeforeDiversion)), Priority.High - 1);
            Hooks.Transpiler(s, D.RpcHeal, Patch(nameof(HealIL)));
            _installed = Api.IsUsable(ServiceNames.Health);
        }
        private static void InstallPart(Service s, MethodDependency part, string rewrite) => Hooks.Transpiler(s, part, Patch(rewrite),
            e => Checking.HealthRewrite.SwitchOff(part.Id, "installing the hook on " + part.Id, e));
        private static void InstallTomb(Service s)
        {
            try { _ = TombSetup.Call; }
            catch (Exception e)
            {
                Checking.HealthRewrite.SwitchOff(D.Tomb.Id, "finding the tombstone's setup", e);
                return;
            }
            InstallPart(s, D.Tomb, nameof(TombIL));
        }
        internal static void Shutdown() { RemoveSplitBeforeItsCheckpoint(); _installed = false; s_floorsInstalled = false; Rules.Clear(); Floors.Clear(); ResetCredit(); }

        private static readonly GameMethod<Func<Character,bool>> DebugFlying = Bind.Method<Func<Character,bool>>(M.IsDebugFlying);
        private static readonly GameMethod<Func<Character,bool>> Teleporting = Bind.Method<Func<Character,bool>>(M.IsTeleporting);
        private static readonly GameMethod<Func<Character,bool>> Cutscene = Bind.Method<Func<Character,bool>>(M.InCutscene);
        private delegate bool IsCinematicPlaying();
        private static readonly GameMethod<IsCinematicPlaying> Cinematic = Bind.Method<IsCinematicPlaying>(D.Cinematic);
        private static bool BeginApply(Character __instance, HitData hit, out DamageDelivery __state)
        {
            __state = null;
            if (!Installed || hit == null) return true;
            try
            {
                var delivery = Deliveries.Next(__instance, hit);
                if (!delivery.BeginApply()) return false;
                __state = delivery;
                ObserveFloors(__instance);
            }
            catch (Exception e) { HealthBoundary.Fault("beginning a hit", e); }
            return true;
        }

        private static void EndApply(DamageDelivery __state)
        {
            if (__state == null) return;
            try { __state.Settle(Callbacks.Guard, VolundPlugin.Warn); }
            catch (Exception e) { HealthBoundary.Fault("settling a hit", e); }
        }

        private static bool FallPrefix(Character __instance, HitData hit, bool __runOriginal) => !__runOriginal || !Installed || (!Rules.HasFallRules && !Floors.Any) ||
            ServiceGate.Run(ServiceNames.Health, "applying fall protection before shields", () =>
            {
                if (hit == null || Kind.Get(hit) != HitData.HitType.Fall) return true;
                if (!Ready(__instance)) return !Rules.HasFallRules;
                if (DebugFlying.Call(__instance) || Teleporting.Call(__instance) || Cutscene.Call(__instance) || Cinematic.Call()) return true;
                var delivery = Delivery(__instance, hit);
                delivery.BeginStage();
                ref var channels = ref Channels.Ref(hit);
                var field = Bind.Resolved<FieldInfo>(D.GenericDamage);
                object boxed = channels;
                float before = (float)field.GetValue(boxed);
                if (!(before > 0)) return true;
                try
                {
                    float after = Rules.Run(DamageStage.FallBeforeShields, Cause(__instance, hit, delivery), before, Ready, delivery);
                    if (!Ready(__instance)) return false;
                    after = LimitDamage(__instance, delivery, after);
                    if (!Ready(__instance)) return false;
                    if (after != before)
                    {
                        boxed = channels;
                        field.SetValue(boxed, after);
                        channels = (HitData.DamageTypes)boxed;
                    }
                    return true;
                }
                catch
                {
                    delivery.LoseStage();
                    throw;
                }
            }, true);

        private static bool Early(Character c, HitData hit) => HealthBoundary.BeforeResistance(() =>
        {
            if (!Ready(c)) return false;
            if (Floors.Any)
            {
                ObserveFloors(c);
                if (!Ready(c)) return false;
            }
            var delivery = Deliveries.Next(c, hit);
            ref var channels = ref Channels.Ref(hit);
            float original = Total.Call(ref channels);
            if (original > 0)
            {
                float result = Rules.Run(DamageStage.BeforeResistance, Cause(c, hit, delivery), original, Ready, delivery);
                if (!(result > 0) || !Ready(c)) return false;
                if (original != result) Multiply.Call(ref channels, result / original);
            }
            return true;
        });

        private static float Final(float amount, Character c, HitData hit) => HealthBoundary.Final(amount, () =>
        {
            if (!Ready(c)) return 0;
            var delivery = Delivery(c, hit);
            delivery.BeginStage();
            try
            {
                float remaining = Rules.Run(DamageStage.Final, Cause(c, hit, delivery), amount, Ready, delivery);
                remaining = LimitDamage(c, delivery, remaining);
                if (remaining == 0 && Ready(c) && delivery.PaymentAccepted) delivery.Applied = true;
                return remaining;
            }
            catch
            {
                delivery.LoseStage();
                throw;
            }
        });

        private static int Anchor(List<CodeInstruction> code, MethodDependency method, int count = 1)
        {
            var target = Bind.Resolved<MethodInfo>(method);
            return Checking.HealthRewrite.CallIndex(code, i => i.Calls(target), method, count);
        }

        [ThreadStatic] private static Character routedStatusVictim;
        [ThreadStatic] private static StatusEffect routedEffect;

        private static void DecodeStatus(Character __instance, HitData hit, out DamageDelivery __state)
        {
            __state = null;
            try
            {
                if (hit != null) __state = Deliveries.BeginRouted(__instance, hit);
                if (hit != null && ReferenceEquals(routedCredit.Victim, __instance))
                {
                    Deliveries.Next(__instance, hit).Credit = routedCredit.Credit;
                    routedCredit = default;
                }
                if (!ReferenceEquals(routedStatusVictim, __instance) || hit == null) return;
                routedStatusVictim = null;
                MarkTick(__instance, hit, routedEffect);
            }
            catch (Exception e) { HealthBoundary.Fault("receiving a routed hit", e); }
        }

        private static void RoutedStatus(Character victim, HitData hit, StatusEffect effect)
        {
            var previous = routedStatusVictim;
            var oldEffect = routedEffect;
            routedEffect = effect;
            routedStatusVictim = victim;
            try { RoutedHit.Call(victim, hit); }
            finally { routedStatusVictim = previous; routedEffect = oldEffect; }
        }

        private static void DirectStatus(Character victim, HitData hit, bool text, bool effects, HitData.DamageModifier mod, StatusEffect effect)
        {
            MarkTick(victim, hit, effect);
            Apply.Call(victim, hit, text, effects, mod);
        }

        private static IEnumerable<CodeInstruction> StatsIL(IEnumerable<CodeInstruction> instructions) =>
            ReplaceCall(instructions, D.Stats, D.Damage, nameof(RoutedStatus));
        private static IEnumerable<CodeInstruction> WetIL(IEnumerable<CodeInstruction> instructions) =>
            ReplaceCall(instructions, D.Wet, D.Damage, nameof(RoutedStatus));
        private static IEnumerable<CodeInstruction> PoisonIL(IEnumerable<CodeInstruction> instructions) =>
            ReplaceCall(instructions, D.Poison, D.Apply, nameof(DirectStatus));
        private static IEnumerable<CodeInstruction> BurningIL(IEnumerable<CodeInstruction> instructions) =>
            ReplaceCall(instructions, D.Burning, D.Apply, nameof(DirectStatus));
        private static IEnumerable<CodeInstruction> SmokeIL(IEnumerable<CodeInstruction> instructions) =>
            ReplaceCall(instructions, D.Smoke, D.Apply, nameof(DirectStatus));

        private static IEnumerable<CodeInstruction> TombIL(IEnumerable<CodeInstruction> instructions) =>
            ReplaceCall(instructions, D.Tomb, D.SetupTomb, nameof(SetupTomb));

        private static IEnumerable<CodeInstruction> ReplaceCall(IEnumerable<CodeInstruction> instructions, MethodDependency part,
            MethodDependency target, string replacement)
        {
            return RewritePart(instructions, part, code =>
            {
                int call = Anchor(code, target);
                code.Insert(call, new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[call]));
                code[call + 1] = new CodeInstruction(OpCodes.Call, Patch(replacement));
                return code;
            });
        }

        private static void AddLabel(CodeInstruction instruction, Label label)
        {
            // HarmonyX types this List<Label> against Mono mscorlib, so direct use fails with CS7069 against the netstandard facade.
            var labels = (System.Collections.IList)typeof(CodeInstruction).GetField("labels").GetValue(instruction);
            labels.Add(label);
        }

        private static readonly Func<Character,bool> OwnedVictim = c => Owned(c);
        private static bool ContinueRouted(Character target, HitData hit) => HealthBoundary.ContinueRouted(Deliveries, target, hit, OwnedVictim);

        private static IEnumerable<CodeInstruction> EarlyIL(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            return Rewrite(instructions, D.RpcDamage, code => RewriteRouted(code, generator));
        }

        private static List<CodeInstruction> RewriteRouted(List<CodeInstruction> code, ILGenerator generator)
        {
            int after = Anchor(code, D.Apply) + 1;
            Label split = generator.DefineLabel();
            var check = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[after]);
            AddLabel(code[after], split);
            code.InsertRange(after, new[] { check, new CodeInstruction(OpCodes.Ldarg_2), CodeInstruction.Call(typeof(Health), nameof(ContinueRouted)),
                new CodeInstruction(OpCodes.Brtrue, split), new CodeInstruction(OpCodes.Ret) });
            int i = Anchor(code, D.Modifiers) - 2;
            if (code[i].opcode != OpCodes.Ldarg_0 || code[i + 1].opcode != OpCodes.Ldloc_2)
                throw new InvalidOperationException("health.rpcdamage: unexpected resistance operands.");
            Label proceed = generator.DefineLabel();
            var start = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[i]);
            AddLabel(code[i], proceed);
            code.InsertRange(i, new[] { start, new CodeInstruction(OpCodes.Ldarg_2), CodeInstruction.Call(typeof(Health), nameof(Early)),
                new CodeInstruction(OpCodes.Brtrue, proceed), new CodeInstruction(OpCodes.Ret) });
            return code;
        }

        private static IEnumerable<CodeInstruction> FinalIL(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            return Rewrite(instructions, D.Apply, code => RewriteApply(code, generator));
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodDependency target,
            Func<List<CodeInstruction>, List<CodeInstruction>> rewrite)
        {
            var original = instructions.ToList();
            return Checking.HealthRewrite.Apply(target, original,
                () => rewrite(original.Select(i => new CodeInstruction(i)).ToList()));
        }

        private static IEnumerable<CodeInstruction> RewritePart(IEnumerable<CodeInstruction> instructions, MethodDependency part,
            Func<List<CodeInstruction>, List<CodeInstruction>> rewrite)
        {
            var original = instructions.ToList();
            return Checking.HealthRewrite.ApplyPart(part, original,
                () => rewrite(original.Select(i => new CodeInstruction(i)).ToList()));
        }

        private static List<CodeInstruction> RewriteApply(List<CodeInstruction> code, ILGenerator generator)
        {
            int write = Anchor(code, D.SetHealth);
            var before = generator.DeclareLocal(typeof(float));
            var wasAlive = generator.DeclareLocal(typeof(bool));
            code.InsertRange(write + 1, new[] { new CodeInstruction(OpCodes.Ldloc, wasAlive), new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1), CodeInstruction.Call(typeof(Health), nameof(RecordDeath)), new CodeInstruction(OpCodes.Ldloc, before),
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1),
                CodeInstruction.Call(typeof(Health), nameof(RecordDecrease)) });
            code.InsertRange(write, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1),
                CodeInstruction.Call(typeof(Health), nameof(ClampWrite)), new CodeInstruction(OpCodes.Ldarg_0),
                CodeInstruction.Call(typeof(Health), nameof(BeforeDecrease)), new CodeInstruction(OpCodes.Stloc, before),
                new CodeInstruction(OpCodes.Ldarg_0), CodeInstruction.Call(typeof(Health), nameof(AliveBeforeWrite)),
                new CodeInstruction(OpCodes.Stloc, wasAlive) });
            var totalMethod = Bind.Resolved<MethodInfo>(D.Total);
            int total = HealthAnchors.ScaledTotal(code.Count, i => code[i].Calls(totalMethod),
                i => code[i].opcode == OpCodes.Stloc_1);
            int read = Anchor(code, D.HealthValue) - 1;
            if (total < 0 || read <= total || code[read].opcode != OpCodes.Ldarg_0)
                throw new InvalidOperationException("health.apply: unexpected scaled damage or current-health operand.");
            int display = code.FindIndex(total + 2, read - total - 2, i => i.opcode == OpCodes.Ldarg_2);
            if (display < 1 || code[display - 1].opcode != OpCodes.Ret)
                throw new InvalidOperationException("health.apply: missing post-threshold damage text gate.");
            var start = new CodeInstruction(OpCodes.Ldloc_1).MoveLabelsFrom(code[display]);
            var residual = generator.DeclareLocal(typeof(float));
            Label unchanged = generator.DefineLabel();
            AddLabel(code[display], unchanged);
            code.InsertRange(display, new[] { start, new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1),
                CodeInstruction.Call(typeof(Health), nameof(Final)), new CodeInstruction(OpCodes.Stloc, residual),
                new CodeInstruction(OpCodes.Ldloc, residual), new CodeInstruction(OpCodes.Ldloc_1),
                new CodeInstruction(OpCodes.Beq, unchanged), new CodeInstruction(OpCodes.Ldloc, residual),
                new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc_1), new CodeInstruction(OpCodes.Stloc_0),
                new CodeInstruction(OpCodes.Ldloc_1), new CodeInstruction(OpCodes.Ldc_R4, 0f),
                new CodeInstruction(OpCodes.Bgt, unchanged), new CodeInstruction(OpCodes.Ret) });
            code.InsertRange(total + 2, new[] { new CodeInstruction(OpCodes.Ldloc_1), new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1), CodeInstruction.Call(typeof(Health), nameof(Scaled)) });
            return code;
        }

        private static void Scaled(float amount, Character c, HitData hit)
        {
            if (amount <= 0.1f && Installed)
                ServiceGate.TryRun(ServiceNames.Health, "settling absorbed fall damage", () =>
                {
                    if (Ready(c)) Delivery(c, hit).Scaled(amount);
                });
        }

        private static bool AliveBeforeWrite(Character target)
        {
            try
            {
                if (!Api.IsUsable(ServiceNames.Health) || !Ready(target)) return false;
                if (LethalWrite.DropEarlierDeath(target, OwnDeathRecord(target), ForgetDeath)) RememberHealth(target, Hp.Call(target));
                return true;
            }
            catch (Exception e)
            {
                HealthBoundary.Fault("checking lethal damage", e);
                return false;
            }
        }

        private static readonly Action<Character> ForgetDeath = c =>
        {
            Write.Call(Zdo.Call(View.Get(c)), DeathKey, "");
            RecoverCredit(c);
        };

        private static void RememberHealth(Character c, float health)
        {
            if (D.LastHealth.Resolved != null) LastHealth.Set(c, health);
        }

        private static string OwnDeathRecord(Character c) => Read.Call(Zdo.Call(View.Get(c)), DeathKey, "");

        private static void RecordDeath(bool wasAlive, Character c, HitData hit)
        {
            try { Delivery(c, hit).Applied = true; }
            catch (Exception e) { HealthBoundary.Fault("marking a hit as applied", e); }
            if (!wasAlive || !Api.IsUsable(ServiceNames.Health)) return;
            try
            {
                if (Owned(c) && LethalWrite.Records(Hp.Call(c), OwnDeathRecord(c))) WriteDeath(c, hit);
            }
            catch (Exception e) { HealthBoundary.Fault("recording lethal damage", e); }
        }

        private static void WriteDeath(Character c, HitData hit)
        {
            var delivery = Delivery(c, hit);
            var attacker = AttackerId.Get(hit);
            string record = FormattableString.Invariant($"{delivery.Id:N}|{Kind.Get(hit)}|{IdText.Call(ref attacker)}|{Tier.Get(hit)}|{delivery.Marker}");
            Write.Call(Zdo.Call(View.Get(c)), DeathKey, record);
        }

        private static string DeathRecord(ZNetView view) => ServiceGate.Run(ServiceNames.Health, "reading lethal damage",
            () => view && Valid.Call(view) ? Read.Call(Zdo.Call(view), DeathKey, "") : "", "");

        /// <summary>Read the confirmed lethal hit from the victim or a replicated corpse view, including on observers.
        /// False, with a default hit, when there is none or health is unavailable. The victim's record clears when it
        /// recovers.</summary>
        public static bool TryReadDeath(ZNetView view, out LethalHit hit) => LethalHit.TryRead(DeathRecord(view), out hit);

        /// <summary>Read the last lethal hit from a character's replicated network view. False, with a default hit, when
        /// there is none or health is unavailable. It clears when the character recovers.</summary>
        public static bool TryReadDeath(Character target, out LethalHit hit)
        {
            var view = ServiceGate.Run(ServiceNames.Health, "reading the victim view", () => target ? View.Get(target) : null, null);
            return TryReadDeath(view, out hit);
        }

        private static void ClearOnRecovery(Character __instance, float health)
        {
            if (!(health > 0)) return;
            ServiceGate.TryRun(ServiceNames.Health, "clearing an earlier death", () =>
            {
                if (!Owned(__instance) || Hp.Call(__instance) <= 0) return;
                LethalWrite.DropEarlierDeath(__instance, OwnDeathRecord(__instance), ForgetDeath);
            });
        }

        private static void CopyCorpse(Component corpse, Character victim) => ServiceGate.TryRun(ServiceNames.Health, "copying lethal damage", () =>
        {
            if (!corpse || !Owned(victim)) return;
            var view = corpse.GetComponent<ZNetView>();
            if (Owned(view))
            {
                Write.Call(Zdo.Call(view), DeathKey, DeathRecord(View.Get(victim)));
                CopyCredit(victim, view);
            }
        });

        private static void RagdollCreated(Character __instance, Ragdoll ragdoll) => CopyCorpse(ragdoll, __instance);

        private static readonly GameMethod<Action<TombStone,string,long>> TombSetup = Bind.Method<Action<TombStone,string,long>>(D.SetupTomb);
        private static void SetupTomb(TombStone tomb, string name, long id, Player player)
        {
            TombSetup.Call(tomb, name, id);
            CopyCorpse(tomb, player);
        }
    }
}
