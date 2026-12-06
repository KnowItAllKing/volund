using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Volund.Registry;
using Volund.Registry.Dependencies;
using D = Volund.Registry.Dependencies.GrowthDependencies;

namespace Volund.Game
{
    /// <summary>Persistent age credit for plants and young animals. Only the simulator writes.</summary>
    public static class Growth
    {
        private const string CreditKey = "volund.growth.seconds";
        private static readonly GameMethod<Func<ZNetView, ZDO>> Data = Bind.Method<Func<ZNetView, ZDO>>(BodyDependencies.ViewData);
        private static readonly GameMethod<Func<ZNetView, bool>> Owned = Bind.Method<Func<ZNetView, bool>>(MotionDependencies.ZNetViewIsOwner);
        private static readonly GameMethod<Func<ZDO, string, float, float>> Read = Bind.Method<Func<ZDO, string, float, float>>(D.Read);
        private static readonly GameMethod<Action<ZDO, string, float>> Write = Bind.Method<Action<ZDO, string, float>>(D.Write);
        private static readonly GameMethod<Func<Plant, float>> PlantTime = Bind.Method<Func<Plant, float>>(D.PlantDuration);
        private static readonly GameField<Growup, float> Duration = Bind.Field<Growup, float>(D.GrowTime);
        /// <summary>Both native maturity hooks are installed on this simulator.</summary>
        public static bool Installed { get; private set; }

        internal static void Install()
        {
            var service = ServiceCatalog.Growth;
            Installed = Hooks.Postfix(service, D.PlantAge, AccessTools.Method(typeof(Growth), nameof(AfterPlantAge))) != null &&
                Hooks.Transpiler(service, D.GrowUpdate, AccessTools.Method(typeof(Growth), nameof(AnimalComparison))) != null;
        }

        /// <summary>Actual growing duration for this planted seed, including native modifiers. Zero when it cannot be read.</summary>
        public static float PlantDuration(Plant plant) => plant && Installed && Api.IsUsable(ServiceNames.Growth) ? PlantTime.Call(plant) : 0;

        /// <summary>Seconds credited on a loaded or unloaded object's world record. Zero when there is no credit or it
        /// cannot be read.</summary>
        public static float Credit(ZDO data) => data != null && Api.IsUsable(ServiceNames.Growth) ? Read.Call(data, CreditKey, 0) : 0;

        /// <summary>Store a larger absolute credit on a locally simulated plant or juvenile.</summary>
        public static bool TrySetCredit(ZNetView view, float total)
        {
            if (!Installed || !Api.IsUsable(ServiceNames.Growth) || !view || !Owned.Call(view) ||
                (!view.GetComponent<Plant>() && !view.GetComponent<Growup>())) return false;
            var data = Data.Call(view);
            if (data == null || !(total > Credit(data)) || float.IsInfinity(total)) return false;
            Write.Call(data, CreditKey, total);
            return true;
        }

        private static float Seconds(Component target)
        {
            var view = target.GetComponent<ZNetView>();
            return view ? Credit(Data.Call(view)) : 0;
        }

        private static void AfterPlantAge(Plant __instance, ref double __result) => __result += Seconds(__instance);

        private static float Remaining(Growup young) => Duration.Get(young) - Seconds(young);

        private static IEnumerable<CodeInstruction> AnimalComparison(IEnumerable<CodeInstruction> instructions)
        {
            var duration = Bind.Resolved<FieldInfo>(D.GrowTime);
            int matches = 0;
            foreach (var op in instructions)
            {
                if (op.LoadsField(duration))
                {
                    ++matches;
                    op.opcode = OpCodes.Call;
                    op.operand = AccessTools.Method(typeof(Growth), nameof(Remaining));
                }
                yield return op;
            }
            if (matches != 1) throw new InvalidOperationException("Expected one animal maturity comparison, found " + matches);
        }
    }
}
