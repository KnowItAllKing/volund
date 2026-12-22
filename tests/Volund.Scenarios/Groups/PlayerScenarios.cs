using System;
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
        private const int CopyQuality = 2;
        private const float TargetRanges = 1.5f, PlacementSlack = 0.3f, RangeTolerance = 1e-4f;
        private static readonly string[] OtherKinds = { "AxeBronze", "MaceBronze", "Club", "KnifeCopper", "AxeFlint", "KnifeFlint" };

        private const string DriveRelease = "volund.player.drive-release";
        private const float Lift = 0.05f, RootMotionScale = 55f, MinStoredSpeed = 2f, SpeedTolerance = 0.1f;
        private const int SettleSteps = 25, StoreSteps = 100;

        private static readonly Source Holder = new Source("volund.test", "player");
        private static readonly Source Taker = new Source("volund.test", "player.taker", 1);
        private static readonly FieldInfo PushForce = AccessTools.Field(typeof(Character), "m_pushForce");
        private static readonly FieldInfo CurrentAttack = AccessTools.Field(typeof(Humanoid), "m_currentAttack");
        private static readonly FieldInfo RootMotion = AccessTools.Field(typeof(Character), "m_rootMotion");

        private static int s_triggers, s_walks;

        public override string Name => "player";

        public override void Register(Registrar r)
        {
            r.Scenario(Knockback, KnockbackBody, 60f);
            r.HostOnly(Knockback, "holds knockback factors on the local player and hits it");
            r.Scenario(Reach, ReachBody, 120f);
            r.HostOnly(Reach, "holds melee reach factors on the local player's sword and swings at a still boar");
            r.FixturePrefab(Creatures.Boar);
            r.Scenario(DriveRelease, DriveReleaseBody, 60f);
            r.HostOnly(DriveRelease, "drives the local player at rest while it swings a sword");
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

                ItemDrop.ItemData copy = null;
                scope.Undo("the weapons", () =>
                {
                    if (copy != null) player.GetInventory().RemoveItem(copy);
                    ctx.RemoveItem(Sword);
                    ctx.RemoveItem(other);
                });
                var sword = ctx.GiveItem(Sword);
                var second = ctx.GiveItem(other);
                if (sword == null || second == null) { ctx.Fail($"fixture: no {Sword} or {other}"); yield break; }
                copy = player.GetInventory().AddItem(Sword, 1, CopyQuality, 0, 0L, "", false);
                if (copy == null) { ctx.Fail($"fixture: no second {Sword}"); yield break; }
                if (copy.m_quality != CopyQuality) { ctx.Fail($"fixture: the second {Sword} has quality {copy.m_quality}"); yield break; }
                if (ReferenceEquals(sword.m_shared, copy.m_shared)) { ctx.Fail($"fixture: both {Sword} share their data"); yield break; }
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
                yield return Equip(ctx, player, copy, $"the second {Sword}");
                if (ctx.Failed) yield break;
                ctx.AssertEqual(MeleeReach.Factor(player, copy), 2f, $"the second {Sword} reads the factor held on the first");
                yield return SwingAt(ctx, player, copy, boar, hits, $"the second {Sword} while the first holds factor 2", 2f, true);
                if (ctx.Failed) yield break;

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

        private static void CountWalk(Character __instance, bool __runOriginal)
        {
            if (__runOriginal && __instance == Player.m_localPlayer) s_walks++;
        }

        private static float Horizontal(Vector3 v) => new Vector2(v.x, v.z).magnitude;

        private static float StoredSpeed(Player player) => Horizontal((Vector3)RootMotion.GetValue(player)) * RootMotionScale;

        private static MotionCommand Rest(in MotionFrame frame) =>
            MotionCommand.Drive(Vector3.zero, BodyMode.EngineGravity, MotionCommand.GameFriction, FallMode.Vanilla, MotionPose.Airborne);

        private static MotionCommand Walk(in MotionFrame frame) => MotionCommand.Walk(Vector3.zero);

        private static MotionLease Claim(TestContext ctx, Scope scope, Player player, Source source, MotionStep step, string label)
        {
            if (PlayerMotion.TryStart(player, source, step, null, out var lease)) return scope.Add($"{label}: the lease of {source}", lease);
            ctx.Fail($"{label}: the lease of {source} was refused ({PlayerMotion.LastRefusal ?? "no reason given"})");
            return null;
        }

        private static IEnumerator FirstWalkAfterDrive(TestContext ctx, Scope scope, Player player, Vector3 start, string label,
            bool swing, bool takeOver, Action<float> speed)
        {
            yield return Waits.Until(ctx, () => !player.InAttack(), 5f, $"{label}: no swing in progress");
            if (ctx.Failed) yield break;
            var body = player.GetComponent<Rigidbody>();
            Vector3 above = start + Vector3.up * Lift;
            body.linearVelocity = Vector3.zero;
            body.position = above;
            player.transform.position = above;
            Physics.SyncTransforms();

            var drive = Claim(ctx, scope, player, Holder, Rest, label);
            if (drive == null) yield break;
            yield return Waits.FixedSteps(SettleSteps);
            if (swing && !player.StartAttack(null, false)) { ctx.Fail($"{label}: StartAttack refused the swing"); yield break; }
            int steps = 0;
            do yield return new WaitForFixedUpdate();
            while (swing && StoredSpeed(player) < MinStoredSpeed && ++steps < StoreSteps);

            float stored = StoredSpeed(player);
            ctx.Log($"{label}: before the release the stored movement is worth {Observe.Text(stored)} m/s");
            ctx.Assert(drive.IsActive, $"{label}: the drive lasts until the release");
            ctx.Assert(player.IsOnGround(), $"{label}: the game counts the player as on the ground, where a walking step applies stored movement");
            if (swing) ctx.Assert(stored >= MinStoredSpeed, $"{label}: the swing stored movement worth at least {MinStoredSpeed} m/s during the drive");
            else ctx.AssertEqual(stored, 0f, $"{label}: nothing is stored without a swing");
            if (ctx.Failed) yield break;

            int walks = s_walks;
            if (takeOver)
            {
                if (Claim(ctx, scope, player, Taker, Walk, label) == null) yield break;
                ctx.Assert(drive.EndReason == MotionEnd.Preempted, $"{label}: the drive ended as {drive.EndReason}");
            }
            else drive.Dispose();
            yield return new WaitForFixedUpdate();
            float after = Horizontal(body.linearVelocity);
            ctx.AssertEqual(s_walks - walks, 1, $"{label}: the game ran one walking step since");
            ctx.Log($"{label}: horizontal speed {Observe.Text(after)} m/s after the first walking step");
            speed(after);
        }

        private static IEnumerator DriveReleaseBody(TestContext ctx)
        {
            var player = ctx.Player;
            if (player == null) { ctx.Fail("fixture: no local player"); yield break; }
            if (!Api.IsUsable(ServiceNames.Motion))
            {
                ctx.Fail("motion is not usable at the start");
                yield break;
            }
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var harmony = new Harmony(ScenarioPlugin.Guid + ".player.drive-release");
                scope.Undo("the walking-step postfix", () => { harmony.UnpatchSelf(); s_walks = 0; });
                harmony.Patch(AccessTools.Method(typeof(Character), "UpdateWalking"),
                    postfix: new HarmonyMethod(typeof(PlayerScenarios), nameof(CountWalk)));

                scope.Undo("the weapon", () => ctx.RemoveItem(Sword));
                var sword = ctx.GiveItem(Sword);
                if (sword == null) { ctx.Fail($"fixture: no {Sword}"); yield break; }
                yield return Equip(ctx, player, sword, Sword);
                if (ctx.Failed) yield break;

                Vector3 start = player.transform.position;
                float control = 0f, released = 0f, taken = 0f;
                yield return FirstWalkAfterDrive(ctx, scope, player, start, "no swing, released", false, false, v => control = v);
                if (ctx.Failed) yield break;
                yield return FirstWalkAfterDrive(ctx, scope, player, start, "a swing, released", true, false, v => released = v);
                if (ctx.Failed) yield break;
                ctx.AssertApprox(released, control, SpeedTolerance,
                    $"released: the swing adds no speed ({Observe.Text(released)} against {Observe.Text(control)})");
                yield return FirstWalkAfterDrive(ctx, scope, player, start, "a swing, taken over", true, true, v => taken = v);
                if (ctx.Failed) yield break;
                ctx.AssertApprox(taken, control, SpeedTolerance,
                    $"taken over: the swing adds no speed ({Observe.Text(taken)} against {Observe.Text(control)})");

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
