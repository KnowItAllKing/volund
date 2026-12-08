using System.Collections;
using System.Reflection;
using Bench.Harness;
using HarmonyLib;
using UnityEngine;
using Volund.Scenarios.Framework;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.PlayerScenarios))]

namespace Volund.Scenarios.Groups
{
    public sealed class PlayerScenarios : ScenarioGroup
    {
        private const string Knockback = "volund.player.knockback";
        private const float HitForce = 40f, RecoilForce = 20f, Tolerance = 1e-3f;

        private static readonly Source Holder = new Source("volund.test", "player");
        private static readonly FieldInfo PushForce = AccessTools.Field(typeof(Character), "m_pushForce");

        public override string Name => "player";

        public override void Register(Registrar r)
        {
            r.Scenario(Knockback, KnockbackBody, 60f);
            r.HostOnly(Knockback, "holds knockback factors on the local player and hits it");
        }

        private static float Push(Character c) => ((Vector3)PushForce.GetValue(c)).magnitude;

        private static float PushAfterHit(Player player)
        {
            PushForce.SetValue(player, Vector3.zero);
            var hit = Hits.Melee(null, player, new HitData.DamageTypes());
            hit.m_pushForce = HitForce;
            Hits.Land(player, hit);
            return Push(player);
        }

        private static float PushAfterRecoil(Player player)
        {
            PushForce.SetValue(player, Vector3.zero);
            player.ApplyPushback(-player.transform.forward, RecoilForce);
            return Push(player);
        }

        private static IEnumerator KnockbackBody(TestContext ctx)
        {
            var player = ctx.Player;
            if (player == null) { ctx.Fail("fixture: no local player"); yield break; }
            if (!Api.IsUsable(ServiceNames.PlayerKnockback))
            {
                ctx.Fail("player-knockback is not usable at the start");
                yield break;
            }
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                scope.Undo("the player's push", () => { if (player) PushForce.SetValue(player, Vector3.zero); });

                ctx.AssertEqual(PlayerKnockback.Factor(player), 1f, "no handle: the factor reads 1");
                float control = PushAfterHit(player);
                ctx.Log($"control: a hit with m_pushForce {HitForce} leaves m_pushForce of magnitude {Observe.Text(control)}");
                if (!(control > 0f)) { ctx.Fail("control: the scripted hit pushes the player"); yield break; }

                var handle = scope.Add("the knockback handle", PlayerKnockback.Hold(player, Holder, 0f));
                if (handle == null) { ctx.Fail("PlayerKnockback.Hold refused a valid hold on the local player"); yield break; }
                ctx.AssertEqual(PlayerKnockback.Factor(player), 0f, "factor 0 reads 0");
                float none = PushAfterHit(player);
                ctx.AssertEqual(none, 0f, "factor 0: the same hit leaves no push");

                handle.Factor = 2f;
                ctx.AssertEqual(PlayerKnockback.Factor(player), 2f, "factor 2 reads 2");
                float doubled = PushAfterHit(player);
                ctx.AssertApprox(doubled, 2f * control, Tolerance * control,
                    $"factor 2: the same hit leaves twice the control's push ({Observe.Text(doubled)} against {Observe.Text(control)})");

                handle.Dispose();
                float again = PushAfterHit(player);
                ctx.AssertApprox(again, control, Tolerance * control, "released: the same hit leaves the control's push again");

                float recoil = PushAfterRecoil(player);
                ctx.Log($"recoil control: the recoil call with {RecoilForce} leaves m_pushForce of magnitude {Observe.Text(recoil)}");
                ctx.Assert(recoil > 0f, "recoil control: the player's own recoil pushes it with no handle");
                var still = scope.Add("the recoil handle", PlayerKnockback.Hold(player, Holder, 0f));
                if (still == null) { ctx.Fail("PlayerKnockback.Hold refused the recoil hold"); yield break; }
                ctx.AssertEqual(PushAfterRecoil(player), 0f, "factor 0: the player's own recoil leaves no push");
                still.Dispose();

                yield return ctx.WaitFrames(1);
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }
    }
}
