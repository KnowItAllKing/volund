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
using C = Volund.Registry.Dependencies.CreditDependencies;
using D = Volund.Registry.Dependencies.HealthDependencies;

namespace Volund
{
    public static partial class Health
    {
        private const string SplitPart = "health.split";
        private static readonly GameStaticField<float> TakenRate = Bind.StaticField<float>(D.TakenRate);
        private static readonly GameStaticField<float> PlayerDamageRate = Bind.StaticField<float>(D.PlayerDamageRate);
        private static readonly GameStaticGetter<global::Game> GameInstance = Bind.StaticGetter<global::Game>(D.GameInstance);
        private static readonly GameMethod<Func<global::Game,Vector3,float>> EnemyDifficulty =
            Bind.Method<Func<global::Game,Vector3,float>>(D.EnemyDifficulty);
        private static readonly GameStaticField<int> PoisonHash = Bind.StaticField<int>(C.PoisonHash);
        private static string s_splitFault;
        private static Hook s_splitHook;

        private static void InstallSplit(Service s)
        {
            var missing = new Dependency[] { D.SplitFire, D.SplitSpirit, D.SplitPoison, D.TakenRate, D.PlayerDamageRate, D.GameInstance,
                D.EnemyDifficulty, C.Manager, C.Lookup, C.Remaining, C.PoisonHash }.FirstOrDefault(d => d.Resolved == null);
            if (missing != null)
            {
                SwitchSplitOff("installing the status-damage stage", new DependencyUnavailableException(missing, "it did not pass the start-up self-check."));
                return;
            }
            Action<Exception> off = e => SwitchSplitOff("installing the status-damage stage", e);
            if (Hooks.Finalizer(s, D.RpcDamage, Patch(nameof(EndRouted)), failure: off) != null)
                s_splitHook = Hooks.Transpiler(s, D.RpcDamage, Patch(nameof(SplitIL)), off);
        }

        private static void RemoveSplitBeforeItsCheckpoint()
        {
            s_splitHook?.Dispose();
            s_splitHook = null;
        }

        private static void SwitchSplitOff(string what, Exception e)
        {
            if (s_splitFault != null) return;
            s_splitFault = what;
            ServiceStates.Degrade(ServiceNames.Health, SplitPart, what, e);
        }

        private static IEnumerable<CodeInstruction> SplitIL(IEnumerable<CodeInstruction> instructions)
        {
            var original = instructions.ToList();
            if (s_splitFault != null || !ServiceStates.UsableWithoutTestOutages(ServiceNames.Health)) return original;
            var checkpoint = Patch(nameof(ContinueRouted));
            if (!original.Any(i => i.Calls(checkpoint)))
            {
                SwitchSplitOff("rebuilding " + D.RpcDamage.Id + " without the routed checkpoint", new InvalidOperationException(
                    $"{SplitPart}: {D.RpcDamage.Id} was rebuilt without health's routed checkpoint, which marks and checks the stage's payment."));
                return original;
            }
            try { return RewriteSplit(original.Select(i => new CodeInstruction(i)).ToList()); }
            catch (Exception e)
            {
                SwitchSplitOff("matching " + D.RpcDamage.Id + " IL for status damage", e);
                return original;
            }
        }

        private static List<CodeInstruction> RewriteSplit(List<CodeInstruction> code)
        {
            var poison = Bind.Resolved<FieldInfo>(D.SplitPoison);
            var channels = Bind.Resolved<FieldInfo>(D.Channels);
            var reads = Enumerable.Range(0, code.Count).Where(i => code[i].opcode == OpCodes.Ldfld && code[i].LoadsField(poison)).ToList();
            if (reads.Count != 1) throw new InvalidOperationException($"{SplitPart}: expected one read of {D.SplitPoison.Id}, found {reads.Count}.");
            int start = reads[0] - 2;
            if (start < 0 || code[start].opcode != OpCodes.Ldarg_2 || !code[start + 1].LoadsField(channels, byAddress: true) ||
                start > Anchor(code, D.Apply))
                throw new InvalidOperationException($"{SplitPart}: expected the hit's damage channels read before ApplyDamage.");
            code.InsertRange(start, new[] { new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[start]),
                new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Call, Patch(nameof(StatusDamage))) });
            return code;
        }

        private static void StatusDamage(Character c, HitData hit)
        {
            if (!Rules.HasSplitRules || s_splitFault != null || !Installed || hit == null) return;
            try { RunStatusDamage(c, hit); }
            catch (Exception e) { SwitchSplitOff("running status-damage rules", e); }
        }

        private static void RunStatusDamage(Character c, HitData hit)
        {
            if (!Ready(c)) return;
            var delivery = Delivery(c, hit);
            if (delivery.StatusTick) return;
            float rate = DamageRate(c);
            if (!(rate > 0)) return;
            var parts = new[] { Bind.Resolved<FieldInfo>(D.SplitFire), Bind.Resolved<FieldInfo>(D.SplitSpirit), Bind.Resolved<FieldInfo>(D.SplitPoison) };
            ref var channels = ref Channels.Ref(hit);
            object boxed = channels;
            float Part(int i) => (float)parts[i].GetValue(boxed);
            var offered = new DamageSplit(Part(0) * rate, Part(1) * rate, Part(2) * rate, PoisonLeft(c) * rate);
            float total = offered.Total;
            if (!(total > 0)) return;
            var payment = delivery.SplitPayment ??= new DamageDelivery();
            float after = Rules.RunSplitTotal(Cause(c, hit, delivery), offered, Ready, payment);
            if (after == 0 && Ready(c) && payment.PaymentAccepted) payment.Applied = true;
            if (after == total) return;
            boxed = channels;
            foreach (var part in parts) part.SetValue(boxed, DamageSplit.Scale((float)part.GetValue(boxed), after, total));
            channels = (HitData.DamageTypes)boxed;
        }

        private static float DamageRate(Character c)
        {
            if (c is Player) return TakenRate.Get();
            var game = GameInstance.Get();
            return game ? EnemyDifficulty.Call(game, c.transform.position) * PlayerDamageRate.Get() : 0;
        }

        private static float PoisonLeft(Character c)
        {
            var effect = Lookup.Call(Effects.Get(c), PoisonHash.Get());
            return effect is SE_Poison poison ? Math.Max(0, Remaining.Get(poison)) : 0;
        }

        private static void SplitReached(Character c, HitData hit)
        {
            if (hit != null && Deliveries.TryGetValue(c, out var hits) && hits.TryGetValue(hit, out var delivery) && delivery.SplitPayment != null)
                delivery.SplitPayment.Applied = true;
        }

        private static void EndRouted(Character __instance, HitData hit, Exception __exception)
        {
            try
            {
                if (hit == null || !Deliveries.TryGetValue(__instance, out var hits) || !hits.TryGetValue(hit, out var delivery) ||
                    delivery.SplitPayment == null) return;
                if (__exception != null) delivery.SplitPayment.Applied = false;
                delivery.SplitPayment.Settle(Callbacks.Guard, VolundPlugin.Warn);
            }
            catch (Exception e) { HealthBoundary.Fault("settling status damage", e); }
        }
    }
}
