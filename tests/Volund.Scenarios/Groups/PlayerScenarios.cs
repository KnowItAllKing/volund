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

        private const string Reach = "volund.player.melee-reach";
        private const string Sword = "SwordBronze";
        private const float TargetRanges = 1.5f, PlacementSlack = 0.3f, RangeTolerance = 1e-4f;
        private static readonly string[] OtherKinds = { "AxeBronze", "MaceBronze", "Club", "KnifeCopper", "AxeFlint", "KnifeFlint" };

        private static readonly Source Holder = new Source("volund.test", "player");
        private static readonly FieldInfo PushForce = AccessTools.Field(typeof(Character), "m_pushForce");
        private static readonly FieldInfo CurrentAttack = AccessTools.Field(typeof(Humanoid), "m_currentAttack");

        private static int s_triggers;

        public override string Name => "player";

        public override void Register(Registrar r)
        {
            r.Scenario(Knockback, KnockbackBody, 60f);
            r.HostOnly(Knockback, "holds knockback factors on the local player and hits it");
            r.Scenario(Reach, ReachBody, 120f);
            r.HostOnly(Reach, "holds melee reach factors on the local player's sword and swings at a still boar");
            r.FixturePrefab(Creatures.Boar);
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

        private static void CountTrigger(Humanoid __instance)
        {
            if (__instance == Player.m_localPlayer) s_triggers++;
        }

        private static bool Melee(ItemDrop.ItemData item)
        {
            var attack = item?.m_shared?.m_attack;
            return attack != null && (attack.m_attackType == Attack.AttackType.Horizontal || attack.m_attackType == Attack.AttackType.Vertical);
        }

        private static string OtherKind()
        {
            foreach (var name in OtherKinds)
            {
                var prefab = ObjectDB.instance.GetItemPrefab(name);
                var drop = prefab ? prefab.GetComponent<ItemDrop>() : null;
                if (drop != null && Melee(drop.m_itemData)) return name;
            }
            return null;
        }

        private static float Gap(Player player, Character target, float height)
        {
            Vector3 origin = player.transform.position + Vector3.up * height;
            Vector3 toSurface = target.GetCollider().ClosestPoint(origin) - origin;
            toSurface.y = 0f;
            return toSurface.magnitude;
        }

        private static IEnumerator Place(Player player, Character target, float height, float gap)
        {
            Vector3 dir = target.transform.position - player.transform.position;
            dir.y = 0f;
            dir.Normalize();
            player.SetLookDir(dir);
            player.FaceLookDirection();
            var body = target.GetComponent<Rigidbody>();
            for (int i = 0; i < 3; i++)
            {
                Vector3 to = target.transform.position + dir * (gap - Gap(player, target, height));
                if (body)
                {
                    body.linearVelocity = Vector3.zero;
                    body.angularVelocity = Vector3.zero;
                    body.position = to;
                }
                target.transform.position = to;
                Physics.SyncTransforms();
                yield return Waits.FixedSteps(5);
            }
            player.FaceLookDirection();
        }

        private static IEnumerator Equip(TestContext ctx, Player player, ItemDrop.ItemData item, string name)
        {
            yield return Waits.Until(ctx, () => !player.InAttack(), 5f, $"no swing in progress before equipping {name}");
            player.EquipItem(item);
            yield return Waits.Until(ctx, () => player.GetCurrentWeapon() == item, 5f, $"{name} is the current weapon");
        }

        private static IEnumerator SwingAt(TestContext ctx, Player player, ItemDrop.ItemData weapon, Character target, DamageLog hits,
            string label, float factor, bool expectHit)
        {
            var shared = weapon.m_shared.m_attack;
            float native = shared.m_attackRange, gap = TargetRanges * native;
            yield return Place(player, target, shared.m_attackHeight, gap);
            float placed = Gap(player, target, shared.m_attackHeight);
            ctx.Log($"{label}: native m_attackRange {Observe.Text(native)}, the boar's near surface {Observe.Text(placed)} from the swing's " +
                $"origin, look direction y {Observe.Text(player.GetLookDir().y)}");
            if (Mathf.Abs(placed - gap) > PlacementSlack * native)
            {
                ctx.Fail($"{label}: fixture: the boar's near surface is {Observe.Text(placed)} from the swing's origin, not {Observe.Text(gap)}");
                yield break;
            }
            yield return Waits.Until(ctx, () => !player.InAttack(), 5f, $"{label}: no swing in progress");
            int triggers = s_triggers, before = hits.Count;
            if (!player.StartAttack(null, false)) { ctx.Fail($"{label}: StartAttack refused the swing"); yield break; }
            var swing = CurrentAttack.GetValue(player) as Attack;
            if (swing == null) { ctx.Fail($"{label}: no current attack after StartAttack"); yield break; }
            ctx.Assert(!ReferenceEquals(swing, shared), $"{label}: the swing is a copy of the shared attack");
            ctx.AssertApprox(swing.m_attackRange, factor * native, RangeTolerance * native,
                $"{label}: the swing's m_attackRange after Start is {Observe.Text(swing.m_attackRange)}, factor {factor} of the native range");
            ctx.AssertEqual(shared.m_attackRange, native, $"{label}: the shared attack keeps its native range");
            yield return Waits.Until(ctx, () => s_triggers > triggers, 5f, $"{label}: the swing's trigger fired");
            yield return Waits.Until(ctx, () => !player.InAttack(), 5f, $"{label}: the swing ended");
            yield return ctx.WaitFrames(5);
            bool hit = hits.Count > before;
            ctx.Log($"{label}: {(hit ? "hit" : "missed")} the boar at {Observe.Text(placed)} with range {Observe.Text(swing.m_attackRange)}");
            ctx.AssertEqual(hit, expectHit, expectHit ? $"{label}: the swing hits the boar" : $"{label}: the swing misses the boar");
        }

        private static IEnumerator ReachBody(TestContext ctx)
        {
            var player = ctx.Player;
            if (player == null) { ctx.Fail("fixture: no local player"); yield break; }
            if (!Api.IsUsable(ServiceNames.MeleeReach))
            {
                ctx.Fail("melee-reach is not usable at the start");
                yield break;
            }
            string other = OtherKind();
            if (other == null) { ctx.Fail("fixture: none of " + string.Join(", ", OtherKinds) + " swings horizontally or vertically"); yield break; }
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var harmony = new Harmony(ScenarioPlugin.Guid + ".player.melee-reach");
                scope.Undo("the attack-trigger postfix", () => { harmony.UnpatchSelf(); s_triggers = 0; });
                harmony.Patch(AccessTools.Method(typeof(Humanoid), nameof(Humanoid.OnAttackTrigger)),
                    postfix: new HarmonyMethod(typeof(PlayerScenarios), nameof(CountTrigger)));

                scope.Undo("the weapons", () => { ctx.RemoveItem(Sword); ctx.RemoveItem(other); });
                var sword = ctx.GiveItem(Sword);
                var second = ctx.GiveItem(other);
                if (sword == null || second == null) { ctx.Fail($"fixture: no {Sword} or {other}"); yield break; }
                if (!Melee(sword)) { ctx.Fail($"fixture: {Sword}'s primary attack is {sword.m_shared.m_attack.m_attackType}"); yield break; }
                if (ReferenceEquals(sword.m_shared, second.m_shared)) { ctx.Fail($"fixture: {Sword} and {other} share their data"); yield break; }
                ctx.Log($"weapons: {Sword} ({sword.m_shared.m_attack.m_attackType}) and {other} ({second.m_shared.m_attack.m_attackType})");

                yield return Equip(ctx, player, sword, Sword);
                if (ctx.Failed) yield break;
                Character boar = null;
                yield return Creatures.Spawn(ctx, Creatures.Boar,
                    ctx.PointNearHome(TargetRanges * sword.m_shared.m_attack.m_attackRange + 1f, 0f), x => boar = x);
                if (!boar) yield break;
                boar.SetMaxHealth(1000f);
                boar.SetHealth(1000f);
                var hits = scope.Add("damage log on the boar", new DamageLog(boar));

                var handle = scope.Add("the reach handle", MeleeReach.Hold(player, sword, Holder, 1f));
                if (handle == null) { ctx.Fail("MeleeReach.Hold refused a valid hold on the local player's sword"); yield break; }
                foreach (var (factor, expectHit) in new[] { (1f, false), (2f, true), (0.5f, false) })
                {
                    handle.Factor = factor;
                    ctx.AssertEqual(MeleeReach.Factor(player, sword), factor, $"factor {factor} reads {factor}");
                    yield return SwingAt(ctx, player, sword, boar, hits, $"{Sword} at factor {factor}", factor, expectHit);
                    if (ctx.Failed) yield break;
                }

                handle.Factor = 2f;
                yield return Equip(ctx, player, second, other);
                if (ctx.Failed) yield break;
                ctx.AssertEqual(MeleeReach.Factor(player, second), 1f, $"{other} with no handle of its own reads 1");
                yield return SwingAt(ctx, player, second, boar, hits, $"{other} with no handle while {Sword} holds factor 2", 1f, false);
                ctx.Assert(handle.IsActive, $"the {Sword} handle is still held");
                handle.Dispose();
                ctx.AssertEqual(MeleeReach.Factor(player, sword), 1f, "released: the factor reads 1");

                yield return ctx.WaitFrames(1);
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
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
