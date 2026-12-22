using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using Bench.Harness;
using HarmonyLib;
using UnityEngine;
using Volund.Contracts;
using Volund.Scenarios.Framework;
using ValheimGame = global::Game;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.CreditScenarios))]

namespace Volund.Scenarios.Groups
{
    public sealed class CreditScenarios : ScenarioGroup
    {

        private const string Me = ScenarioPlugin.Guid;
        private const string PeerGuid = ScenarioPlugin.Guid + ".peer";
        private const string DeathKey = "volund.health.death.v1";
        private const string SummaryKey = "volund.health.summary.v1";
        private const string CreditKey = "volund.health.credit.v1";
        private const long PlayerB = 7100000000001L, PlayerC = 7100000000002L, PlayerD = 7100000000003L;
        private const string Peer = "Volund.PeerChannel";
        private const string Boar = Creatures.Boar;

        private static ServerQuery s_server;
        private static ReportLog s_reports;

        public override string Name => "credit";

        public override void Register(Registrar r)
        {
            r.Scenario("volund.credit.direct", Direct, 120f);
            r.Scenario("volund.credit.status.poison", Poison, 180f);
            r.Scenario("volund.credit.status.fire", Fire, 180f);
            r.Scenario("volund.credit.status.environment", Environment, 240f);
            r.Scenario("volund.credit.displacement", Displacement, 90f);
            r.Scenario("volund.credit.corpse", Corpse, 90f);
            r.Scenario(IllFormedRow, IllFormedText, 90f);
            r.HostOnly(IllFormedRow, "kills a local creature and edits an item record in the local player's bag");
            r.Explicit("volund.credit.victim-facts", "a victim owned by the dedicated server's build: it loads no Character (server Game.cs:667-675)",
                VictimFacts, 180f);
            r.Scenario("volund.credit.player-victim", PlayerVictim, 240f);
            r.Scenario("volund.credit.write-limit", WriteLimit, 180f);
            r.Explicit("volund.credit.sync-cost", "credit switched off in the same build, and per-send framing, cadence and frame time",
                SyncCost, 300f);
            r.RestartsServer("volund.credit.sync-cost");
            r.Scenario("volund.health.floor.paths", FloorPaths, 420f);
            r.WithTestOutages("volund.health.floor.callbacks", FloorCallbacks, 240f);
            r.Scenario("volund.health.split.full", SplitFull, 180f);
            r.Scenario("volund.health.split.part", SplitPart, 240f);
            r.Scenario("volund.health.split.poison", SplitPoison, 240f);
            r.Scenario(ForeignThrowRow, ForeignThrow, 130f);
            r.HostOnly(ForeignThrowRow, "makes the local game's damage call throw for a local creature");
            r.Scenario(StaleHealRow, StaleHeal, 60f);
            r.HostOnly(StaleHealRow, "writes a local creature's health straight into its record");
            r.Scenario(HitTwiceRow, HitTwice, 60f);
            r.HostOnly(HitTwiceRow, "applies one hit object twice to a local creature");
            r.Scenario(LethalWriteRow, LethalWrite, 90f);
            r.HostOnly(LethalWriteRow, "changes the local game's health write for local creatures");
            r.Explicit("volund.pair.health.split", "a second client on the dedicated server: A hits a creature that B owns", PairSplit, 240f);
            s_splitServer = r.Query("volund-split", SplitAnswer);
            r.WithTestOutages(OutageUnchanged, OutageUnchangedRun, 420f);
            r.Explicit("volund.credit.mass-kill", "per-send ragdoll counts and bytes on the wire", MassKill, 240f);
            r.ServerCheck("volund.server.health.floor", ServerFloor, 480f);
            r.Explicit("volund.server.credit.report", "a second client (spectator) and control over the server's lookup, forwarding and restart timing",
                ServerReport, 240f);
            r.ServerCheck("volund.server.credit.request-own", RequestOwn, 240f);
            r.ServerCheck("volund.server.credit.credited", ServerCredited, 120f);
            r.ServerCheck("volund.server.credit.held-notice", HeldNotice, 180f);
            r.Explicit("volund.server.credit.request-from-server",
                "a server-side RequestHit target: the dedicated server loads no Character (server Game.cs:667-675, ZNetScene.cs:360-367)",
                RequestFromServer, 120f);
            r.Scenario("volund.credit.vanilla-server", VanillaServer, 300f);
            r.RestartsServer("volund.credit.vanilla-server");
            s_server = r.Query("volund-credit", Answer);
            foreach (string prefab in new[] { Boar, "Eikthyr", "Skeleton", "Ghost", "Draugr", "Deer", "Neck", "Greyling", "Aspect_Eikthyr" })
                r.FixturePrefab(prefab);
        }

        private static Source Src(string name, int priority = 0) => new Source(Me, "credit-" + name, priority);
        private static string KeyOf(Source s) => s.PluginGuid + "/" + s.Name;

        private static bool Ready(TestContext ctx)
        {
            ctx.Assert(Health.Installed, "owner health installed (Health.Installed)");
            ctx.Assert(Api.IsUsable(ServiceNames.DamageCredit), "damage-credit usable");
            return !ctx.Failed;
        }

        private static IEnumerator Spawn(TestContext ctx, string prefab, float degrees, Action<Character> got, float distance = 6f)
        {
            Character c = null;
            yield return Creatures.Spawn(ctx, prefab, Creatures.Beside(ctx, distance, degrees), x => c = x);
            if (c) c.GetComponent<CharacterDrop>()?.m_drops.Clear();
            got(c);
        }

        private static void SetHp(TestContext ctx, Character c, float max, float hp)
        {
            c.SetMaxHealth(max);
            c.SetHealth(hp);
            // The game skips a value equal to the one it remembers, and a fresh creature remembers its full health with none in its record.
            if (c.GetHealth() != hp && c.IsOwner()) Zdo(c).Set(ZDOVars.s_health, hp);
            float now = c.GetHealth();
            if (now != hp) ctx.Fail($"fixture: {c.name} has {R(now)} of {R(max)} HP, not {R(hp)} (owned here: {c.IsOwner()})");
        }

        private static List<Contribution> Rows(Character c)
        {
            var rows = new List<Contribution>();
            if (c) Health.ReadContributions(c, rows);
            return rows;
        }

        private static string R(double v) => v.ToString("R", CultureInfo.InvariantCulture);
        private static string R(float v) => v.ToString("R", CultureInfo.InvariantCulture);

        private static string Text(Contribution r) =>
            $"[{r.PlayerId} {r.Kind} '{r.SourceKey}' '{r.Marker}' '{r.Skill}' n={r.Count} dmg={R(r.Damage)} {R(r.FirstAt)}..{R(r.LastAt)} key={r.Contributor} summary={r.SummaryOnly}]";

        private static string Text(IEnumerable<Contribution> rows) => rows.Any() ? string.Join(" ", rows.Select(Text)) : "(no rows)";

        private static Contribution? One(TestContext ctx, IEnumerable<Contribution> rows, Func<Contribution, bool> match, string what)
        {
            var list = rows.ToList();
            var found = list.Where(match).ToList();
            if (found.Count == 1) return found[0];
            ctx.Fail($"{what}: {found.Count} matching rows in {Text(list)}");
            return null;
        }

        private static float Sum(IEnumerable<Contribution> rows) => rows.Aggregate(0f, (s, r) => s + r.Damage);

        private static HitData Plain(Character victim, HitData.DamageTypes damage, HitData.HitType type = HitData.HitType.Undefined)
        {
            var hit = new HitData { m_damage = damage, m_hitType = type };
            hit.m_point = victim.GetCenterPoint();
            hit.m_dir = -victim.transform.forward;
            return hit;
        }

        private static HitData.DamageTypes Blunt(float v) => new HitData.DamageTypes { m_blunt = v };

        private static HitData Weapon(Player attacker, Character victim, ItemDrop.ItemData weapon)
        {
            var hit = Hits.Melee(attacker, victim, weapon.GetDamage());
            hit.m_toolTier = (short)weapon.m_shared.m_toolTier;
            hit.m_skill = weapon.m_shared.m_skillType;
            hit.m_itemLevel = (short)weapon.m_quality;
            return hit;
        }

        private static ZDO Zdo(Character c) => c ? c.GetComponent<ZNetView>()?.GetZDO() : null;

        private static byte[] Summary(Character c) => Zdo(c)?.GetByteArray(SummaryKey);

        private static float Stat(PlayerStatType type) =>
            ValheimGame.instance.GetPlayerProfile().m_playerStats[0].m_stats.TryGetValue(type, out float v) ? v : 0f;

        private static readonly FieldInfo LastHit = typeof(Character).GetField("m_lastHit", BindingFlags.Instance | BindingFlags.NonPublic);
        private static HitData Last(Character c) => (HitData)LastHit.GetValue(c);

        private static readonly FieldInfo PoisonLeft = typeof(SE_Poison).GetField("m_damageLeft", BindingFlags.Instance | BindingFlags.NonPublic);

        private static bool Flagged(Character victim, Player p) => Zdo(victim).GetBool(ZDOVars.s_attackers + p.GetPlayerName());

        private static int Attackers(Character victim) => Zdo(victim).GetInt(ZDOVars.s_attackers);

        private static int Modifiers(Character victim) => Zdo(victim).GetInt(ZDOVars.s_modifiers, 5);

        private sealed class Applied : IDisposable
        {
            internal readonly List<(float Damage, Character Attacker, float After, double At)> Hits = new List<(float, Character, float, double)>();
            private readonly Character victim;
            internal Applied(Character victim)
            {
                this.victim = victim;
                victim.m_onDamaged += On;
            }
            private void On(float damage, Character attacker) =>
                Hits.Add((damage, attacker, victim ? victim.GetHealth() : float.NaN, Observe.WorldTime ?? double.NaN));
            public void Dispose()
            {
                if (victim) victim.m_onDamaged -= On;
            }
        }

        private sealed class DeathWatch : IDisposable
        {
            private readonly Character victim;
            internal bool Died;
            internal KillReport Report;
            internal bool HasLethal;
            internal LethalHit Lethal;
            internal readonly List<Contribution> Rows = new List<Contribution>();
            internal ZDOID Id;
            internal Vector3 At;
            internal DeathWatch(Character victim)
            {
                this.victim = victim;
                Id = victim.GetZDOID();
                victim.m_onDeath += On;
            }
            private void On()
            {
                Died = true;
                At = victim.transform.position;
                Health.TryReadKill(victim.GetComponent<ZNetView>(), out Report);
                HasLethal = Health.TryReadDeath(victim, out Lethal);
                Health.ReadContributions(victim, Rows);
            }
            public void Dispose()
            {
                if (victim) victim.m_onDeath -= On;
            }
        }

        private static HashSet<Ragdoll> Ragdolls() => new HashSet<Ragdoll>(UnityEngine.Object.FindObjectsByType<Ragdoll>(FindObjectsSortMode.None));

        private static Ragdoll NewRagdoll(HashSet<Ragdoll> before, Vector3 near) => UnityEngine.Object.FindObjectsByType<Ragdoll>(FindObjectsSortMode.None)
            .Where(r => r && !before.Contains(r) && (r.transform.position - near).magnitude < 8f)
            .OrderBy(r => (r.transform.position - near).sqrMagnitude).FirstOrDefault();

        private static void ClearRagdolls(Scope scope, HashSet<Ragdoll> before) => scope.Undo("new ragdolls", () =>
        {
            foreach (var r in UnityEngine.Object.FindObjectsByType<Ragdoll>(FindObjectsSortMode.None))
            {
                if (!r || before.Contains(r)) continue;
                var view = r.GetComponent<ZNetView>();
                if (view && view.IsValid() && view.IsOwner()) ZNetScene.instance.Destroy(r.gameObject);
            }
        });

        private static string Canon(KillReport k, bool marker = true) => k == null ? "(none)" : string.Join("|", new[]
        {
            k.KillId.ToString("N"), k.Victim.ToString(), k.VictimPrefab.ToString(CultureInfo.InvariantCulture),
            k.VictimPlayerId.ToString(CultureInfo.InvariantCulture), k.VictimLevel.ToString(CultureInfo.InvariantCulture),
            R(k.VictimMaxHealth), k.VictimTamed ? "tamed" : "untamed", R(k.At), R(k.Position.X), R(k.Position.Y), R(k.Position.Z),
            k.Lethal.HitId.ToString("N"), k.Lethal.Kind, k.Lethal.AttackerId, k.Lethal.ToolTier.ToString(CultureInfo.InvariantCulture),
            marker ? k.Lethal.Marker : "-", marker ? (k.LethalMarkerComplete ? "complete" : "incomplete") : "-",
            string.Join(";", k.Contributions.Select(Text)),
        });

        private static void SameReport(TestContext ctx, KillReport expected, KillReport actual, string what)
        {
            if (expected == null || actual == null)
            {
                ctx.Fail($"{what}: a report is missing (expected {expected != null}, actual {actual != null})");
                return;
            }
            ctx.AssertEqual(Canon(actual), Canon(expected), what + ", field for field");
        }

        private static Harmony Probes(Scope scope, string what)
        {
            var harmony = new Harmony(Me + ".credit." + what);
            scope.Undo("observation patches " + what, () => harmony.UnpatchSelf());
            return harmony;
        }

        private static HarmonyMethod Method(string name) =>
            new HarmonyMethod(typeof(CreditScenarios).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static MethodInfo GameMethod(Type type, string name, params Type[] args) =>
            (args.Length == 0 ? AccessTools.DeclaredMethod(type, name) : AccessTools.DeclaredMethod(type, name, args))
            ?? throw new MissingMethodException(type.Name, name);

        private static SE_Stats FixtureEffect(Scope scope, string name, float healthPerTick)
        {
            var se = ScriptableObject.CreateInstance<SE_Stats>();
            se.name = name;
            se.m_name = name;
            se.m_ttl = 30f;
            se.m_tickInterval = healthPerTick != 0f ? 1f : 0f;
            se.m_healthPerTick = healthPerTick;
            se.m_healthPerTickMinHealthPercentage = 0f;
            se.m_hitType = HitData.HitType.Undefined;
            ObjectDB.instance.m_StatusEffects.Add(se);
            scope.Undo("fixture status effect " + name, () =>
            {
                if (ObjectDB.instance) ObjectDB.instance.m_StatusEffects.Remove(se);
                UnityEngine.Object.Destroy(se);
            });
            return se;
        }

        private static IEnumerator NextTick(TestContext ctx, Applied applied, float seconds, string what)
        {
            int had = applied.Hits.Count;
            yield return Waits.Until(ctx, () => applied.Hits.Count > had, seconds, what);
        }

        private static IEnumerator Ask(TestContext ctx, string[] args, Action<ServerReply> got) => s_server.Ask(ctx, args, got, 15f);

        private static IEnumerator Poll(TestContext ctx, string[] args, Func<ServerReply, bool> done, float seconds, Action<ServerReply> got)
        {
            float end = Time.realtimeSinceStartup + seconds;
            ServerReply last = null;
            while (true)
            {
                ServerReply reply = null;
                yield return s_server.Send(args, r => reply = r);
                if (reply.Error == null)
                {
                    last = reply;
                    if (done(reply)) break;
                }
                if (Time.realtimeSinceStartup >= end)
                {
                    if (reply.Error != null) ctx.Fail($"server query {s_server.Name}: {reply.Error}");
                    break;
                }
                yield return ctx.WaitRealtime(0.5f);
            }
            got(last);
        }

        private static string[] Args(params object[] values) =>
            values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)).ToArray();

        private static IEnumerator Direct(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ClearRagdolls(scope, Ragdolls());
                Character a = null, over = null, plainDirect = null, tagDirect = null, plainRouted = null, tagRouted = null, biter = null;
                yield return Spawn(ctx, Boar, 30f, x => a = x);
                yield return Spawn(ctx, Boar, 60f, x => over = x);
                yield return Spawn(ctx, Boar, 90f, x => plainDirect = x);
                yield return Spawn(ctx, Boar, 120f, x => tagDirect = x);
                yield return Spawn(ctx, Boar, 150f, x => plainRouted = x);
                yield return Spawn(ctx, Boar, 180f, x => tagRouted = x);
                yield return Spawn(ctx, Boar, 210f, x => biter = x);
                if (ctx.Failed) yield break;
                var sword = ctx.GiveItem("SwordBronze");
                if (sword == null) { ctx.Fail("no SwordBronze to hit with"); yield break; }

                SetHp(ctx, a, 1000f, 1000f);
                var applied = scope.Add("damage log", new Applied(a));
                ctx.Assert(Rows(a).Count == 0, "an untouched victim has no rows");
                float before = a.GetHealth();
                Hits.Land(a, Weapon(player, a, sword));
                float after = a.GetHealth();
                ctx.AssertEqual(applied.Hits.Count, 1, "the weapon hit is applied once");
                ctx.Assert(after < before, $"the weapon hit removed HP ({R(before)} -> {R(after)})");
                var rows = Rows(a);
                ctx.AssertEqual(rows.Count, 1, "one row after one weapon hit: " + Text(rows));
                var row = One(ctx, rows, x => x.Kind == ContributionKind.Hit, "the weapon hit's row");
                if (row is Contribution hit && applied.Hits.Count == 1)
                {
                    ctx.AssertEqual(hit.PlayerId, player.GetPlayerID(), "player ID is the attacker's record");
                    ctx.AssertEqual(hit.Contributor, Peers.KeyOf(player), "contributor is the attacker's object key");
                    ctx.AssertEqual(hit.SourceKey, "", "a native hit has no source key");
                    ctx.AssertEqual(hit.Marker, "", "a native hit has no marker");
                    ctx.AssertEqual(hit.Skill, sword.m_shared.m_skillType.ToString(), "the skill is the weapon's");
                    ctx.AssertEqual(hit.Count, 1, "count one");
                    ctx.AssertEqual(hit.FirstAt, applied.Hits[0].At, "first time is the world time the hit was applied at");
                    ctx.AssertEqual(hit.LastAt, applied.Hits[0].At, "last time is the world time the hit was applied at");
                    ctx.AssertEqual(hit.Damage, before - after, "damage is HP before minus HP after");
                    ctx.Assert(!hit.SummaryOnly, "an owner-witnessed row");
                }

                SetHp(ctx, over, 1000f, 7f);
                var overHit = Weapon(player, over, sword);
                ctx.Assert(overHit.GetTotalDamage() > 7f, "the overkill hit is larger than the HP left");
                Hits.Land(over, overHit);
                ctx.AssertEqual(over.GetHealth(), 0f, "the overkill hit leaves no HP");
                var overRow = One(ctx, Rows(over), x => x.Kind == ContributionKind.Hit, "the overkill row");
                if (overRow is Contribution o) ctx.AssertEqual(o.Damage, 7f, "overkill credits only the remaining 7 HP");

                var shield = ctx.GiveItem("ShieldWood");
                if (shield == null) { ctx.Fail("no ShieldWood to block with"); yield break; }
                player.EquipItem(shield);
                yield return ctx.WaitFrames(2);
                var control = Hits.Melee(biter, player, Blunt(1f));
                control.m_dir = -player.transform.forward;
                control.m_blockable = true;
                var playerRows = Rows(player).Count;
                float pBefore = player.GetHealth();
                Hits.Land(player, control);
                ctx.Assert(player.GetHealth() < pBefore, "control: the same unblocked hit removes HP");
                ctx.AssertEqual(Rows(player).Count, playerRows + 1, "control: the unblocked hit adds a row");
                var rowsBefore = Text(Rows(player));
                Block(player, true);
                ctx.Assert(player.IsBlocking(), "the player is blocking (Humanoid.IsBlocking, Humanoid.cs:1878-1889)");
                var blocked = Hits.Melee(biter, player, Blunt(1f));
                blocked.m_dir = -player.transform.forward;
                blocked.m_blockable = true;
                float bBefore = player.GetHealth();
                Hits.Land(player, blocked);
                Block(player, false);
                ctx.AssertEqual(player.GetHealth(), bBefore, "the blocked hit removes no HP");
                ctx.AssertEqual(Text(Rows(player)), rowsBefore, "the blocked hit adds nothing to the ledger");

                var tag = new CreditTag(PlayerB, Src("direct"), "tagged");
                foreach (var c in new[] { plainDirect, tagDirect, plainRouted, tagRouted }) SetHp(ctx, c, 1000f, 1000f);
                yield return ctx.WaitFrames(1);
                CompareTagged(ctx, player, plainDirect, tagDirect, sword, tag, routed: false);
                CompareTagged(ctx, player, plainRouted, tagRouted, sword, tag, routed: true);

                var big = new CreditTag(PlayerB, Src("direct"), new string('m', 65));
                foreach (bool routed in new[] { true, false })
                {
                    string how = routed ? "routed" : "direct";
                    float hp = tagRouted.GetHealth();
                    string ledger = Text(Rows(tagRouted));
                    float hits = Stat(PlayerStatType.EnemyHits);
                    int flags = Attackers(tagRouted);
                    var oversized = Weapon(player, tagRouted, sword);
                    bool ok = routed ? Health.TryHit(tagRouted, oversized, big, out var status) : Health.TryDamage(tagRouted, oversized, null, big, out status);
                    ctx.Assert(!ok, $"{how}: a 65-byte marker is not submitted");
                    ctx.AssertEqual(status, HealthSubmission.CreditTooLarge, $"{how}: a 65-byte marker answers CreditTooLarge");
                    ctx.AssertEqual(tagRouted.GetHealth(), hp, $"{how}: HP unchanged");
                    ctx.AssertEqual(Text(Rows(tagRouted)), ledger, $"{how}: ledger unchanged");
                    ctx.AssertEqual(Stat(PlayerStatType.EnemyHits), hits, $"{how}: the player's hit statistic unchanged (Character.cs:2259-2263)");
                    ctx.AssertEqual(Attackers(tagRouted), flags, $"{how}: attacker count unchanged");
                }
                yield return ctx.WaitFrames(1);
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static void Block(Player player, bool on)
        {
            player.SetControls(Vector3.zero, false, false, false, false, false, on, false, false, false, false);
            if (player.IsBlocking() != on)
                player.SetControls(Vector3.zero, false, false, false, false, true, on, false, false, false, false);
        }

        private static void CompareTagged(TestContext ctx, Player player, Character plain, Character tagged, ItemDrop.ItemData sword, CreditTag tag, bool routed)
        {
            string how = routed ? "routed" : "direct";
            float p0 = plain.GetHealth(), t0 = tagged.GetHealth();
            bool ok1 = routed ? Health.TryHit(plain, Weapon(player, plain, sword), out var s1) : Health.TryDamage(plain, Weapon(player, plain, sword), null, out s1);
            bool ok2 = routed ? Health.TryHit(tagged, Weapon(player, tagged, sword), tag, out var s2) : Health.TryDamage(tagged, Weapon(player, tagged, sword), null, tag, out s2);
            ctx.Assert(ok1 && s1 == HealthSubmission.Submitted, $"{how}: untagged hit submitted ({s1})");
            ctx.Assert(ok2 && s2 == HealthSubmission.Submitted, $"{how}: tagged hit submitted ({s2})");
            ctx.AssertEqual(t0 - tagged.GetHealth(), p0 - plain.GetHealth(), $"{how}: the tagged hit removes the same HP");
            ctx.AssertEqual(Flagged(tagged, player), Flagged(plain, player), $"{how}: the same attacker flag");
            ctx.AssertEqual(Attackers(tagged), Attackers(plain), $"{how}: the same attacker count");
            ctx.AssertEqual(Modifiers(tagged), Modifiers(plain), $"{how}: the same kill modifiers");
            ctx.AssertEqual(Last(tagged)?.GetAttacker(), (Character)player, $"{how}: the tagged hit keeps its native attacker");
            ctx.AssertEqual(Last(tagged)?.m_hitType, Last(plain)?.m_hitType, $"{how}: the same last hit type");
            var pr = One(ctx, Rows(plain), x => true, $"{how}: the untagged row");
            var tr = One(ctx, Rows(tagged), x => true, $"{how}: the tagged row");
            if (pr is Contribution a && tr is Contribution b)
            {
                ctx.AssertEqual(a.PlayerId, player.GetPlayerID(), $"{how}: untagged credits the attacker");
                ctx.AssertEqual(b.PlayerId, PlayerB, $"{how}: tagged credits the named player");
                ctx.AssertEqual(b.SourceKey, KeyOf(tag.Source), $"{how}: tagged row's source key");
                ctx.AssertEqual(b.Marker, "tagged", $"{how}: tagged row's marker");
                ctx.AssertEqual(a.SourceKey + a.Marker, "", $"{how}: untagged row has no source or marker");
                ctx.AssertEqual(b.Kind, a.Kind, $"{how}: the same kind");
                ctx.AssertEqual(b.Damage, a.Damage, $"{how}: the same damage");
                ctx.AssertEqual(b.Contributor, a.Contributor, $"{how}: the same contributor key");
                ctx.AssertEqual(b.Skill, a.Skill, $"{how}: the same skill");
                ctx.AssertEqual(b.Count, a.Count, $"{how}: the same count");
            }
        }

        private static int Ticks(Character c, long player) =>
            Rows(c).Where(x => x.Kind == ContributionKind.StatusTick && x.PlayerId == player).Sum(x => x.Count);

        private static bool Has(Character c, int hash) => c && c.GetSEMan().HaveStatusEffect(hash);

        private static string FindPrefab(Func<Character, bool> fits, params string[] preferred)
        {
            var scene = ZNetScene.instance;
            foreach (string name in preferred)
            {
                var c = scene.GetPrefab(name)?.GetComponent<Character>();
                if (c && !(c is Player) && Registrar.IsDeclaredFixture(name) && fits(c)) return name;
            }
            return scene.m_prefabs.Where(p => p && Registrar.IsDeclaredFixture(p.name) && p.GetComponent<Character>() is Character c && !(c is Player) && !c.IsBoss() && fits(c))
                .Select(p => p.name).OrderBy(n => n, StringComparer.Ordinal).FirstOrDefault();
        }

        private static bool Normal(HitData.DamageModifier m) => m == HitData.DamageModifier.Normal;

        private static readonly FieldInfo SmokeCheckTimer = AccessTools.Field(typeof(Character), "m_smokeCheckTimer");

        private static void AddSmoke(Character v)
        {
            if (SmokeCheckTimer == null)
                throw new InvalidOperationException("Character.m_smokeCheckTimer is missing: the smoke fixture cannot keep Smoked until its first tick");
            SmokeCheckTimer.SetValue(v, 0f);
            v.GetSEMan().AddStatusEffect(SEMan.s_statusEffectSmoked, resetTime: true);
        }

        private static IEnumerator Poison(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            long a = player.GetPlayerID();
            int poison = SEMan.s_statusEffectPoison;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ClearRagdolls(scope, Ragdolls());
                Character v = null, immune = null;
                yield return Spawn(ctx, Boar, 60f, x => v = x);
                if (ctx.Failed) yield break;
                if (!Normal(v.m_damageModifiers.m_poison) || ValheimGame.m_worldLevel > 0)
                {
                    ctx.Fail($"the fixture needs a Normal poison modifier and world level 0 (found {v.m_damageModifiers.m_poison}, level {ValheimGame.m_worldLevel})");
                    yield break;
                }
                SetHp(ctx, v, 100000f, 100000f);
                var applied = scope.Add("damage log", new Applied(v));
                var tagB = new CreditTag(PlayerB, Src("poison"));

                Hits.Land(v, Hits.Melee(player, v, new HitData.DamageTypes { m_poison = 200f }));
                ctx.Assert(Has(v, poison), "A's dose installs poison");
                yield return Waits.Until(ctx, () => Ticks(v, a) >= 1, 5f, "A's first poison tick is credited to A");
                SE_Poison Effect() => v.GetSEMan().GetStatusEffect(poison) as SE_Poison;
                float Left() => (float)PoisonLeft.GetValue(Effect());

                float left = Left();
                Submit(ctx, v, Plain(v, new HitData.DamageTypes { m_poison = left / 4f }), tagB, "B's weaker dose");
                ctx.AssertEqual(Left(), left, "the game kept the stronger remaining dose");
                int aTicks = Ticks(v, a);
                yield return NextTick(ctx, applied, 5f, "the next poison tick");
                ctx.AssertEqual(Ticks(v, a), aTicks + 1, "after B's weaker dose the next tick credits A");
                ctx.AssertEqual(Ticks(v, PlayerB), 0, "B has no tick after a weaker dose");

                left = Left();
                Submit(ctx, v, Plain(v, new HitData.DamageTypes { m_poison = left }), tagB, "B's equal dose");
                ctx.AssertEqual(Left(), left, "the equal dose is the remaining dose");
                yield return Waits.Until(ctx, () => Ticks(v, PlayerB) >= 1, 5f, "after B's equal dose a tick credits B");
                aTicks = Ticks(v, a);
                yield return NextTick(ctx, applied, 5f, "a later poison tick");
                ctx.AssertEqual(Ticks(v, a), aTicks, "A has no tick after B's equal dose");

                Hits.Land(v, Hits.Melee(player, v, new HitData.DamageTypes { m_poison = Left() * 2f }));
                aTicks = Ticks(v, a);
                yield return Waits.Until(ctx, () => Ticks(v, a) > aTicks, 5f, "A's stronger dose is credited to A");
                int bTicks = Ticks(v, PlayerB);
                Submit(ctx, v, Plain(v, new HitData.DamageTypes { m_poison = Left() * 2f }), tagB, "B's stronger dose");
                yield return Waits.Until(ctx, () => Ticks(v, PlayerB) > bTicks, 5f, "after B's stronger dose a tick credits B");
                aTicks = Ticks(v, a);
                yield return NextTick(ctx, applied, 5f, "a later poison tick");
                ctx.AssertEqual(Ticks(v, a), aTicks, "A has no tick after B's stronger dose");

                var death = scope.Add("death watch", new DeathWatch(v));
                v.SetHealth(0.5f);
                yield return Waits.Until(ctx, () => death.Died, 10f, "the poison tick kills the victim");
                if (death.Died)
                {
                    ctx.Assert(death.HasLethal, "the lethal hit is recorded");
                    ctx.AssertEqual(death.Lethal.Kind, HitData.HitType.Poisoned.ToString(), "lethal kind Poisoned (SE_Poison.cs:37)");
                    ctx.Assert(death.Report != null, "the owner's report at death");
                    if (death.Report != null)
                    {
                        ctx.AssertEqual(death.Report.KillId, death.Lethal.HitId, "the report's kill ID is the lethal hit's ID");
                        One(ctx, death.Report.Contributions, x => x.Kind == ContributionKind.StatusTick && x.PlayerId == PlayerB,
                            "B's StatusTick contribution in the lethal report");
                    }
                }

                string immunePrefab = FindPrefab(c => c.m_damageModifiers.m_poison == HitData.DamageModifier.Immune, "Skeleton", "Ghost", "Draugr");
                if (immunePrefab == null) { ctx.Fail("no creature immune to poison"); yield break; }
                yield return Spawn(ctx, immunePrefab, 150f, x => immune = x);
                if (!immune) yield break;
                SetHp(ctx, immune, 100000f, 100000f);
                var immuneLog = scope.Add("immune damage log", new Applied(immune));
                Hits.Land(immune, Hits.Melee(player, immune, new HitData.DamageTypes { m_poison = 200f }));
                ctx.Assert(!Has(immune, poison), $"{immunePrefab}: A's dose installs no poison");
                yield return Waits.Never(ctx, () => Rows(immune).Count != 0, 3f, $"{immunePrefab}: no row after A's dose");
                var bare = immune.GetSEMan().AddStatusEffect(poison) as SE_Poison;
                if (bare == null) { ctx.Fail("could not install poison directly"); yield break; }
                bare.AddDamage(200f);
                yield return Waits.Until(ctx, () => Ticks(immune, 0) >= 1, 5f, $"{immunePrefab}: the bare effect ticks anonymously");
                ctx.AssertEqual(Ticks(immune, a), 0, $"{immunePrefab}: no tick credited to A");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static void Submit(TestContext ctx, Character v, HitData hit, CreditTag tag, string what)
        {
            bool ok = Health.TryHit(v, hit, tag, out var status);
            ctx.Assert(ok && status == HealthSubmission.Submitted, $"{what} submitted ({status})");
        }

        private static IEnumerator Fire(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            long a = player.GetPlayerID();
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ctx.Assert(SEMan.s_statusEffectSpirit != SEMan.s_statusEffectBurning, "spirit has its own effect hash (SEMan.cs:38, 48)");
                string prefab = FindPrefab(c => Normal(c.m_damageModifiers.m_fire) && Normal(c.m_damageModifiers.m_spirit), Boar, "Deer", "Neck", "Greyling");
                if (prefab == null || ValheimGame.m_worldLevel > 0) { ctx.Fail("no creature with Normal fire and spirit modifiers at world level 0"); yield break; }
                foreach (var (hash, channel) in new[] { (SEMan.s_statusEffectBurning, "fire"), (SEMan.s_statusEffectSpirit, "spirit") })
                {
                    Character v = null, cold = null;
                    yield return Spawn(ctx, prefab, channel == "fire" ? 60f : 120f, x => v = x);
                    yield return Spawn(ctx, prefab, channel == "fire" ? 180f : 240f, x => cold = x);
                    if (ctx.Failed) yield break;
                    SetHp(ctx, v, 100000f, 100000f);
                    SetHp(ctx, cold, 100000f, 100000f);
                    var applied = scope.Add(channel + " damage log", new Applied(v));
                    var tagB = new CreditTag(PlayerB, Src(channel));
                    HitData.DamageTypes Dose(float d) => channel == "fire" ? new HitData.DamageTypes { m_fire = d } : new HitData.DamageTypes { m_spirit = d };

                    Hits.Land(v, Hits.Melee(player, v, Dose(100f)));
                    ctx.Assert(Has(v, hash), $"{channel}: A's dose installs the effect");
                    yield return Waits.Until(ctx, () => Ticks(v, a) >= 1, 5f, $"{channel}: A's tick is credited to A");

                    Submit(ctx, cold, Plain(cold, Dose(0.01f)), tagB, $"{channel}: B's tiny first dose");
                    ctx.Assert(!Has(cold, hash), $"{channel}: the tiny first dose leaves no effect");
                    yield return Waits.Never(ctx, () => Rows(cold).Count != 0, 2.5f, $"{channel}: no credited tick after the tiny dose");

                    Submit(ctx, v, Plain(v, Dose(100f)), tagB, $"{channel}: B's addition");
                    yield return Waits.Until(ctx, () => Ticks(v, PlayerB) >= 1, 5f, $"{channel}: after B's addition a tick credits B");
                    int aTicks = Ticks(v, a);
                    yield return NextTick(ctx, applied, 5f, $"{channel}: a later tick");
                    ctx.AssertEqual(Ticks(v, a), aTicks, $"{channel}: A has no tick after B's addition");
                }

                Character both = null;
                yield return Spawn(ctx, prefab, 300f, x => both = x);
                if (!both) yield break;
                SetHp(ctx, both, 100000f, 100000f);
                Hits.Land(both, Hits.Melee(player, both, new HitData.DamageTypes { m_fire = 100f }));
                Submit(ctx, both, Plain(both, new HitData.DamageTypes { m_spirit = 100f }), new CreditTag(PlayerB, Src("spirit")), "B's spirit dose");
                ctx.Assert(Has(both, SEMan.s_statusEffectBurning) && Has(both, SEMan.s_statusEffectSpirit), "burning and spirit are separate effects");
                yield return Waits.Until(ctx, () => Ticks(both, a) >= 1 && Ticks(both, PlayerB) >= 1, 5f,
                    "burning ticks credit A while spirit ticks credit B");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator Environment(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            long a = player.GetPlayerID();
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                Character v = null;
                yield return Spawn(ctx, Boar, 60f, x => v = x);
                if (!v) yield break;
                SetHp(ctx, v, 100000f, 100000f);
                var seman = v.GetSEMan();
                var applied = scope.Add("damage log", new Applied(v));
                var tagB = new CreditTag(PlayerB, Src("environment"));

                var smokeAsset = ObjectDB.instance.GetStatusEffect(SEMan.s_statusEffectSmoked) as SE_Smoke;
                if (smokeAsset == null || !(smokeAsset.m_damage.GetTotalDamage() > 0.1f)) { ctx.Fail("the game's Smoked effect deals no damage"); yield break; }
                AddSmoke(v);
                yield return Waits.Until(ctx, () => Ticks(v, 0) >= 1, 6f, "an environmental smoke tick is an anonymous StatusTick row");
                seman.RemoveStatusEffect(SEMan.s_statusEffectSmoked, quiet: true);

                var wetAsset = ObjectDB.instance.GetStatusEffect(SEMan.s_statusEffectWet) as SE_Wet;
                if (wetAsset == null || !(wetAsset.m_waterDamage > 0.1f)) { ctx.Fail("the game's Wet effect deals no water damage"); yield break; }
                v.m_tolerateWater = false;
                int anon = Ticks(v, 0);
                seman.AddStatusEffect(SEMan.s_statusEffectWet, resetTime: true);
                yield return Waits.Until(ctx, () => Ticks(v, 0) > anon, 6f, "an environmental wet tick is an anonymous StatusTick row");

                Submit(ctx, v, new HitData { m_statusEffectHash = SEMan.s_statusEffectWet, m_point = v.GetCenterPoint() }, tagB, "B's wet reset");
                yield return Waits.Until(ctx, () => Ticks(v, PlayerB) >= 1, 6f, "after B's wet reset a wet tick credits B");
                anon = Ticks(v, 0);
                yield return NextTick(ctx, applied, 6f, "a later wet tick");
                ctx.AssertEqual(Ticks(v, 0), anon, "no anonymous wet tick after B's reset");
                seman.RemoveStatusEffect(SEMan.s_statusEffectWet, quiet: true);

                var drain = FixtureEffect(scope, "VolundCreditDrain", -2f);
                Hits.Land(v, new HitData { m_statusEffectHash = drain.NameHash(), m_point = v.GetCenterPoint() }.Also(h => h.SetAttacker(player)));
                ctx.Assert(Has(v, drain.NameHash()), "A's explicit stats effect is installed");
                yield return Waits.Until(ctx, () => Ticks(v, a) >= 1, 6f, "A's explicit stats tick credits A");
                int bTicks = Ticks(v, PlayerB);
                Submit(ctx, v, new HitData { m_statusEffectHash = drain.NameHash(), m_point = v.GetCenterPoint() }, tagB, "B's stats reset");
                yield return Waits.Until(ctx, () => Ticks(v, PlayerB) > bTicks, 6f, "after B's stats reset a tick credits B");
                int aTicks = Ticks(v, a);
                yield return NextTick(ctx, applied, 6f, "a later stats tick");
                ctx.AssertEqual(Ticks(v, a), aTicks, "A has no stats tick after B's reset");
                seman.RemoveStatusEffect(drain.NameHash(), quiet: true);

                Hits.Land(v, Hits.Melee(player, v, new HitData.DamageTypes { m_fire = 30f }));
                yield return Waits.Until(ctx, () => Ticks(v, a) > aTicks, 5f, "A's burn ticks for A");
                yield return Waits.Until(ctx, () => !Has(v, SEMan.s_statusEffectBurning), 60f, "A's burn expires");
                seman.AddStatusEffect(SEMan.s_statusEffectBurning, resetTime: true);
                var fresh = seman.GetStatusEffect(SEMan.s_statusEffectBurning) as SE_Burning;
                if (fresh == null) { ctx.Fail("lava's burn was not installed"); yield break; }
                fresh.AddFireDamage(30f);
                aTicks = Ticks(v, a);
                anon = Ticks(v, 0);
                yield return Waits.Until(ctx, () => Ticks(v, 0) > anon, 5f, "lava's fresh burn ticks anonymously");
                ctx.AssertEqual(Ticks(v, a), aTicks, "lava's fresh burn does not credit A");
                seman.RemoveStatusEffect(SEMan.s_statusEffectBurning, quiet: true);

                Hits.Land(v, Hits.Melee(player, v, new HitData.DamageTypes { m_fire = 100f }));
                yield return Waits.Until(ctx, () => Ticks(v, a) > aTicks, 5f, "A's new burn ticks for A");
                seman.AddStatusEffect(SEMan.s_statusEffectBurning, resetTime: true);
                aTicks = Ticks(v, a);
                anon = Ticks(v, 0);
                yield return NextTick(ctx, applied, 5f, "a tick after lava's refresh");
                ctx.AssertEqual(Ticks(v, a), aTicks + 1, "lava's refresh keeps A");
                ctx.AssertEqual(Ticks(v, 0), anon, "lava's refresh adds no anonymous tick");
                seman.RemoveStatusEffect(SEMan.s_statusEffectBurning, quiet: true);
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator Displacement(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ClearRagdolls(scope, Ragdolls());
                Character v = null, pusher = null, w = null, x = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                yield return Spawn(ctx, Boar, 120f, c => pusher = c);
                yield return Spawn(ctx, Boar, 180f, c => w = c);
                yield return Spawn(ctx, Boar, 240f, c => x = c);
                if (ctx.Failed) yield break;
                SetHp(ctx, v, 1000f, 300f);
                SetHp(ctx, w, 1000f, 1000f);
                SetHp(ctx, x, 1000f, 1000f);

                var push = new CreditTag(PlayerB, Src("push"), "impact");
                double pushedAt = Observe.WorldTime ?? double.NaN;
                ctx.Assert(Health.RecordContribution(v, push, Peers.KeyOf(pusher), ContributionKind.Displacement), "the push is recorded");
                var d = One(ctx, Rows(v), r => r.Kind == ContributionKind.Displacement, "the displacement row");
                if (d is Contribution disp)
                {
                    ctx.AssertEqual(disp.Damage, 0f, "displacement has zero damage");
                    ctx.AssertEqual(disp.Count, 1, "displacement count one");
                    ctx.AssertEqual(disp.SourceKey, KeyOf(push.Source), "displacement has the submitted source");
                    ctx.AssertEqual(disp.Marker, "impact", "displacement has the submitted marker");
                    ctx.AssertEqual(disp.PlayerId, PlayerB, "displacement credits the tagged player");
                    ctx.AssertEqual(disp.Contributor, Peers.KeyOf(pusher), "displacement keeps the given contributor key");
                    ctx.AssertEqual(disp.FirstAt, pushedAt, "displacement time is the world time it was recorded");
                }
                yield return Waits.WorldSeconds(ctx, 1.0, 10f);

                var death = scope.Add("death watch", new DeathWatch(v));
                var fall = Plain(v, new HitData.DamageTypes { m_damage = 5000f }, HitData.HitType.Fall);
                fall.SetAttacker(pusher);
                float before = v.GetHealth();
                bool ok = Health.TryHit(v, fall, new CreditTag(PlayerB, Src("fall")), out var status);
                ctx.Assert(ok && status == HealthSubmission.Submitted, $"the fatal fall is submitted ({status})");
                yield return Waits.Until(ctx, () => death.Died, 5f, "the fall kills the victim");
                if (death.Died)
                {
                    ctx.AssertEqual(death.Rows.Count, 2, "a push and a fall give two rows: " + Text(death.Rows));
                    var f = One(ctx, death.Rows, r => r.Kind == ContributionKind.Fall, "the fall row");
                    if (f is Contribution fr)
                    {
                        ctx.AssertEqual(fr.PlayerId, PlayerB, "the fall has the tagged player");
                        ctx.AssertEqual(fr.Damage, before, "the fall credits the HP it actually removed");
                        ctx.Assert(fr.LastAt > pushedAt, $"the fall is later than the push ({R(fr.LastAt)} > {R(pushedAt)})");
                        ctx.AssertEqual(fr.SourceKey, KeyOf(Src("fall")), "the fall's source key");
                    }
                    ctx.Assert(death.HasLethal, "the lethal hit is recorded");
                    ctx.AssertEqual(death.Lethal.Kind, HitData.HitType.Fall.ToString(), "the lethal kind is Fall");
                    ctx.AssertEqual(death.Lethal.AttackerId, pusher.GetZDOID().ToString(), "the lethal hit keeps its native attacker");
                }

                string ledger = Text(Rows(x));
                bool? inside = null;
                scope.Add("final rule", Health.Intercept(Src("inside"), DamageStage.Final, (cause, amount) =>
                {
                    if (ReferenceEquals(cause.Victim, w) && inside == null) inside = Health.RecordContribution(x, push);
                    return DamageChange.Keep;
                }));
                Health.TryHit(w, Plain(w, Blunt(5f)), out _);
                ctx.AssertEqual(inside, (bool?)false, "displacement recorded inside a callback is refused");
                ctx.AssertEqual(Text(Rows(x)), ledger, "the ledger is unchanged after the refused callback record");
                ctx.Assert(!Health.RecordContribution(x, push, default, ContributionKind.Hit), "displacement recorded with another kind is refused");
                ctx.AssertEqual(Text(Rows(x)), ledger, "the ledger is unchanged after the refused kind");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator HandBack(TestContext ctx, Character c, string what)
        {
            var view = c.GetComponent<ZNetView>();
            long away = HarnessMode.ClientOfServer && ZNet.instance.GetServerPeer() != null ? ZNet.instance.GetServerPeer().m_uid : 1L;
            view.GetZDO().SetOwner(away);
            ctx.Assert(!view.IsOwner(), what + ": the record has another owner");
            yield return Waits.Until(ctx, () => c && view.IsValid() && view.IsOwner(), 10f, what + ": the game's sweep gives the record back");
        }

        private static IEnumerator Corpse(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var ragdolls = Ragdolls();
                ClearRagdolls(scope, ragdolls);
                Character v = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                if (!v) yield break;
                SetHp(ctx, v, 1000f, 1000f);
                var key = Peers.KeyOf(v);
                var id = v.GetZDOID();
                int prefab = Zdo(v).GetPrefab();

                Submit(ctx, v, Plain(v, Blunt(10f)), new CreditTag(PlayerB, Src("corpse"), "first"), "B's hit");
                ctx.Assert(Summary(v) != null, "B's new row is published");
                yield return HandBack(ctx, v, "handoff");
                var inherited = Rows(v);
                ctx.Assert(inherited.Any(r => r.SummaryOnly && r.PlayerId == PlayerB), "after the handoff the ledger inherits B's summary row: " + Text(inherited));
                Submit(ctx, v, Plain(v, Blunt(10f)), new CreditTag(PlayerC, Src("corpse"), "second"), "C's hit");

                var death = scope.Add("death watch", new DeathWatch(v));
                bool ok = Health.TryDamage(v, Plain(v, Blunt(5000f)), "corpse-marker", new CreditTag(PlayerD, Src("corpse"), "last"), out var status);
                ctx.Assert(ok && status == HealthSubmission.Submitted, $"the lethal direct hit is submitted ({status})");
                yield return Waits.Until(ctx, () => death.Died, 5f, "the victim dies");
                if (!death.Died || death.Report == null) { ctx.Fail("no owner report at death"); yield break; }
                var report = death.Report;
                ctx.AssertEqual(report.KillId, death.Lethal.HitId, "kill ID is the lethal hit's ID");
                ctx.AssertEqual(report.Victim, key, "victim key");
                ctx.AssertEqual(report.VictimPrefab, prefab, "victim prefab");
                ctx.AssertEqual(report.VictimPlayerId, 0L, "a creature has no player ID");
                ctx.AssertEqual(report.Lethal.Marker, "corpse-marker", "the lethal marker");
                ctx.Assert(report.LethalMarkerComplete, "the marker is complete");
                ctx.Assert(report.Contributions.Any(r => r.SummaryOnly), "the report keeps the inherited row: " + Text(report.Contributions));
                ctx.AssertEqual(report.Contributions.Count(r => !r.SummaryOnly), 2, "the report keeps both exact rows");

                Ragdoll corpse = null;
                yield return Waits.Until(ctx, () => (corpse = NewRagdoll(ragdolls, death.At)) != null, 5f, "the victim's ragdoll is loaded");
                if (corpse == null) yield break;
                KillReport read = null;
                yield return Waits.Until(ctx, () => Health.TryReadKill(corpse.GetComponent<ZNetView>(), out read), 5f, "the ragdoll carries a report");
                SameReport(ctx, report, read, "the ragdoll's report matches the owner's");
                yield return Waits.Until(ctx, () => ZDOMan.instance.GetZDO(id) == null, 5f, "the creature's record disappears with it");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private const string IllFormedRow = "volund.text.ill-formed";
        private const string LoneSurrogate = "\uD800";
        private const string SurrogatePair = "\uD83D\uDE00";

        private static bool GameWrites(Action<ZPackage> write, out Exception error)
        {
            error = null;
            try { write(new ZPackage()); return true; }
            catch (Exception e) { error = e; return false; }
        }

        private static IEnumerator NoWorldSave(TestContext ctx) =>
            Waits.Until(ctx, () => !ZNet.instance.IsSaving(), 60f, "no world save is running");

        private static bool GameSaves(ZDO zdo, out Exception error)
        {
            if (ZNet.instance.IsSaving())
            {
                error = new InvalidOperationException("fixture: a world save is running");
                return false;
            }
            // ZDO.Save reads a copy of all objects' values that exists only between these two calls, and the save thread reads the same one.
            ZDOExtraData.PrepareSave();
            try { return GameWrites(zdo.Save, out error); }
            finally { ZDOExtraData.ClearSave(); }
        }

        private static void SavesOnlyWellFormed(TestContext ctx, ZDO zdo, string what)
        {
            ctx.Assert(GameSaves(zdo, out var error), $"{what}'s object saves: {error}");
            int probe = "volund.test.ill-formed".GetStableHashCode();
            bool saved;
            Exception thrown;
            zdo.Set(probe, LoneSurrogate);
            try { saved = GameSaves(zdo, out thrown); }
            finally { zdo.RemoveString(probe); }
            ctx.Assert(!saved && thrown is EncoderFallbackException,
                $"control: {what}'s object does not save with an unpaired surrogate in one of its strings ({thrown?.GetType().Name ?? "no exception"})");
        }

        private static IEnumerator IllFormedText(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            if (!player) { ctx.Fail("fixture: no local player"); yield break; }
            ctx.Assert(GameWrites(p => p.Write(SurrogatePair), out var refused), "the game's writer takes a surrogate pair: " + refused);
            GameWrites(p => p.Write(LoneSurrogate), out var thrown);
            ctx.Log("the game's writer on an unpaired surrogate: " + (thrown == null ? "no exception" : thrown.GetType().FullName + ": " + thrown.Message));
            ctx.Assert(thrown is EncoderFallbackException, "the game's writer throws an encoding exception on an unpaired surrogate");
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var ragdolls = Ragdolls();
                ClearRagdolls(scope, ragdolls);
                Character v = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                if (!v) yield break;
                SetHp(ctx, v, 100f, 100f);
                var death = scope.Add("death watch", new DeathWatch(v));
                yield return NoWorldSave(ctx);
                if (ctx.Failed) yield break;
                bool ok = Health.TryDamage(v, Plain(v, Blunt(1000000f)), LoneSurrogate, out var status);
                ctx.Assert(ok && status == HealthSubmission.Submitted, $"the lethal hit with an ill-formed marker is submitted ({status})");
                ctx.Assert(v.GetHealth() <= 0f, "the damage is applied");
                ctx.Assert(Health.TryReadDeath(v, out var lethal) && lethal.Marker == "", "the victim's lethal hit has an empty marker");
                var victim = Zdo(v);
                if (victim == null) { ctx.Fail("the victim has no object"); yield break; }
                SavesOnlyWellFormed(ctx, victim, "the victim");
                ctx.Assert(GameWrites(victim.Serialize, out var synced), "the victim's object syncs: " + synced);

                yield return Waits.Until(ctx, () => death.Died, 5f, "the victim dies");
                if (!death.Died) yield break;
                ctx.Assert(death.Report != null && death.Report.Lethal.Marker == "" && death.Report.LethalMarkerComplete,
                    "the owner's report has an empty, complete marker");
                yield return NoWorldSave(ctx);
                Ragdoll corpse = null;
                yield return Waits.Until(ctx, () => (corpse = NewRagdoll(ragdolls, death.At)) != null, 5f, "the victim's ragdoll is loaded");
                if (corpse != null)
                {
                    var view = corpse.GetComponent<ZNetView>();
                    ctx.Assert(Health.TryReadDeath(view, out var copied) && copied.Marker == "", "the corpse's lethal hit has an empty marker");
                    var body = view ? view.GetZDO() : null;
                    if (body == null) ctx.Fail("the ragdoll has no object");
                    else SavesOnlyWellFormed(ctx, body, "the ragdoll");
                }
                ctx.Assert(problems.Lines.Count <= 1 && problems.Lines.All(l => l.Contains("lethal marker")),
                    "at most one Volund warning, about the marker: " + string.Join(" / ", problems.Lines));

                ctx.Assert(Api.IsUsable(ServiceNames.Items), "items usable");
                ctx.AssertEqual(Items.Session.Register(Src("text"), 1, out var schema), ItemResult.Ok, "the item record registers");
                if (schema == null) yield break;
                scope.Undo("the item record", schema.Dispose);
                scope.Undo("the sword", () => ctx.RemoveItem("SwordBronze"));
                var sword = ctx.GiveItem("SwordBronze");
                if (sword == null) { ctx.Fail("no SwordBronze to record on"); yield break; }
                var before = new Dictionary<string, string>(sword.m_customData);
                ctx.AssertEqual(Items.Capture(schema, sword, out var snapshot), ItemResult.Absent, "the new sword has no record");
                ctx.AssertEqual(Items.Session.Commit(Guid.NewGuid(), snapshot, LoneSurrogate), ItemResult.Invalid,
                    "an ill-formed record value is Invalid");
                ctx.Assert(before.Count == sword.m_customData.Count && before.All(p => sword.m_customData.TryGetValue(p.Key, out var value) && value == p.Value),
                    "the sword's data is unchanged");
                ctx.Assert(GameWrites(player.GetInventory().Save, out var bag), "the player's inventory saves: " + bag);
            }
        }

        private const string ForeignThrowRow = "volund.health.foreign-throw";
        private const float RuledDamage = 7f;
        private static Character s_throwAt;
        private static bool s_throwNext;
        private static int s_throwRuns, s_throws;

        private static void ThrowInApply(Character __instance)
        {
            if (!ReferenceEquals(__instance, s_throwAt)) return;
            s_throwRuns++;
            if (!s_throwNext) return;
            s_throwNext = false;
            s_throws++;
            throw new InvalidOperationException("thrown by the scenario inside ApplyDamage");
        }

        private static IEnumerator ForeignThrow(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                Character v = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                if (!v) yield break;
                SetHp(ctx, v, 100000f, 100000f);
                int ruled = 0;
                scope.Add("final rule", Health.Intercept(Src("foreign-throw"), DamageStage.Final, (cause, _) =>
                {
                    if (!ReferenceEquals(cause.Victim, v)) return DamageChange.Keep;
                    ruled++;
                    return DamageChange.Replace(RuledDamage);
                }));
                scope.Undo("the throwing patch's state", () => { s_throwAt = null; s_throwNext = false; });
                s_throwAt = v;
                Probes(scope, "foreign-throw").Patch(GameMethod(typeof(Character), nameof(Character.ApplyDamage)),
                    prefix: Method(nameof(ThrowInApply)).Also(m => m.priority = Priority.Last));
                var tag = new CreditTag(PlayerB, Src("foreign-throw"), "hit");
                float Credited() => Sum(Rows(v).Where(r => r.PlayerId == PlayerB));

                void Round(string what, bool throws)
                {
                    float hp = v.GetHealth(), credited = Credited();
                    ruled = s_throwRuns = s_throws = 0;
                    s_throwNext = throws;
                    var hit = Plain(v, Blunt(20f));
                    bool ok = Health.TryDamage(v, hit, null, tag, out var status);
                    ctx.Log($"{what}: the patch ran {s_throwRuns} time(s) in the first hit and threw {s_throws} time(s)");
                    ctx.AssertEqual(s_throwRuns, 1, what + ": the patch ran once in the first hit");
                    ctx.AssertEqual(s_throws, throws ? 1 : 0, what + ": the patch's throws");
                    ctx.AssertEqual(ok, !throws, what + ": the first hit's answer");
                    ctx.AssertEqual(status, HealthSubmission.Submitted, what + ": the first hit's status");
                    ctx.AssertEqual(hp - v.GetHealth(), throws ? 0f : RuledDamage, what + ": HP lost by the first hit");
                    foreach (string service in new[] { ServiceNames.Health, ServiceNames.DamageCredit })
                        ctx.AssertEqual(Api.GetState(service), ServiceState.Available, $"{what}: {service} after the first hit");

                    ok = Health.TryDamage(v, hit, null, tag, out status);
                    ctx.Assert(ok && status == HealthSubmission.Submitted, $"{what}: the same hit object is submitted again ({status})");
                    int landed = throws ? 1 : 2;
                    ctx.AssertEqual(hp - v.GetHealth(), landed * RuledDamage, $"{what}: the one hit object landed {landed} time(s), at the rule's amount");
                    ctx.AssertEqual(ruled, landed, $"{what}: the rule ran {landed} time(s) for the one hit object");

                    ok = Health.TryDamage(v, Plain(v, Blunt(20f)), null, tag, out status);
                    ctx.Assert(ok && status == HealthSubmission.Submitted, $"{what}: a new hit is submitted ({status})");
                    landed++;
                    ctx.AssertEqual(hp - v.GetHealth(), landed * RuledDamage, what + ": the new hit landed at the rule's amount");
                    ctx.AssertEqual(ruled, landed, what + ": the rule ran for the new hit");
                    ctx.AssertApprox(Credited() - credited, landed * RuledDamage, 0.01f, what + ": every landed hit is credited");
                    ctx.Log($"{what}: in all the patch ran {s_throwRuns} time(s) and threw {s_throws} time(s)");
                    ctx.AssertEqual(s_throws, throws ? 1 : 0, what + ": no further throw");
                }

                Round("control", throws: false);
                ctx.AssertEqual(problems.Lines.Count, 0, "control: no Volund warning or error: " + string.Join(" / ", problems.Lines));
                if (ctx.Failed) yield break;
                Round("throw", throws: true);
                yield return ThrowWarnings.One(ctx, problems, "Character.ApplyDamage");
            }
        }

        private const string StaleHealRow = "volund.health.stale-heal";
        private static readonly FieldInfo RememberedHealth = typeof(Character).GetField("m_lastHealth", BindingFlags.Instance | BindingFlags.NonPublic);
        private static float Remembered(Character c) => (float)RememberedHealth.GetValue(c);

        private static IEnumerator StaleHeal(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                const float full = 1000f, wounded = 400f;
                var problems = LogCapture.VolundProblems(scope);
                Character v = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                if (!v) yield break;
                SetHp(ctx, v, full, full);

                void Wound(string what)
                {
                    Zdo(v).Set(ZDOVars.s_health, wounded);
                    ctx.AssertEqual(v.GetHealth(), wounded, what + ": the creature is wounded");
                    ctx.AssertEqual(Remembered(v), full, what + ": the game still remembers the full health");
                }

                Wound("control");
                v.Heal(10f * full, false);
                ctx.AssertEqual(v.GetHealth(), wounded, "control: the game's own heal to full leaves the wound");
                ctx.AssertEqual(Remembered(v), full, "control: the game's own heal leaves the remembered health");
                if (ctx.Failed) yield break;

                float paid = 0f;
                int asked = 0;
                float gained = Health.TryHeal(v, 10f * full, Src("stale-heal"), out var status, tryPay: gain => { asked++; paid += gain; return true; });
                ctx.Log($"paid {R(paid)} for a gain of {R(gained)}");
                ctx.AssertEqual(status, HealthSubmission.Submitted, "paid heal: status");
                ctx.AssertEqual(asked, 1, "paid heal: the payer is asked once");
                ctx.AssertEqual(paid, full - wounded, "paid heal: the payer pays for the wound");
                ctx.AssertEqual(gained, paid, "paid heal: the gain is what was paid");
                ctx.AssertEqual(v.GetHealth(), full, "paid heal: the creature is at full health");

                Wound("refused");
                asked = 0;
                gained = Health.TryHeal(v, 10f * full, Src("stale-heal"), out status, tryPay: _ => { asked++; return false; });
                ctx.AssertEqual(asked, 1, "refused heal: the payer is asked once");
                ctx.AssertEqual(gained, 0f, "refused heal: nothing gained");
                ctx.AssertEqual(v.GetHealth(), wounded, "refused heal: the wound stays");
                ctx.AssertEqual(Remembered(v), full, "refused heal: the remembered health is untouched");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static List<KillReport> ReportedOf(Scope scope)
        {
            var reports = new List<KillReport>();
            Action<KillReport> on = reports.Add;
            scope.Subscribe("reported listener", () => Kills.Reported += on, () => Kills.Reported -= on);
            return reports;
        }

        private static IEnumerator OneReport(TestContext ctx, List<KillReport> reports, ObjectKey victim, Guid kill, string what) =>
            ReportsOf(ctx, reports, victim, what, kill);

        private static IEnumerator ReportsOf(TestContext ctx, List<KillReport> reports, ObjectKey victim, string what, params Guid[] kills)
        {
            yield return Waits.Until(ctx, () => reports.Count(r => r.Victim.Equals(victim)) >= kills.Length, 10f, what + ": Kills.Reported arrives");
            yield return ctx.WaitRealtime(1.5f);
            var ids = reports.Where(r => r.Victim.Equals(victim)).Select(r => r.KillId).ToList();
            ctx.AssertEqual(ids.Count, kills.Length, $"{what}: Kills.Reported fired {kills.Length} time(s)");
            ctx.Assert(ids.SequenceEqual(kills), what + ": each report is of its recorded hit");
        }

        private const string HitTwiceRow = "volund.health.hit-twice";

        private static IEnumerator HitTwice(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ClearRagdolls(scope, Ragdolls());
                var reports = ReportedOf(scope);
                Character two = null, one = null;
                yield return Spawn(ctx, Boar, 60f, c => two = c);
                yield return Spawn(ctx, Boar, 120f, c => one = c);
                if (ctx.Failed) yield break;
                var ruled = new List<DamageCause>();
                scope.Add("final rule", Health.Intercept(Src("hit-twice"), DamageStage.Final, (cause, _) =>
                {
                    if (!ReferenceEquals(cause.Victim, two) && !ReferenceEquals(cause.Victim, one)) return DamageChange.Keep;
                    ruled.Add(cause);
                    return DamageChange.Replace(RuledDamage);
                }));
                var tags = new[] { new CreditTag(PlayerB, Src("hit-twice"), "tag-b"), new CreditTag(PlayerC, Src("hit-twice"), "tag-c") };
                var markers = new[] { "first", "second" };

                void Pair(string what, Character v, HitData first, HitData second)
                {
                    SetHp(ctx, v, 100000f, 100000f);
                    ruled.Clear();
                    float hp = v.GetHealth();
                    var hits = new[] { first, second };
                    for (int i = 0; i < 2; i++)
                    {
                        bool ok = Health.TryDamage(v, hits[i], markers[i], tags[i], out var status);
                        ctx.Assert(ok && status == HealthSubmission.Submitted, $"{what}: the {markers[i]} hit is submitted ({status})");
                    }
                    ctx.Log($"{what}: {R(hp - v.GetHealth())} HP lost, {ruled.Count} rule run(s): " + Text(Rows(v)));
                    ctx.AssertEqual(hp - v.GetHealth(), 2f * RuledDamage, what + ": HP lost");
                    ctx.AssertEqual(ruled.Count, 2, what + ": the rule ran twice");
                    ctx.AssertEqual(ruled.Select(c => c.HitId).Distinct().Count(), 2, what + ": two hit IDs");
                    ctx.AssertEqual(string.Join(",", ruled.Select(c => c.Marker)), "first,second", what + ": each run sees its own lethal marker");
                    ctx.AssertEqual(string.Join(",", ruled.Select(c => c.CreditPlayerId)), $"{PlayerB},{PlayerC}", what + ": each run sees its own player");
                    foreach (var tag in tags)
                        if (One(ctx, Rows(v), r => r.PlayerId == tag.PlayerId, $"{what}: the row of {tag.Marker}") is Contribution row)
                        {
                            ctx.AssertEqual(row.Marker, tag.Marker, $"{what}: the marker of {tag.Marker}");
                            ctx.AssertEqual(row.Count, 1, $"{what}: one hit credited to {tag.Marker}");
                            ctx.AssertApprox(row.Damage, RuledDamage, 0.01f, $"{what}: the damage credited to {tag.Marker}");
                        }
                }

                Pair("control, two objects", two, Plain(two, Blunt(20f)), Plain(two, Blunt(20f)));
                if (ctx.Failed) yield break;
                var same = Plain(one, Blunt(20f));
                Pair("one object", one, same, same);
                if (ctx.Failed) yield break;

                SetHp(ctx, one, 1000f, RuledDamage - 2f);
                var key = Peers.KeyOf(one);
                var lethal = Plain(one, Blunt(20f));
                ruled.Clear();
                bool killed = Health.TryDamage(one, lethal, "first", tags[0], out var answer);
                ctx.Assert(killed && answer == HealthSubmission.Submitted, $"lethal: the first application is submitted ({answer})");
                ctx.AssertEqual(one.GetHealth(), 0f, "lethal: the first application kills");
                Health.TryDamage(one, lethal, "second", tags[1], out answer);
                ctx.AssertEqual(answer, HealthSubmission.Refused, "lethal: the second application is refused on a dead victim");
                one.ApplyDamage(lethal, false, false);
                ctx.AssertEqual(ruled.Count, 1, "lethal: the rule ran once");
                ctx.Assert(Health.TryReadDeath(one, out var death), "lethal: the death is recorded");
                ctx.AssertEqual(death.Marker, "first", "lethal: the record names the first application's marker");
                ctx.Assert(Health.TryReadKill(one.GetComponent<ZNetView>(), out var kill) && kill.KillId == death.HitId, "lethal: the kill report answers");
                yield return OneReport(ctx, reports, key, death.HitId, "lethal");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private const string LethalWriteRow = "volund.health.lethal-write";
        private static Character s_lowerWrite, s_raiseWrite, s_hitInWrite;
        private static Action s_innerHit;
        private static int s_lowered, s_raised, s_innerHits;

        private static void ChangeWrite(Character __instance, ref float health)
        {
            if (ReferenceEquals(__instance, s_lowerWrite) && health > 0f && health <= 5f)
            {
                s_lowered++;
                health = 0f;
            }
            else if (ReferenceEquals(__instance, s_raiseWrite) && health <= 0f)
            {
                s_raised++;
                health = 5f;
            }
        }

        private static void HitInsideWrite(Character __instance)
        {
            if (!ReferenceEquals(__instance, s_hitInWrite)) return;
            s_hitInWrite = null;
            s_innerHits++;
            s_innerHit();
        }

        private static IEnumerator LethalWrite(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ClearRagdolls(scope, Ragdolls());
                var reports = ReportedOf(scope);
                Character lowered = null, raised = null, nested = null, restored = null;
                yield return Spawn(ctx, Boar, 60f, c => lowered = c);
                yield return Spawn(ctx, Boar, 120f, c => raised = c);
                yield return Spawn(ctx, Boar, 180f, c => nested = c);
                yield return Spawn(ctx, Boar, 240f, c => restored = c);
                if (ctx.Failed) yield break;
                var own = new[] { lowered, raised, nested, restored };
                var keys = own.Select(c => Peers.KeyOf(c)).ToArray();
                scope.Add("final rule", Health.Intercept(Src("lethal-write"), DamageStage.Final, (cause, _) =>
                    own.Any(c => ReferenceEquals(cause.Victim, c)) ? DamageChange.Replace(RuledDamage) : DamageChange.Keep));
                var tag = new CreditTag(PlayerB, Src("lethal-write"), "outer");
                var innerTag = new CreditTag(PlayerC, Src("lethal-write"), "inner");

                void Blow(string what, Character v, float hp)
                {
                    SetHp(ctx, v, 1000f, hp);
                    bool ok = Health.TryDamage(v, Plain(v, Blunt(20f)), "outer", tag, out var status);
                    ctx.Assert(ok && status == HealthSubmission.Submitted, $"{what}: the blow is submitted ({status})");
                }
                void Lives(string what, Character v, float hp)
                {
                    ctx.AssertEqual(v.GetHealth(), hp, what + ": HP left");
                    ctx.Assert(!Health.TryReadDeath(v, out _), what + ": no death record");
                    ctx.Assert(!Health.TryReadKill(v.GetComponent<ZNetView>(), out _), what + ": no kill report");
                }
                KillReport Dies(string what, Character v, string marker)
                {
                    ctx.AssertEqual(v.GetHealth(), 0f, what + ": HP left");
                    ctx.Assert(Health.TryReadDeath(v, out var death), what + ": TryReadDeath answers");
                    ctx.AssertEqual(death.Marker, marker, what + ": the recorded hit");
                    ctx.Assert(Health.TryReadKill(v.GetComponent<ZNetView>(), out var kill), what + ": TryReadKill answers");
                    ctx.Assert(kill != null && kill.KillId == death.HitId, what + ": record and report name one hit");
                    ctx.Log($"{what}: " + Text(kill?.Contributions ?? new Contribution[0]));
                    return kill;
                }

                void Credits(string what, KillReport kill, params (long Player, string Marker, float Damage, int Count)[] expected)
                {
                    if (kill == null) return;
                    ctx.AssertEqual(kill.Contributions.Count, expected.Length, what + ": the report's rows");
                    foreach (var row in expected)
                        ctx.Assert(kill.Contributions.Any(r => r.PlayerId == row.Player && r.Marker == row.Marker && r.Count == row.Count && Mathf.Abs(r.Damage - row.Damage) <= 0.01f),
                            $"{what}: '{row.Marker}' is credited with {R(row.Damage)} damage in {row.Count} hit(s)");
                }

                Blow("control", lowered, RuledDamage + 3f);
                Lives("control", lowered, 3f);
                yield return ctx.WaitRealtime(1.5f);
                ctx.Assert(!reports.Any(r => r.Victim.Equals(keys[0])), "control: Kills.Reported did not fire");
                if (ctx.Failed) yield break;

                scope.Undo("the health write patches' state", () => { s_lowerWrite = s_raiseWrite = s_hitInWrite = null; s_innerHit = null; });
                s_lowered = s_raised = s_innerHits = 0;
                Probes(scope, "lethal-write").Patch(GameMethod(typeof(Character), nameof(Character.SetHealth), typeof(float)),
                    prefix: Method(nameof(ChangeWrite)), postfix: Method(nameof(HitInsideWrite)));

                s_lowerWrite = lowered;
                Blow("lowered to 0", lowered, RuledDamage + 3f);
                var killLowered = Dies("lowered to 0", lowered, "outer");
                Credits("lowered to 0", killLowered, (PlayerB, "outer", RuledDamage + (RuledDamage + 3f), 2));

                s_raiseWrite = raised;
                Blow("raised to 5", raised, RuledDamage - 1f);
                Lives("raised to 5", raised, 5f);

                SetHp(ctx, nested, 1000f, RuledDamage + 3f);
                s_innerHit = () =>
                {
                    bool ok = Health.TryDamage(nested, Plain(nested, Blunt(20f)), "inner", innerTag, out var status);
                    ctx.Assert(ok && status == HealthSubmission.Submitted, $"hit inside the write: the inner hit is submitted ({status})");
                };
                s_hitInWrite = nested;
                bool sent = Health.TryDamage(nested, Plain(nested, Blunt(20f)), "outer", tag, out var outer);
                ctx.Assert(sent && outer == HealthSubmission.Submitted, $"hit inside the write: the outer hit is submitted ({outer})");
                var killNested = Dies("hit inside the write", nested, "inner");
                Credits("hit inside the write", killNested, (PlayerC, "inner", 3f, 1));

                Blow("first life", restored, RuledDamage);
                var killFirst = Dies("first life", restored, "outer");
                Credits("first life", killFirst, (PlayerB, "outer", RuledDamage, 1));
                Zdo(restored).Set(ZDOVars.s_health, RuledDamage + 3f);
                sent = Health.TryDamage(restored, Plain(restored, Blunt(20f)), "outer", tag, out outer);
                ctx.Assert(sent && outer == HealthSubmission.Submitted, $"second life: the first hit is submitted ({outer})");
                Lives("second life", restored, 3f);
                sent = Health.TryDamage(restored, Plain(restored, Blunt(20f)), "inner", innerTag, out outer);
                ctx.Assert(sent && outer == HealthSubmission.Submitted, $"second life: the second hit is submitted ({outer})");
                var killSecond = Dies("second life", restored, "inner");
                Credits("second life", killSecond, (PlayerB, "outer", RuledDamage, 1), (PlayerC, "inner", 3f, 1));
                Zdo(restored).Set(ZDOVars.s_health, RuledDamage);
                sent = Health.TryDamage(restored, Plain(restored, Blunt(20f)), "outer", tag, out outer);
                ctx.Assert(sent && outer == HealthSubmission.Submitted, $"third life: the one blow is submitted ({outer})");
                var killThird = Dies("third life", restored, "outer");
                Credits("third life", killThird, (PlayerB, "outer", RuledDamage, 1));

                ctx.Log($"the patches lowered {s_lowered}, raised {s_raised} and hit inside {s_innerHits} write(s)");
                ctx.AssertEqual(s_lowered, 1, "one write lowered to 0");
                ctx.AssertEqual(s_raised, 1, "one write raised to 5");
                ctx.AssertEqual(s_innerHits, 1, "one hit from inside a write");
                if (killLowered != null) yield return OneReport(ctx, reports, keys[0], killLowered.KillId, "lowered to 0");
                if (killNested != null) yield return OneReport(ctx, reports, keys[2], killNested.KillId, "hit inside the write");
                if (killFirst != null && killSecond != null && killThird != null)
                    yield return ReportsOf(ctx, reports, keys[3], "three lives", killFirst.KillId, killSecond.KillId, killThird.KillId);
                ctx.Assert(!reports.Any(r => r.Victim.Equals(keys[1])), "raised to 5: Kills.Reported did not fire");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private sealed class Facts
        {
            internal int Level;
            internal float Max;
            internal bool Tamed;
            internal bool Seen;
        }

        private static readonly Dictionary<Character, Facts> s_facts = new Dictionary<Character, Facts>();

        private static void SeeZeroWrite(Character __instance, float health)
        {
            if (!s_facts.TryGetValue(__instance, out var facts) || facts.Seen) return;
            if (__instance.GetHealth() > 0f && health <= 0f)
            {
                facts.Seen = true;
                facts.Level = __instance.GetLevel();
                facts.Max = __instance.GetMaxHealth();
                facts.Tamed = __instance.IsTamed();
            }
        }

        private static IEnumerator VictimFacts(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var ragdolls = Ragdolls();
                ClearRagdolls(scope, ragdolls);
                var harmony = Probes(scope, "victim-facts");
                harmony.Patch(GameMethod(typeof(Character), nameof(Character.SetHealth), typeof(float)), prefix: Method(nameof(SeeZeroWrite)));
                scope.Undo("victim facts", () => s_facts.Clear());
                var credited = new List<KillReport>();
                Action<KillReport> onCredited = credited.Add;
                scope.Subscribe("credited listener", () => Kills.Credited += onCredited, () => Kills.Credited -= onCredited);
                string listener = null;
                yield return ListenReports(ctx, id => listener = id);
                if (listener == null) yield break;

                Character untamed = null, tamed = null;
                yield return Spawn(ctx, Boar, 60f, c => untamed = c);
                yield return Spawn(ctx, Boar, 120f, c => tamed = c);
                if (ctx.Failed) yield break;
                float baseMax = untamed.GetMaxHealth();
                untamed.SetLevel(2);
                SetHp(ctx, untamed, baseMax + 77f, baseMax + 77f);
                tamed.SetTamed(true);
                yield return ctx.WaitFrames(2);
                ctx.AssertEqual(untamed.GetLevel(), 2, "the untamed victim is level 2");
                ctx.Assert(untamed.GetMaxHealth() != baseMax, "the untamed victim's maximum differs from its prefab's");
                ctx.Assert(tamed.IsTamed(), "the tamed victim is tamed");

                foreach (var (victim, wantTamed) in new[] { (untamed, false), (tamed, true) })
                {
                    string what = wantTamed ? "tamed" : "untamed";
                    s_facts[victim] = new Facts();
                    var death = scope.Add(what + " death watch", new DeathWatch(victim));
                    Submit(ctx, victim, Plain(victim, Blunt(100000f)), new CreditTag(player.GetPlayerID(), Src("facts")), what + " lethal hit");
                    yield return Waits.Until(ctx, () => death.Died, 5f, what + ": dies");
                    var facts = s_facts[victim];
                    if (!death.Died || death.Report == null || !facts.Seen) { ctx.Fail(what + ": no report or no lethal write seen"); continue; }
                    ctx.AssertEqual(facts.Tamed, wantTamed, what + ": IsTamed at the lethal write");
                    var r = death.Report;
                    ctx.AssertEqual(r.VictimLevel, facts.Level, what + ": owner report level");
                    ctx.AssertEqual(r.VictimMaxHealth, facts.Max, what + ": owner report maximum health");
                    ctx.AssertEqual(r.VictimTamed, facts.Tamed, what + ": owner report tamed");
                    Ragdoll corpse = null;
                    yield return Waits.Until(ctx, () => (corpse = NewRagdoll(ragdolls, death.At)) != null, 5f, what + ": ragdoll loaded");
                    if (corpse != null)
                    {
                        ragdolls.Add(corpse);
                        KillReport read = null;
                        yield return Waits.Until(ctx, () => Health.TryReadKill(corpse.GetComponent<ZNetView>(), out read), 5f, what + ": ragdoll report");
                        SameReport(ctx, r, read, what + ": ragdoll report");
                    }
                    string canon = null;
                    yield return Waits.Until(ctx, () => credited.Any(k => k.KillId == r.KillId), 10f, what + ": Credited arrives");
                    SameReport(ctx, r, credited.FirstOrDefault(k => k.KillId == r.KillId), what + ": Credited report");
                    yield return ServerReport(ctx, r.KillId, c => canon = c);
                    ctx.AssertEqual(canon, Canon(r), what + ": the server's Reported matches the owner's report");
                }

                Character high = null, low = null;
                yield return Spawn(ctx, Boar, 180f, c => high = c);
                yield return Spawn(ctx, Boar, 240f, c => low = c);
                if (ctx.Failed) yield break;
                high.SetLevel(3);
                SetHp(ctx, high, 500f, 500f);
                high.SetTamed(true);
                SetHp(ctx, low, 1000f, 1000f);
                yield return ctx.WaitFrames(2);
                foreach (var c in new[] { high, low })
                {
                    Submit(ctx, c, Plain(c, Blunt(10f)), new CreditTag(PlayerB, Src("facts")), "B's hit");
                    Submit(ctx, c, Plain(c, new HitData.DamageTypes { m_fire = 50f }), new CreditTag(PlayerC, Src("facts")), "C's burn");
                }
                ctx.AssertEqual(Convert.ToBase64String(Summary(high) ?? new byte[0]), Convert.ToBase64String(Summary(low) ?? new byte[0]),
                    "the same contribution and effect state give the same summary bytes");
                ctx.Assert(Summary(low) != null, "the summary is published");

                yield return ServerFixtures.Release(ctx, listener);
                ctx.Fail("not run: the dedicated server's build as victim owner. The dedicated server loads no Character: its Game.FixedUpdate pins " +
                    "the reference position to (1000000, 0, 1000000) and ZNetScene creates instances only near it (server Game.cs:667-675, ZNetScene.cs:360-367)");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator ListenReports(TestContext ctx, Action<string> got)
        {
            ServerReply reply = null;
            yield return Ask(ctx, new[] { "listen" }, r => reply = r);
            got(reply?.Text("id"));
        }

        private static IEnumerator ServerReport(TestContext ctx, Guid kill, Action<string> got)
        {
            string found = null;
            float end = Time.realtimeSinceStartup + 10f;
            while (found == null && Time.realtimeSinceStartup < end)
            {
                ServerReply reply = null;
                yield return Ask(ctx, new[] { "report", kill.ToString("N") }, r => reply = r);
                if (reply == null) yield break;
                if (reply.Text("found") == "true") found = reply.Text("canon");
                else yield return ctx.WaitRealtime(0.25f);
            }
            if (found == null) ctx.Fail($"the server raised no Reported for kill {kill:N}");
            got(found);
        }

        private static IEnumerator PlayerVictim(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ClearRagdolls(scope, Ragdolls());
                var tombsBefore = new HashSet<TombStone>(UnityEngine.Object.FindObjectsByType<TombStone>(FindObjectsSortMode.None));
                var deathPoints = new List<Vector3>();
                var skills = player.GetSkills().GetSkillList().Select(s => (s.m_info.m_skill, s.m_level, s.m_accumulator)).ToList();
                scope.Undo("skills, death pins and tombstones", () =>
                {
                    foreach (var t in UnityEngine.Object.FindObjectsByType<TombStone>(FindObjectsSortMode.None))
                    {
                        var view = t ? t.GetComponent<ZNetView>() : null;
                        if (t && !tombsBefore.Contains(t) && view && view.IsValid() && view.IsOwner()) ZNetScene.instance.Destroy(t.gameObject);
                    }
                    if (Minimap.instance) foreach (var p in deathPoints) Minimap.instance.RemovePin(p, 1f);
                    var now = Player.m_localPlayer;
                    if (now == null) return;
                    foreach (var s in now.GetSkills().GetSkillList())
                    {
                        var old = skills.FirstOrDefault(x => x.m_skill == s.m_info.m_skill);
                        if (old.m_skill == s.m_info.m_skill) { s.m_level = old.m_level; s.m_accumulator = old.m_accumulator; }
                    }
                });
                Character killer = null;
                yield return Spawn(ctx, Boar, 60f, c => killer = c, 4f);
                if (!killer) yield break;

                ctx.GiveItem("Wood", 3);
                long id = player.GetPlayerID();
                var death = scope.Add("player death watch", new DeathWatch(player));
                Hits.Land(player, Hits.Melee(killer, player, Blunt(100000f)));
                yield return Waits.Until(ctx, () => death.Died, 10f, "the creature kills the player");
                if (!death.Died || death.Report == null) { ctx.Fail("no owner report at the player's death"); yield break; }
                deathPoints.Add(death.At);
                ctx.AssertEqual(death.Report.VictimPlayerId, id, "the report names the player's ID");
                ctx.Assert(death.Report.Contributions.Any(r => r.Kind == ContributionKind.Hit && r.Contributor == Peers.KeyOf(killer)),
                    "the report keeps the creature's hit: " + Text(death.Report.Contributions));

                KillReport during = null;
                ctx.Assert(player && Health.TryReadKill(player.GetComponent<ZNetView>(), out during), "the owner reads the frozen report during the respawn delay");
                SameReport(ctx, death.Report, during, "the report read during the respawn delay");
                TombStone tomb = null;
                yield return Waits.Until(ctx, () => (tomb = NewTomb(tombsBefore)) != null, 5f, "a tombstone holds the items (Player.CreateTombStone)");
                if (tomb != null)
                {
                    KillReport onTomb = null;
                    yield return Waits.Until(ctx, () => Health.TryReadKill(tomb.GetComponent<ZNetView>(), out onTomb), 5f, "the tombstone carries a report");
                    SameReport(ctx, death.Report, onTomb, "the tombstone's report");
                    tombsBefore.Add(tomb);
                    if (tomb.GetComponent<ZNetView>().IsOwner()) ZNetScene.instance.Destroy(tomb.gameObject);
                }

                Player next = null;
                yield return Waits.Until(ctx, () => (next = Player.m_localPlayer) != null && next != player && !next.IsDead(), 60f, "the player respawns");
                if (next == null || next == player) yield break;
                ctx.AssertEqual(Rows(next).Count, 0, "the new life has no rows");
                ctx.Assert(!Health.TryReadKill(next.GetComponent<ZNetView>(), out _), "the new life has no previous kill");

                ctx.ClearInventory();
                var second = scope.Add("second death watch", new DeathWatch(next));
                Hits.Land(next, Hits.Melee(killer, next, Blunt(100000f)));
                yield return Waits.Until(ctx, () => second.Died, 10f, "the creature kills the player again");
                if (second.Died) deathPoints.Add(second.At);
                yield return Waits.Never(ctx, () => NewTomb(tombsBefore) != null, 3f, "an empty inventory leaves no tombstone");
                yield return Waits.Until(ctx, () => Player.m_localPlayer != null && Player.m_localPlayer != next && !Player.m_localPlayer.IsDead(), 60f, "the player respawns again");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static TombStone NewTomb(HashSet<TombStone> before) =>
            UnityEngine.Object.FindObjectsByType<TombStone>(FindObjectsSortMode.None).FirstOrDefault(t => t && !before.Contains(t));

        private static ZDO s_watched;
        private static readonly List<(double At, double Sweep, byte[] Bytes)> s_writes = new List<(double, double, byte[])>();
        private static readonly List<double> s_sweeps = new List<double>();
        private static readonly FieldInfo NextSweep = typeof(Health).GetField("nextSweep", BindingFlags.Static | BindingFlags.NonPublic);
        private static double s_flushAt = double.NaN, s_nextSweepBefore;
        private const double WriteInterval = 1.0;

        private static void SeeWrite(ZDO __instance, string name, byte[] bytes)
        {
            if (ReferenceEquals(__instance, s_watched) && name == SummaryKey)
                s_writes.Add((Time.realtimeSinceStartupAsDouble, s_flushAt, bytes == null ? null : (byte[])bytes.Clone()));
        }

        private static void BeforeFlush()
        {
            s_flushAt = Time.realtimeSinceStartupAsDouble;
            s_nextSweepBefore = (double)NextSweep.GetValue(null);
        }

        private static void AfterFlush()
        {
            if ((double)NextSweep.GetValue(null) != s_nextSweepBefore) s_sweeps.Add(s_flushAt);
            s_flushAt = double.NaN;
        }

        private static IDisposable WatchWrites(Scope scope, ZDO zdo)
        {
            var harmony = Probes(scope, "summary-writes");
            harmony.Patch(GameMethod(typeof(ZDO), nameof(ZDO.Set), typeof(string), typeof(byte[])), prefix: Method(nameof(SeeWrite)));
            if (NextSweep == null) throw new MissingFieldException(nameof(Health), "nextSweep");
            harmony.Patch(GameMethod(typeof(Health), "FlushCredit"), prefix: Method(nameof(BeforeFlush)), postfix: Method(nameof(AfterFlush)));
            s_writes.Clear();
            s_sweeps.Clear();
            s_watched = zdo;
            scope.Undo("summary write watch", () => { s_watched = null; s_writes.Clear(); s_sweeps.Clear(); s_flushAt = double.NaN; });
            return null;
        }

        private static IEnumerator Advance(TestContext ctx, double seconds)
        {
            double target = (Observe.WorldTime ?? 0) + seconds;
            if (HarnessMode.ClientOfServer)
            {
                ServerLink.Reply reply = null;
                yield return ServerLink.Query("settime", new[] { target.ToString("R", CultureInfo.InvariantCulture) }, r => reply = r);
                if (reply == null || !reply.Ok) { ctx.Fail("settime: " + (reply?.Error ?? "no reply")); yield break; }
            }
            else ctx.SetWorldTime(target);
            yield return Waits.Until(ctx, () => Observe.WorldTime >= target, 10f, $"world time reaches {R(target)}");
        }

        private static IEnumerator WriteLimit(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                Character v = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                if (!v) yield break;
                SetHp(ctx, v, 100000f, 100000f);
                WatchWrites(scope, Zdo(v));
                ctx.Assert(Summary(v) == null, "an untouched victim has no summary key");

                var tagB = new CreditTag(PlayerB, Src("limit"));
                Submit(ctx, v, Plain(v, Blunt(1f)), tagB, "B's first hit");
                ctx.AssertEqual(s_writes.Count, 1, "a new (player, kind) row publishes immediately");
                Submit(ctx, v, Plain(v, new HitData.DamageTypes { m_fire = 50f }), new CreditTag(PlayerC, Src("limit")), "C's burn");
                ctx.AssertEqual(s_writes.Count, 2, "a changed applier publishes immediately");
                v.GetSEMan().RemoveStatusEffect(SEMan.s_statusEffectBurning, quiet: true);
                yield return ctx.WaitRealtime(1.5f);
                s_writes.Clear();

                double first = Time.realtimeSinceStartupAsDouble, last = first;
                for (int i = 0; i < 50; i++)
                {
                    Submit(ctx, v, Plain(v, Blunt(1f)), tagB, "a repeat hit");
                    last = Time.realtimeSinceStartupAsDouble;
                    if (i % 5 == 4) yield return null;
                }
                ctx.Assert(last - first < 1.0, $"the 50 hits took {last - first:0.###} s, under one second");
                yield return ctx.WaitRealtime(2.5f);
                var times = s_writes.Select(w => w.At).ToList();
                ctx.Assert(times.Count >= 1, "the repeats were published");
                for (int i = 1; i < times.Count; i++)
                    ctx.Assert(times[i] - times[i - 1] >= 0.99, $"repeat writes {i - 1} and {i} are {times[i] - times[i - 1]:0.###} s apart, at most one a second");
                ctx.Assert(times.Count > 0 && times[times.Count - 1] >= last, "the last dirty value was written after the last hit");
                if (times.Count >= 2)
                {
                    var (previous, lastWrite) = (s_writes[s_writes.Count - 2], s_writes[s_writes.Count - 1]);
                    double due = previous.At + WriteInterval;
                    int missed = s_sweeps.Count(s => s >= due && !(s >= lastWrite.Sweep));
                    ctx.Assert(!double.IsNaN(lastWrite.Sweep) && missed == 0,
                        $"the last dirty value arrives {lastWrite.At - previous.At:0.###} s after the preceding publication, written by " +
                        (double.IsNaN(lastWrite.Sweep) ? "no sweep" : $"the sweep {lastWrite.Sweep - due:0.###} s after it fell due") +
                        $" ({WriteInterval:0.#} s after that publication); {missed} earlier sweeps after it fell due left it pending");
                }
                else if (times.Count == 1)
                    ctx.Assert(times[0] - first <= 1.2, "the only write came within 1.2 s");
                var lastBytes = Summary(v);
                int count = s_writes.Count;

                yield return Waits.Never(ctx, () => s_writes.Count != count, 2.5f, "no write while the value is unchanged");
                ctx.AssertEqual(Convert.ToBase64String(Summary(v) ?? new byte[0]), Convert.ToBase64String(lastBytes ?? new byte[0]), "the key keeps the last written value");

                yield return Advance(ctx, 61.0);
                yield return Waits.Until(ctx, () => Summary(v) == null, 10f, "expiry removes the last key with no further hit");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator SyncCost(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                string prefab = FindPrefab(c => Normal(c.m_damageModifiers.m_fire) && Normal(c.m_damageModifiers.m_spirit) && Normal(c.m_damageModifiers.m_poison), Boar, "Deer", "Neck");
                if (prefab == null) { ctx.Fail("no creature with Normal fire, spirit and poison"); yield break; }
                Character swords = null, nine = null;
                yield return Spawn(ctx, prefab, 30f, c => swords = c);
                yield return Spawn(ctx, prefab, 60f, c => nine = c);
                if (ctx.Failed) yield break;
                SetHp(ctx, swords, 100000f, 100000f);
                SetHp(ctx, nine, 100000f, 100000f);

                foreach (long p in new[] { PlayerB, PlayerC, PlayerD })
                {
                    var hit = Plain(swords, new HitData.DamageTypes { m_slash = 5f });
                    hit.m_skill = Skills.SkillType.Swords;
                    Submit(ctx, swords, hit, new CreditTag(p, Src("cost")), "a sword hit");
                }
                Submit(ctx, swords, Plain(swords, new HitData.DamageTypes { m_fire = 100f }), new CreditTag(PlayerB, Src("cost")), "B's burn");
                yield return Waits.Until(ctx, () => Ticks(swords, PlayerB) >= 1, 5f, "the burn ticks");
                ctx.AssertEqual(Summary(swords)?.Length ?? 0, 52, "three sword rows, a burn tick and its applier: 52 bytes");

                for (int i = 0; i < 5; i++)
                    Submit(ctx, nine, Plain(nine, Blunt(1f)), new CreditTag(PlayerB + 10 + i, Src("cost")), "a capped row");
                Submit(ctx, nine, Plain(nine, new HitData.DamageTypes { m_fire = 100f }), new CreditTag(PlayerB + 20, Src("cost")), "fire applier");
                Submit(ctx, nine, Plain(nine, new HitData.DamageTypes { m_spirit = 100f }), new CreditTag(PlayerB + 21, Src("cost")), "spirit applier");
                Submit(ctx, nine, Plain(nine, new HitData.DamageTypes { m_poison = 100f }), new CreditTag(PlayerB + 22, Src("cost")), "poison applier");
                Submit(ctx, nine, new HitData { m_statusEffectHash = SEMan.s_statusEffectSmoked, m_point = nine.GetCenterPoint() },
                    new CreditTag(PlayerB + 23, Src("cost")), "smoke applier");
                ctx.AssertEqual(Summary(nine)?.Length ?? 0, 122, "nine disjoint IDs at the caps: 122 bytes");

                if (Summary(player) != null)
                {
                    yield return Advance(ctx, 61.0);
                    yield return Waits.Until(ctx, () => Summary(player) == null, 10f, "the player's earlier summary expires first");
                }
                var biters = new List<Character>();
                for (int i = 0; i < 16; i++)
                {
                    Character b = null;
                    yield return Spawn(ctx, Boar, i * 22.5f, c => b = c, 10f);
                    if (!b) yield break;
                    biters.Add(b);
                }
                foreach (var b in biters) Hits.Land(player, Hits.Melee(b, player, Blunt(0.5f)));
                ctx.AssertEqual(Summary(player)?.Length ?? 0, 10, "a player struck by 16 creatures: 10 bytes");

                var keys = new[] { Peers.KeyOf(swords), Peers.KeyOf(nine) };
                swords.GetSEMan().RemoveAllStatusEffects(quiet: true);
                nine.GetSEMan().RemoveAllStatusEffects(quiet: true);
                yield return Advance(ctx, 61.0);
                yield return Waits.Until(ctx, () => Summary(swords) == null && Summary(nine) == null, 10f, "the owner drops the key after 60 quiet world seconds");
                if (HarnessMode.ClientOfServer)
                {
                    foreach (var key in keys)
                    {
                        ServerReply reply = null;
                        yield return Ask(ctx, Args("read", key.User, key.Id), r => reply = r);
                        ctx.AssertEqual(reply?.Text("summary"), "0", $"the server dropped the key on {key}");
                    }

                    Submit(ctx, nine, Plain(nine, Blunt(1f)), new CreditTag(PlayerB, Src("cost")), "a live summary before the save");
                    ctx.Assert(Summary(nine) != null, "a live summary before the save");
                    Vector3 at = nine.transform.position;
                    yield return ctx.WaitRealtime(3f);
                    Run.ExpectDisconnect();
                    ServerLink.Reply restart = null;
                    yield return ServerLink.Query("restart", new string[0], r => restart = r);
                    if (restart == null || !restart.Ok) { ctx.Fail("restart: " + (restart?.Error ?? "no reply")); yield break; }
                    string lost = null;
                    yield return AutoLoader.RejoinAfterLoss(e => lost = e, 180f);
                    if (lost != null) { ctx.Fail("rejoin after the restart: " + lost); yield break; }
                    ServerReply near = null;
                    yield return Ask(ctx, Args("near", prefab, R(at.x), R(at.y), R(at.z)), r => near = r);
                    ctx.AssertEqual(near?.Text("found"), "true", "the reloaded creature is on the server");
                    ctx.AssertEqual(near?.Text("summary"), "0", "the reloaded creature has no live summary on a Volund server");
                }
                else ctx.Log("receivers and save-and-reload are checked on a client of the dedicated server");

                ctx.Fail("missing: serialized bytes per send with credit switched off (no switch in the public API), and framing, send cadence " +
                    "and frame time in a 20-creature fight (no public per-send measure in the game, the library or the harness)");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static readonly string[] FloorPathNames =
        {
            "weapon", "routed", "direct", "poison", "burning", "spirit", "smoke", "stats", "wet", "fall", "edge", "timed",
        };

        private static bool TickPath(string path) => path == "poison" || path == "burning" || path == "spirit" || path == "smoke" || path == "stats" || path == "wet";

        private static void StartPath(string path, Character v, Player player, ItemDrop.ItemData sword, SE_Stats drain)
        {
            var seman = v.GetSEMan();
            HitData Calm(HitData hit) { hit.m_staggerMultiplier = 0f; return hit; }
            switch (path)
            {
                case "weapon": Hits.Land(v, Calm(Weapon(player, v, sword))); break;
                case "routed": Health.TryHit(v, Calm(Plain(v, Blunt(40f)))); break;
                case "direct": Health.TryDamage(v, Calm(Plain(v, Blunt(40f)))); break;
                case "poison": Health.TryHit(v, Plain(v, new HitData.DamageTypes { m_poison = 1000f })); break;
                case "burning": Health.TryHit(v, Plain(v, new HitData.DamageTypes { m_fire = 1000f })); break;
                case "spirit": Health.TryHit(v, Plain(v, new HitData.DamageTypes { m_spirit = 1000f })); break;
                case "smoke": AddSmoke(v); break;
                case "stats": seman.AddStatusEffect(drain, resetTime: true); break;
                case "wet": v.m_tolerateWater = false; seman.AddStatusEffect(SEMan.s_statusEffectWet, resetTime: true); break;
                case "fall": Health.TryHit(v, Plain(v, new HitData.DamageTypes { m_damage = 40f }, HitData.HitType.Fall)); break;
                case "edge": v.Damage(new HitData { m_damage = { m_damage = 99999f }, m_hitType = HitData.HitType.EdgeOfWorld }); break;
                case "timed": v.gameObject.AddComponent<CharacterTimedDestruction>().Trigger(0.05f); break;
            }
        }

        private static void StopPath(string path, Character v)
        {
            if (!v) return;
            v.GetSEMan().RemoveAllStatusEffects(quiet: true);
            if (path == "timed") foreach (var t in v.GetComponents<CharacterTimedDestruction>()) UnityEngine.Object.Destroy(t);
        }

        private static IEnumerator RunPath(TestContext ctx, string path, Character v, Applied log, Player player, ItemDrop.ItemData sword, SE_Stats drain,
            bool expectDamage, Action<float> lost)
        {
            float before = v.GetHealth();
            int had = log.Hits.Count;
            StartPath(path, v, player, sword, drain);
            if (expectDamage) yield return Waits.Until(ctx, () => log.Hits.Count > had, 8f, $"{path}: damage applied on {v.m_name}");
            else if (TickPath(path) || path == "timed") yield return Waits.Never(ctx, () => log.Hits.Count > had, 2.5f, $"{path}: nothing applied at the floor");
            StopPath(path, v);
            lost(v ? before - v.GetHealth() : before);
        }

        private static IEnumerator FloorPaths(TestContext ctx) => FloorRun(ctx, false);

        private static IEnumerator ServerFloor(TestContext ctx) => FloorRun(ctx, true);

        private static IEnumerator FloorRun(TestContext ctx, bool server)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var smoke = ObjectDB.instance.GetStatusEffect(SEMan.s_statusEffectSmoked) as SE_Smoke;
                var wet = ObjectDB.instance.GetStatusEffect(SEMan.s_statusEffectWet) as SE_Wet;
                if (smoke == null || !(smoke.m_damage.GetTotalDamage() > 0.1f)) ctx.Fail("the game's Smoked effect deals no damage");
                if (wet == null || !(wet.m_waterDamage > 0.1f)) ctx.Fail("the game's Wet effect deals no water damage");
                string prefab = FindPrefab(c => Normal(c.m_damageModifiers.m_fire) && Normal(c.m_damageModifiers.m_spirit) && Normal(c.m_damageModifiers.m_poison)
                    && Normal(c.m_damageModifiers.m_blunt) && Normal(c.m_damageModifiers.m_slash), Boar, "Deer", "Neck");
                if (prefab == null) ctx.Fail("no creature with Normal blunt, slash, fire, spirit and poison");
                var sword = ctx.GiveItem("SwordBronze");
                if (ctx.Failed || sword == null) yield break;
                var drain = FixtureEffect(scope, "VolundFloorDrain", -40f);
                Character a = null, b = null, control = null;
                yield return Spawn(ctx, prefab, 60f, c => a = c);
                yield return Spawn(ctx, prefab, 120f, c => b = c);
                yield return Spawn(ctx, prefab, 180f, c => control = c);
                if (ctx.Failed) yield break;
                const float Max = 1000000f, Start = 200000f;
                foreach (var c in new[] { a, b, control }) SetHp(ctx, c, Max, Start);
                var logA = scope.Add("A damage", new Applied(a));
                var logB = scope.Add("B damage", new Applied(b));
                var logC = scope.Add("control damage", new Applied(control));
                var logP = scope.Add("player damage", new Applied(player));

                var expected = new Dictionary<string, float>();
                foreach (string path in FloorPathNames)
                {
                    control.SetHealth(Start);
                    yield return RunPath(ctx, path, control, logC, player, sword, drain, true, l => expected[path] = l);
                    if (!(expected[path] > 0f)) ctx.Fail($"{path}: the control lost no HP");
                }
                if (ctx.Failed) yield break;

                var floor = scope.Add("floor 10", Health.Floor(Src("floor"), o => ReferenceEquals(o, a) || ReferenceEquals(o, player), 10f));
                yield return ctx.WaitFrames(2);
                float aLoss = 0f;
                foreach (bool final in new[] { false, true })
                {
                    IDisposable rule = null;
                    if (final)
                        rule = scope.Add("final 1e10", Health.Intercept(Src("final"), DamageStage.Final,
                            (cause, amount) => ReferenceEquals(cause.Victim, a) || ReferenceEquals(cause.Victim, player) ? DamageChange.Replace(1e10f) : DamageChange.Keep));
                    string mode = final ? " (final rule 1e10)" : "";
                    foreach (string path in FloorPathNames)
                    {
                        var victim = path == "edge" ? (Character)player : a;
                        var log = path == "edge" ? logP : logA;
                        float start = path == "edge" ? 20f : 10f + expected[path] / 2f;
                        victim.SetHealth(start);
                        float lost = 0f;
                        yield return RunPath(ctx, path, victim, log, player, sword, drain, true, l => lost = l);
                        float hp = victim.GetHealth();
                        ctx.Assert(hp >= 10f, $"{path}{mode}: A stays at or above 10 (HP {R(hp)})");
                        ctx.Assert(hp <= 10f + 0.001f, $"{path}{mode}: the floor took A down to 10, not short of it (HP {R(hp)})");
                        if (victim == a) aLoss += lost;
                        float rowsAt = Sum(Rows(a));
                        yield return RunPath(ctx, path, victim, log, player, sword, drain, false, l => lost = l);
                        ctx.AssertEqual(victim.GetHealth(), hp, $"{path}{mode}: a hit at the floor removes nothing");
                        ctx.AssertEqual(Sum(Rows(a)), rowsAt, $"{path}{mode}: a hit at the floor adds nothing to A's rows");
                        if (!final)
                        {
                            b.SetHealth(Start);
                            float bLost = 0f;
                            yield return RunPath(ctx, path, b, logB, player, sword, drain, true, l => bLost = l);
                            ctx.AssertEqual(bLost, expected[path], $"{path}: unselected B loses what the unfloored control lost");
                        }
                    }
                    rule?.Dispose();
                }
                ctx.AssertApprox(Sum(Rows(a)), aLoss, 0.01f, "A's contributions sum to its actual HP loss");
                player.SetHealth(player.GetMaxHealth());

                if (server)
                {
                    Character fresh = null;
                    yield return Spawn(ctx, prefab, 240f, c => fresh = c);
                    if (!fresh) yield break;
                    SetHp(ctx, fresh, 1000f, 40.7f);
                    var floorFresh = scope.Add("floor 10 on the fresh victim", Health.Floor(Src("floor-fresh"), o => ReferenceEquals(o, fresh), 10f));
                    yield return ctx.WaitFrames(2);
                    Submit(ctx, fresh, Plain(fresh, Blunt(500f)), new CreditTag(PlayerB, Src("floor-server")), "a floored hit");
                    float ownerHp = fresh.GetHealth();
                    ctx.Assert(ownerHp >= 10f, "the owner keeps the fresh victim at or above 10");
                    var row = One(ctx, Rows(fresh), r => r.PlayerId == PlayerB, "the owner's row for the floored hit");
                    var key = Peers.KeyOf(fresh);
                    ServerReply reply = null;
                    string want = row is Contribution o ? $"{PlayerB}|{(int)ContributionKind.Hit}|{R(Math.Round((double)o.Damage, MidpointRounding.AwayFromZero))}|True" : null;
                    yield return Poll(ctx, Args("read", key.User, key.Id), r => r.Values.TryGetValue("health", out var h) && h == R(ownerHp)
                        && r.Values.TryGetValue("rows", out var rows) && rows.StartsWith(want ?? "?", StringComparison.Ordinal), 10f, r => reply = r);
                    if (reply == null) yield break;
                    ctx.AssertEqual(reply.Text("health"), R(ownerHp), "the server's copy of the victim's HP is the owner's");
                    ctx.Assert(want != null && (reply.Text("rows") ?? "").StartsWith(want, StringComparison.Ordinal),
                        $"the server sees the published coarse damage: '{reply.Text("rows")}' starts '{want}'");
                    floorFresh.Dispose();
                }
                floor.Dispose();
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static void Nested(Character v)
        {
            if (v) v.Damage(new HitData { m_damage = { m_damage = 1000000f }, m_point = v.GetCenterPoint() });
        }

        private static IEnumerator FloorCallbacks(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var warnings = LogCapture.Start(scope, e => e.Source?.SourceName == "Volund");
                ClearRagdolls(scope, Ragdolls());
                Character trigger = null, s1 = null, u1 = null, s2 = null, u2 = null, boss = null, x = null, y = null, replica = null;
                yield return Spawn(ctx, Boar, 0f, c => trigger = c);
                yield return Spawn(ctx, Boar, 40f, c => s1 = c);
                yield return Spawn(ctx, Boar, 80f, c => u1 = c);
                yield return Spawn(ctx, Boar, 120f, c => s2 = c);
                yield return Spawn(ctx, Boar, 160f, c => u2 = c);
                yield return Spawn(ctx, Boar, 200f, c => x = c);
                yield return Spawn(ctx, Boar, 240f, c => y = c);
                yield return Spawn(ctx, Boar, 280f, c => replica = c);
                yield return Spawn(ctx, "Eikthyr", 320f, c => boss = c, 12f);
                if (ctx.Failed) yield break;
                foreach (var c in new[] { trigger, s1, u1, s2, u2, x, y, replica }) SetHp(ctx, c, 1000f, 1000f);
                Character inside = null;
                int xCalls = 0, yCalls = 0, insideCalls = 0;
                bool Applies(object o)
                {
                    if (ReferenceEquals(o, x) && ++xCalls == 1) throw new InvalidOperationException("scenario: first selection of X fails");
                    if (ReferenceEquals(o, y)) { yCalls++; throw new InvalidOperationException("scenario: selection of Y always fails"); }
                    if (inside != null && ReferenceEquals(o, inside)) insideCalls++;
                    return ReferenceEquals(o, s1) || ReferenceEquals(o, s2);
                }

                Action nested = null;
                scope.Add("final rule on the trigger", Health.Intercept(Src("floor-cb-rule"), DamageStage.Final, (cause, amount) =>
                {
                    if (ReferenceEquals(cause.Victim, trigger)) { var work = nested; nested = null; work?.Invoke(); }
                    return DamageChange.Keep;
                }));
                IEnumerator Fire(Action work)
                {
                    nested = work;
                    Health.TryHit(trigger, Plain(trigger, Blunt(1f)));
                    ctx.Assert(nested == null, "the trigger's Final rule ran");
                    yield return ctx.WaitFrames(1);
                }

                scope.Add("floor 10", Health.Floor(Src("floor-cb"), Applies, 10f));
                nested = () => Nested(x);
                Health.TryHit(trigger, Plain(trigger, Blunt(1f)));
                ctx.AssertEqual(x.GetHealth(), 10f, "X, whose selection threw, is protected at 10");
                int xAfterHit = xCalls;
                ctx.AssertEqual(xAfterHit, 1, "X's selection was asked once, and failed");

                yield return Waits.Until(ctx, () => xCalls > xAfterHit, 5f, "X's selection is retried on an update with no hit");
                if (!x) { ctx.Fail("X is gone before its full-damage hit"); yield break; }
                Health.TryHit(x, Plain(x, Blunt(1000000f)));
                ctx.Assert(x.GetHealth() <= 0f, "after the successful retry X takes full damage");
                ctx.AssertEqual(warnings.Lines.Count(l => l.Contains("first selection of X")), 1, "X's exception is logged once");

                var view = replica.GetComponent<ZNetView>();
                view.GetZDO().SetOwner(HarnessMode.ClientOfServer && ZNet.instance.GetServerPeer() != null ? ZNet.instance.GetServerPeer().m_uid : 1L);
                ctx.Assert(!view.IsOwner(), "the replica is not owned here when its floor is registered");
                scope.Add("replica floor", Health.Floor(Src("floor-cb-replica"), o => ReferenceEquals(o, replica), 10f));

                yield return Fire(() =>
                {
                    Nested(s1);
                    Nested(u1);
                    var go = UnityEngine.Object.Instantiate(ZNetScene.instance.GetPrefab(Boar), Creatures.Beside(ctx, 9f, 20f), Quaternion.identity);
                    FixtureScenery.Track(ctx, go, Boar);
                    var ai = go.GetComponent<BaseAI>();
                    if (ai) ai.enabled = false;
                    go.GetComponent<CharacterDrop>()?.m_drops.Clear();
                    inside = go.GetComponent<Character>();
                    Nested(inside);
                });
                ctx.AssertEqual(s1 ? s1.GetHealth() : -1f, 10f, "final rule: the selected creature survives at 10");
                ctx.Assert(!u1 || u1.GetHealth() <= 0f, "final rule: the unselected creature takes full damage on its first hit");
                ctx.AssertEqual(inside ? inside.GetHealth() : -1f, 10f, "a creature created and hit inside the callback keeps 10");
                if (inside)
                {
                    Health.TryHit(inside, Plain(inside, Blunt(1000000f)));
                    ctx.Assert(insideCalls >= 1, "its actual selection was asked once outside the callback");
                    ctx.Assert(inside.GetHealth() <= 0f, "on ordinary contact it uses its actual (unselected) answer");
                }

                byte[] ping = { 1 };
                bool handled = false;
                var channel = scope.Add("channel", Channels.Open(Src("floor-cb-channel"), 16, message =>
                {
                    handled = true;
                    Nested(s2);
                    Nested(u2);
                }));
                if (HarnessMode.ClientOfServer)
                {
                    ServerReply opened = null;
                    yield return Ask(ctx, new[] { "channel" }, r => opened = r);
                    if (opened == null) yield break;
                }
                channel.ToPeer(Peers.Local, ping);
                yield return Waits.Until(ctx, () => handled, 10f, "the channel handler ran");
                ctx.AssertEqual(s2 ? s2.GetHealth() : -1f, 10f, "channel callback: the selected creature survives at 10");
                ctx.Assert(!u2 || u2.GetHealth() <= 0f, "channel callback: the unselected creature takes full damage");

                ctx.Assert(boss.IsBoss(), "the boss fixture is a boss");
                SetHp(ctx, boss, 5000f, 5000f);
                scope.Add("floor 20", Health.Floor(Src("floor-cb-boss"), o => ReferenceEquals(o, boss), 20f));
                yield return ctx.WaitFrames(1);
                yield return Fire(() => Nested(boss));
                ctx.AssertEqual(boss.GetHealth(), 20f, "the next nested hit on the boss preserves 20");

                yield return Waits.Until(ctx, () => yCalls >= 3, 5f, "Y's selection is tried three times");
                yield return ctx.WaitFrames(5);
                ctx.AssertEqual(yCalls, 3, "no fourth try for Y");
                Health.TryHit(y, Plain(y, Blunt(1000000f)));
                ctx.AssertEqual(y.GetHealth(), 10f, "Y stays selected after three failures");
                ctx.AssertEqual(yCalls, 3, "the hit asked Y's selection no more");
                ctx.AssertEqual(warnings.Lines.Count(l => l.Contains("always fails")), 1, "Y's exception is logged once");

                yield return Waits.Until(ctx, () => replica && view.IsValid() && view.IsOwner(), 10f, "the game gives the replica's record to this client");
                yield return Fire(() => Nested(replica));
                ctx.AssertEqual(replica ? replica.GetHealth() : -1f, 10f, "the replica's first nested hit honours its floor");

                var heard = new List<ServiceStatus>();
                Action<ServiceStatus> hear = status => { if (status.Service == ServiceNames.Health) heard.Add(status); };
                scope.Subscribe("health status changes", () => Api.StatusChanged += hear, () => Api.StatusChanged -= hear);
                using (TestOutages.Inject(Src("outage-before"), ServiceNames.Health, "health.floor.callbacks registers while health is out"))
                {
                    TestOutages.Deliver();
                    Exception refused = null;
                    try { Health.Floor(Src("floor-cb-unavailable"), _ => true, 10f).Dispose(); }
                    catch (Exception e) { refused = e; }
                    ctx.Assert(refused is ServiceUnavailableException, "registering a floor with unavailable health fails: " + refused?.GetType().Name);
                }
                TestOutages.Deliver();
                yield return ctx.WaitFrames(2);
                if (!Api.GetStatus(ServiceNames.Health).IsUsable)
                {
                    ctx.Fail("health did not come back after its test outage was undone: " + Api.GetStatus(ServiceNames.Health).Summary);
                    yield break;
                }
                heard.Clear();
                using (Health.Floor(Src("floor-cb-before-outage"), _ => false, 10f))
                using (TestOutages.Inject(Src("outage-after"), ServiceNames.Health, "health.floor.callbacks disables health after registering"))
                {
                    TestOutages.Deliver();
                    ctx.Assert(heard.Any(status => !status.IsUsable), "disabling health afterwards raises its status change");
                }
                TestOutages.Deliver();
            }
        }

        private const string OutageUnchanged = "volund.credit.outage-unchanged";

        private const string FixtureMark = "bench.test.fixture";

        private static readonly int[] VolundKeys = { DeathKey.GetStableHashCode(), SummaryKey.GetStableHashCode(), CreditKey.GetStableHashCode() };

        private static Dictionary<int, string> s_keyNames;

        private static string KeyName(int hash)
        {
            if (s_keyNames == null)
            {
                s_keyNames = new Dictionary<int, string>();
                foreach (var f in typeof(ZDOVars).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.FieldType == typeof(int)))
                {
                    int h = (int)f.GetValue(null);
                    if (!s_keyNames.ContainsKey(h)) s_keyNames.Add(h, "ZDOVars." + f.Name);
                }
                s_keyNames[FixtureMark.GetStableHashCode()] = FixtureMark;
            }
            if (s_keyNames.TryGetValue(hash, out var name)) return name;
            var player = Player.m_localPlayer;
            if (player && hash == (ZDOVars.s_attackers + player.GetPlayerName()).GetStableHashCode()) return "attacker flag " + player.GetPlayerName();
            return "#" + hash.ToString(CultureInfo.InvariantCulture);
        }

        private static string SpawnTimeKey => "long " + KeyName(ZDOVars.s_spawnTime);

        private const string OwnIdHash = "(own ZDO ID hash)";

        private static string LookTargetKey => "vec3 " + KeyName(ZDOVars.s_lookTarget);

        private enum Sampled { None, Velocity, Tilt, Look }

        private static Sampled SampledKind(string key, string victim)
        {
            if (key == "vec3 " + KeyName(ZDOVars.s_bodyVelocity) || key == "vec3 " + KeyName(ZDOVars.s_velHash) || key == "vec3 " + KeyName(ZDOVars.s_bodyVelHash))
                return Sampled.Velocity;
            if (key == "quat " + KeyName(ZDOVars.s_tiltrot)) return Sampled.Tilt;
            if (key == LookTargetKey && victim == "local player") return Sampled.Look;
            return Sampled.None;
        }

        private const double StillBound = 0.01;

        private const double LookBound = 0.05;

        private const double TiltArcTolerance = 0.01;

        private static double[] Parts(string value) =>
            value.Split(',').Select(p => double.Parse(p, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();

        private static string Held(SortedDictionary<string, string> keys, string key) => keys.TryGetValue(key, out var v) ? v : "(absent)";

        private static List<string> CheckSampled(Sampled kind, string key, OutageStep a, OutageStep b, out string reading)
        {
            var problems = new List<string>();
            foreach (var (s, mode) in new[] { (a, "available"), (b, "unavailable") })
                if (s.SameFrame && s.Changed(key))
                    problems.Add($"{mode}: the hit's own call wrote it ({Held(s.Before, key)} to {Held(s.After, key)})");
            if (!a.After.ContainsKey(key) || !b.After.ContainsKey(key))
            {
                reading = $"after the hit available {Held(a.After, key)}, unavailable {Held(b.After, key)}: no value bound read";
                return problems;
            }
            double[] pa = Parts(a.After[key]), pb = Parts(b.After[key]);
            switch (kind)
            {
                case Sampled.Velocity:
                {
                    double sa = Math.Sqrt(pa.Sum(v => v * v)), sb = Math.Sqrt(pb.Sum(v => v * v));
                    reading = $"speed {R(sa)} and {R(sb)} m/s, bound {R(StillBound)} in each";
                    if (!(sa <= StillBound)) problems.Add($"available: speed {R(sa)} m/s above {R(StillBound)}");
                    if (!(sb <= StillBound)) problems.Add($"unavailable: speed {R(sb)} m/s above {R(StillBound)}");
                    break;
                }
                case Sampled.Tilt:
                    problems.AddRange(TiltArc.Check(pa, pb, TiltArcTolerance, Math.Min(a.TiltStep, b.TiltStep), out reading));
                    break;
                default:
                {
                    double d = Math.Sqrt(pa.Zip(pb, (x, y) => (x - y) * (x - y)).Sum());
                    reading = $"{R(d)} m apart, bound {R(LookBound)}";
                    if (!(d <= LookBound)) problems.Add($"{R(d)} m apart, above {R(LookBound)}");
                    break;
                }
            }
            return problems;
        }

        private static SortedDictionary<string, string> GameKeys(Character c)
        {
            var keys = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var zdo = Zdo(c);
            if (zdo == null) return keys;
            string own = zdo.m_uid.ToString();
            int mark = FixtureMark.GetStableHashCode();
            ZDOExtraData.GetData(zdo.m_uid, out var floats, out var vec3s, out var quats, out var ints, out var longs, out var strings, out var bytes, out var connection);
            void Add(string type, int hash, string value)
            {
                if (Array.IndexOf(VolundKeys, hash) < 0) keys[type + " " + KeyName(hash)] = value;
            }
            for (int i = 0; i < floats.Count; i++) Add("float", floats[i].Key, R(floats[i].Value));
            for (int i = 0; i < vec3s.Count; i++) { var v = vec3s[i].Value; Add("vec3", vec3s[i].Key, $"{R(v.x)},{R(v.y)},{R(v.z)}"); }
            for (int i = 0; i < quats.Count; i++) { var q = quats[i].Value; Add("quat", quats[i].Key, $"{R(q.x)},{R(q.y)},{R(q.z)},{R(q.w)}"); }
            int ownHash = zdo.m_uid.GetHashCode();
            for (int i = 0; i < ints.Count; i++)
                Add("int", ints[i].Key, ints[i].Key == ZDOVars.s_seed && ints[i].Value == ownHash ? OwnIdHash : ints[i].Value.ToString(CultureInfo.InvariantCulture));
            for (int i = 0; i < longs.Count; i++) Add("long", longs[i].Key, longs[i].Value.ToString(CultureInfo.InvariantCulture));
            for (int i = 0; i < strings.Count; i++)
                Add("string", strings[i].Key, strings[i].Key == mark ? (strings[i].Value ?? "").Replace(own, "(own ZDO ID)") : strings[i].Value);
            for (int i = 0; i < bytes.Count; i++) Add("bytes", bytes[i].Key, bytes[i].Value == null ? "(null)" : Convert.ToBase64String(bytes[i].Value));
            if (connection != null && connection.m_type != ZDOExtraData.ConnectionType.None) keys["connection"] = connection.m_type + " " + connection.m_target;
            return keys;
        }

        private static Dictionary<PlayerStatType, float> Stats() =>
            ValheimGame.instance.GetPlayerProfile().m_playerStats[0].m_stats.ToDictionary(p => p.Key, p => p.Value);

        private static string StatDelta(Dictionary<PlayerStatType, float> before)
        {
            var now = Stats();
            return string.Join(" ", now.Keys.Union(before.Keys).OrderBy(k => k.ToString(), StringComparer.Ordinal)
                .Select(k => (Type: k, Delta: (now.TryGetValue(k, out float a) ? a : 0f) - (before.TryGetValue(k, out float b) ? b : 0f)))
                .Where(x => x.Delta != 0f).Select(x => $"{x.Type}{(x.Delta > 0f ? "+" : "")}{R(x.Delta)}"));
        }

        private sealed class OutageStep
        {
            internal string What, Victim, Hp, LastType, LastAttacker, Stats;
            internal bool Flagged;
            internal bool SameFrame;
            internal int Attackers, Modifiers;
            internal SortedDictionary<string, string> Before, After;
            internal double TiltStep;
            internal string Target;

            internal bool Changed(string key) => !Before.TryGetValue(key, out var was) || !After.TryGetValue(key, out var now) || was != now;
        }

        private sealed class OutagePass
        {
            internal readonly bool Credit;
            internal readonly List<OutageStep> Steps = new List<OutageStep>();
            internal readonly Dictionary<string, Character> Fixtures = new Dictionary<string, Character>(StringComparer.Ordinal);
            internal readonly Dictionary<string, (long From, long To)> Spawned = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
            internal string Kill;
            internal float Kills = float.NaN;
            internal OutagePass(bool credit) => Credit = credit;

            internal string Label(Character c)
            {
                if (!c) return "(none)";
                if (c == Player.m_localPlayer) return "local player";
                foreach (var pair in Fixtures) if (pair.Value == c) return pair.Key;
                return "other " + c.name;
            }

            internal void Take(string what, string victim, Character v, SortedDictionary<string, string> before, Dictionary<PlayerStatType, float> stats, bool sameFrame = true)
            {
                var last = Last(v);
                var ai = v.GetComponent<MonsterAI>();
                Steps.Add(new OutageStep
                {
                    What = what, Victim = victim, Hp = R(v.GetHealth()), SameFrame = sameFrame,
                    TiltStep = Time.fixedDeltaTime * v.m_groundTiltSpeed,
                    Target = ai == null ? "(no MonsterAI)" : Label(ai.GetTargetCreature()) + (ai.GetStaticTarget() != null ? ", a static target" : ""),
                    LastType = last == null ? "(none)" : last.m_hitType.ToString(),
                    LastAttacker = last == null ? "(none)" : Label(last.GetAttacker()),
                    Flagged = Flagged(v, Player.m_localPlayer), Attackers = Attackers(v), Modifiers = Modifiers(v),
                    Stats = StatDelta(stats), Before = before, After = GameKeys(v),
                });
            }
        }

        private static IEnumerator OutageUnchangedRun(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            ctx.Log($"{OutageUnchanged}: not covered: a flagged remote player's routed registrations and statistic delta (waits for a second account)");
            ctx.Log($"{OutageUnchanged}: compares credit on with credit off inside this one Volund build; it does not compare against a game without " +
                "Volund, so a change Volund's patches make that an outage leaves in place is not seen");
            ctx.Log($"{OutageUnchanged}: loose keys: {SpawnTimeKey} (time ticks; bound: each pass's value inside the ZNet.GetTime() window read " +
                "just before and after that victim's own spawn); int ZDOVars.s_seed (exact once its value is checked to be the victim's own ZDO ID " +
                "hash); sampled keys vec3 ZDOVars.s_bodyVelocity, vec3 ZDOVars.s_velHash, vec3 ZDOVars.s_bodyVelHash (not changed by a hit's own " +
                "call; under 0.01 m/s in each pass), quat ZDOVars.s_tiltrot (not changed by a hit's own call; both tilts on one arc from upright, " +
                "arc residual 0.01 degree, and at most one fixed step of the visual's turn apart; the ground normal is not read) and the local " +
                "player's vec3 ZDOVars.s_lookTarget (not changed by a hit's own call; within 0.05 m). Sampled keys are visited when either pass " +
                "holds them before or after a hit; \"not changed by a hit's own call\" is checked on hits read in their own frame, not on poison " +
                "ticks. Every other key is compared exactly");
            ctx.Log($"{OutageUnchanged}: made alike: each pass hits only after every creature's first head-look write, so a hit in a creature's " +
                "first 0.2 s is not covered; creature AI is off in both passes, so BaseAI's update after a hit (finding enemies, moving, " +
                "attacking, fleeing) is not covered");
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ClearRagdolls(scope, Ragdolls());
                var sword = ctx.GiveItem("SwordBronze");
                if (sword == null) { ctx.Fail("no SwordBronze to hit with"); yield break; }

                var on = new OutagePass(credit: true);
                yield return OutagePassRun(ctx, on, sword);
                if (ctx.Failed) yield break;
                ctx.AssertEqual(problems.Lines.Count, 0, "credit available: no Volund warning or error: " + string.Join(" / ", problems.Lines));

                var off = new OutagePass(credit: false);
                using (TestOutages.Inject(Src("outage-unchanged"), ServiceNames.DamageCredit, "credit.outage-unchanged runs its second pass with credit unavailable"))
                {
                    TestOutages.Deliver();
                    ctx.Assert(!Api.IsUsable(ServiceNames.DamageCredit), "damage-credit is unavailable for the second pass");
                    ctx.Assert(Api.IsUsable(ServiceNames.Health) && Health.Installed, "health stays usable while credit is out");
                    if (!ctx.Failed) yield return OutagePassRun(ctx, off, sword);
                }
                TestOutages.Deliver();
                yield return ctx.WaitFrames(2);
                ctx.Assert(Api.IsUsable(ServiceNames.DamageCredit), "damage-credit is usable again after its test outage: " + Api.GetStatus(ServiceNames.DamageCredit).Summary);
                if (on.Steps.Count > 0 && off.Steps.Count > 0) CompareOutagePasses(ctx, on, off);
            }
        }

        private static IEnumerator OutagePassRun(TestContext ctx, OutagePass pass, ItemDrop.ItemData sword)
        {
            var player = Player.m_localPlayer;
            string mode = pass.Credit ? "credit available" : "credit unavailable";
            ctx.Log($"{OutageUnchanged}: pass with {mode} starts at world time {R(Observe.WorldTime ?? double.NaN)}");
            var ragdolls = Ragdolls();
            foreach (var (label, degrees, distance) in new[] { ("weapon victim", 60f, 6f), ("poison victim", 120f, 6f), ("kill victim", 180f, 6f), ("biter", 240f, 4f) })
            {
                long from = ZNet.instance.GetTime().Ticks;
                Character spawned = null;
                yield return Spawn(ctx, Boar, degrees, x => spawned = x, distance);
                long to = ZNet.instance.GetTime().Ticks;
                if (!spawned) yield break;
                pass.Fixtures[label] = spawned;
                pass.Spawned[label] = (from, to);
            }
            Character w = pass.Fixtures["weapon victim"], p = pass.Fixtures["poison victim"], k = pass.Fixtures["kill victim"], biter = pass.Fixtures["biter"];
            if (!Normal(p.m_damageModifiers.m_poison) || ValheimGame.m_worldLevel > 0)
            {
                ctx.Fail($"the fixture needs a Normal poison modifier and world level 0 (found {p.m_damageModifiers.m_poison}, level {ValheimGame.m_worldLevel})");
                yield break;
            }
            SetHp(ctx, w, 1000f, 1000f);
            SetHp(ctx, p, 1000f, 1000f);
            SetHp(ctx, k, 1000f, 5f);
            player.SetHealth(player.GetMaxHealth());
            yield return Waits.FixedSteps(10);
            bool looked = false;
            yield return Waits.Until(ctx, () => pass.Fixtures.Values.All(f => f && GameKeys(f).ContainsKey(LookTargetKey)), 5f,
                $"{mode}: every creature's first head-look write before the first hit", ok => looked = ok);
            if (!looked) yield break;

            var stats = Stats();
            var before = GameKeys(w);
            Hits.Land(w, Weapon(player, w, sword));
            pass.Take("player weapon hit", "weapon victim", w, before, stats);
            ctx.AssertEqual(pass.Steps[pass.Steps.Count - 1].Target, "local player", $"{mode}: the weapon hit makes the player its victim's MonsterAI target");
            if (pass.Credit) ctx.AssertEqual(Rows(w).Count, 1, $"{mode}: credit records the weapon hit: {Text(Rows(w))}");
            else ctx.Assert(Summary(w) == null, $"{mode}: no credit summary is published for the weapon hit");

            yield return Waits.Until(ctx, () => player.GetAdrenaline() == 0f, 60f, $"{mode}: the player's adrenaline is spent before the creature's hit");
            yield return ctx.WaitFrames(2);
            stats = Stats();
            before = GameKeys(player);
            Hits.Land(player, Hits.Melee(biter, player, Blunt(5f)));
            pass.Take("creature hit on the player", "local player", player, before, stats);

            int poison = SEMan.s_statusEffectPoison;
            var prev = GameKeys(p);
            var tickStats = Stats();
            int ticks = 0;
            Action<float, Character> onTick = (damage, attacker) =>
            {
                ticks++;
                pass.Take($"poison tick {ticks}", "poison victim", p, prev, tickStats, sameFrame: false);
                prev = pass.Steps[pass.Steps.Count - 1].After;
                tickStats = Stats();
            };
            p.m_onDamaged += onTick;
            try
            {
                var doseBefore = prev;
                var doseStats = tickStats;
                Hits.Land(p, Hits.Melee(player, p, new HitData.DamageTypes { m_poison = 200f }));
                pass.Take("poison dose", "poison victim", p, doseBefore, doseStats);
                prev = pass.Steps[pass.Steps.Count - 1].After;
                tickStats = Stats();
                ctx.Assert(Has(p, poison), $"{mode}: the dose installs poison");
                yield return Waits.Until(ctx, () => !Has(p, poison), 120f, $"{mode}: the poison runs out");
                ctx.Assert(ticks > 0, $"{mode}: the poison ticked ({ticks} ticks)");
            }
            finally
            {
                if (p) p.m_onDamaged -= onTick;
            }

            yield return Waits.Until(ctx, () => player.GetAdrenaline() == 0f, 60f, $"{mode}: the player's adrenaline is spent before the fall");
            yield return ctx.WaitFrames(2);
            stats = Stats();
            before = GameKeys(player);
            var fall = new HitData { m_hitType = HitData.HitType.Fall, m_point = player.transform.position, m_dir = Vector3.up };
            fall.m_damage.m_damage = 10f;
            Hits.Land(player, fall);
            pass.Take("fall", "local player", player, before, stats);

            bool died = false;
            Action onDeath = () => died = true;
            k.m_onDeath += onDeath;
            try
            {
                stats = Stats();
                before = GameKeys(k);
                Hits.Land(k, Weapon(player, k, sword));
                pass.Take("killing hit", "kill victim", k, before, stats);
                yield return Waits.Until(ctx, () => died, 10f, $"{mode}: the killing hit's victim dies");
                yield return ctx.WaitFrames(2);
                pass.Kill = StatDelta(stats);
                pass.Kills = Stat(PlayerStatType.EnemyKills) - (stats.TryGetValue(PlayerStatType.EnemyKills, out float killsBefore) ? killsBefore : 0f);
            }
            finally
            {
                if (k) k.m_onDeath -= onDeath;
            }
            ctx.Log($"{OutageUnchanged}: pass with {mode}: {pass.Steps.Count} hits, {ticks} poison ticks, kill statistics {pass.Kill}");

            foreach (var c in pass.Fixtures.Values)
            {
                var view = c ? c.GetComponent<ZNetView>() : null;
                if (view && view.IsValid() && view.IsOwner()) ZNetScene.instance.Destroy(c.gameObject);
            }
            foreach (var r in UnityEngine.Object.FindObjectsByType<Ragdoll>(FindObjectsSortMode.None))
            {
                var view = r ? r.GetComponent<ZNetView>() : null;
                if (r && !ragdolls.Contains(r) && view && view.IsValid() && view.IsOwner()) ZNetScene.instance.Destroy(r.gameObject);
            }
            yield return ctx.WaitFrames(5);
        }

        private static void CompareOutagePasses(TestContext ctx, OutagePass on, OutagePass off)
        {
            ctx.AssertEqual(string.Join(" / ", off.Steps.Select(s => s.What)), string.Join(" / ", on.Steps.Select(s => s.What)),
                "the same hits in the same order with credit unavailable");
            int n = Math.Min(on.Steps.Count, off.Steps.Count);
            for (int i = 0; i < n; i++)
            {
                OutageStep a = on.Steps[i], b = off.Steps[i];
                string at = $"{a.What} on the {a.Victim}";
                ctx.AssertEqual(b.Hp, a.Hp, at + ": exact HP");
                ctx.AssertEqual(b.LastType, a.LastType, at + ": last hit's type");
                ctx.AssertEqual(b.LastAttacker, a.LastAttacker, at + ": last hit's attacker");
                ctx.AssertEqual(b.Target, a.Target, at + ": MonsterAI's target, by role");
                ctx.AssertEqual(b.Flagged, a.Flagged, at + ": the local player's attacker flag");
                ctx.AssertEqual(b.Attackers, a.Attackers, at + ": attacker count");
                ctx.AssertEqual(b.Modifiers, a.Modifiers, at + ": kill modifiers");
                ctx.AssertEqual(b.Stats, a.Stats, at + ": the local player's statistic delta");
                ctx.AssertEqual(string.Join(", ", b.After.Keys), string.Join(", ", a.After.Keys), at + ": the complete non-Volund key set");
                var differ = new List<string>();
                var sampled = new List<string>();
                var outside = new List<string>();
                foreach (var key in a.Before.Keys.Union(a.After.Keys).Union(b.Before.Keys).Union(b.After.Keys).OrderBy(k => k, StringComparer.Ordinal))
                {
                    var kind = SampledKind(key, a.Victim);
                    if (kind != Sampled.None)
                    {
                        var problems = CheckSampled(kind, key, a, b, out string reading);
                        sampled.Add($"{key} {reading}");
                        outside.AddRange(problems.Select(p => $"{key}: {p}"));
                        continue;
                    }
                    if (!a.After.TryGetValue(key, out var va) || !b.After.TryGetValue(key, out var vb)) continue;
                    if (key == SpawnTimeKey && !a.Changed(key) && !b.Changed(key)
                        && on.Spawned.TryGetValue(a.Victim, out var wa) && off.Spawned.TryGetValue(b.Victim, out var wb)
                        && long.TryParse(va, NumberStyles.Integer, CultureInfo.InvariantCulture, out long ta)
                        && long.TryParse(vb, NumberStyles.Integer, CultureInfo.InvariantCulture, out long tb))
                    {
                        bool inside = wa.From <= ta && ta <= wa.To && wb.From <= tb && tb <= wb.To;
                        ctx.Log($"{OutageUnchanged}: loose key {key}, {at}: available {va} in [{wa.From}, {wa.To}], unavailable {vb} in [{wb.From}, {wb.To}]: " +
                            (inside ? "inside" : "outside") + " the bound");
                        ctx.Assert(inside, $"{at}: {key} lies inside each pass's own spawn window");
                        continue;
                    }
                    if (va != vb) differ.Add($"{key}: available {va}, unavailable {vb}");
                }
                ctx.Assert(differ.Count == 0, $"{at}: every key's value is equal" + (differ.Count == 0 ? "" : ": " + string.Join("; ", differ)));
                if (sampled.Count > 0)
                {
                    bool sameFrame = a.SameFrame && b.SameFrame;
                    ctx.Log($"{OutageUnchanged}: sampled keys, {at}" + (sameFrame ? "" : " (a tick: no same-frame read before it)") + ": " + string.Join("; ", sampled));
                    ctx.Assert(outside.Count == 0, $"{at}: " + (sameFrame
                            ? "sampled keys are not written by the hit's own call and hold their bounds"
                            : "sampled keys hold their bounds (a tick: whether its own call writes them is not checked)") +
                        (outside.Count == 0 ? "" : ": " + string.Join("; ", outside)));
                }
            }
            ctx.AssertEqual(off.Kill, on.Kill, "the kill: the local player's statistic delta from the killing hit to the death");
            ctx.AssertEqual(on.Kills, 1f, "credit available: the local player's EnemyKills rises by exactly one from the killing hit to the death");
            ctx.AssertEqual(off.Kills, 1f, "credit unavailable: the local player's EnemyKills rises by exactly one from the killing hit to the death");
        }

        private static IEnumerator MassKill(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                ClearRagdolls(scope, Ragdolls());
                string listener = null;
                yield return ListenReports(ctx, id => listener = id);
                if (listener == null) yield break;
                var victims = new List<Character>();
                for (int i = 0; i < 70; i++)
                {
                    Character c = null;
                    yield return Spawn(ctx, Boar, i * (360f / 35f), x => c = x, i < 35 ? 8f : 14f);
                    if (!c) yield break;
                    victims.Add(c);
                }
                yield return ctx.WaitRealtime(1.5f);
                var deaths = victims.Select(v => scope.Add("death watch", new DeathWatch(v))).ToList();
                foreach (var v in victims)
                    Submit(ctx, v, Plain(v, Blunt(1000000f)), new CreditTag(PlayerB, Src("mass")), "a lethal hit");
                yield return Waits.Until(ctx, () => deaths.All(d => d.Died), 10f, "all 70 deaths occur");
                var kills = new HashSet<Guid>(deaths.Where(d => d.Report != null).Select(d => d.Report.KillId));
                ctx.AssertEqual(kills.Count, 70, "70 distinct kill IDs on the owner");

                ServerReply reply = null;
                yield return Poll(ctx, new[] { "reports" }, r => r.Values.TryGetValue("n", out var n) && n == "64", 15f, r => reply = r);
                yield return ctx.WaitRealtime(4f);
                yield return Ask(ctx, new[] { "reports" }, r => reply = r);
                if (reply == null) yield break;
                int count = int.Parse(reply.Text("n") ?? "0", CultureInfo.InvariantCulture);
                var ids = Enumerable.Range(0, count).Select(i => reply.Text("id" + i)).ToList();
                var times = Enumerable.Range(0, count).Select(i => double.Parse(reply.Text("t" + i) ?? "0", CultureInfo.InvariantCulture)).OrderBy(t => t).ToList();
                ctx.AssertEqual(count, 64, "64 Reported arrive on the server");
                ctx.AssertEqual(ids.Distinct().Count(), 64, "64 distinct kill IDs");
                ctx.Assert(ids.All(id => Guid.TryParseExact(id, "N", out var g) && kills.Contains(g)), "every Reported is one of the owner's kills");
                int peak = 0;
                for (int i = 0; i < times.Count; i++) peak = Math.Max(peak, times.Count(t => t >= times[i] && t < times[i] + 1.0));
                ctx.Assert(peak <= 20, $"at most 20 arrivals in any sliding second (peak {peak})");
                yield return ServerFixtures.Release(ctx, listener);
                ctx.Fail("missing: ragdoll sends, bytes per send and total bytes until the ragdolls disappear (no public per-send measure)");
            }
        }

        private static IEnumerator ServerReport(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var ragdolls = Ragdolls();
                ClearRagdolls(scope, ragdolls);
                var credited = new List<KillReport>();
                Action<KillReport> onCredited = credited.Add;
                scope.Subscribe("credited listener", () => Kills.Credited += onCredited, () => Kills.Credited -= onCredited);
                string listener = null;
                yield return ListenReports(ctx, id => listener = id);
                if (listener == null) yield break;

                foreach (int markerBytes in new[] { 0, 256, 257 })
                {
                    string what = markerBytes == 0 ? "a kill" : $"a {markerBytes}-byte marker";
                    Character v = null;
                    yield return Spawn(ctx, Boar, 60f + markerBytes / 4f, c => v = c);
                    if (!v) yield break;
                    SetHp(ctx, v, 1000f, 1000f);
                    var id = v.GetZDOID();
                    Submit(ctx, v, Plain(v, Blunt(10f)), new CreditTag(player.GetPlayerID(), Src("report")), what + ": the player's hit");
                    Submit(ctx, v, Plain(v, Blunt(10f)), new CreditTag(PlayerC, Src("report")), what + ": an absent player's hit");
                    var death = scope.Add(what + " death watch", new DeathWatch(v));
                    string marker = new string('x', markerBytes);
                    bool ok = Health.TryDamage(v, Plain(v, Blunt(1000000f)), markerBytes == 0 ? null : marker, out var status);
                    ctx.Assert(ok && status == HealthSubmission.Submitted, $"{what}: the lethal hit is submitted ({status})");
                    yield return Waits.Until(ctx, () => death.Died, 5f, what + ": the victim dies");
                    if (!death.Died || death.Report == null) { ctx.Fail(what + ": no owner report"); continue; }
                    var report = death.Report;

                    ServerReply seen = null;
                    yield return Poll(ctx, new[] { "report", report.KillId.ToString("N") }, r => r.Values.TryGetValue("found", out var f) && f == "true", 10f, r => seen = r);
                    if (seen == null || seen.Values["found"] != "true") { ctx.Fail(what + ": no Reported on the server"); continue; }
                    ctx.Assert(ZDOMan.instance.GetZDO(id) == null, what + ": the victim had vanished before the event was read");
                    ctx.AssertEqual(seen.Values["count"], "1", what + ": one Reported for the kill ID");
                    ctx.AssertEqual(seen.Values["reporter"], "true", what + ": the reporting connection is this client's, and the server can identify it");
                    if (markerBytes <= 256)
                        ctx.AssertEqual(seen.Values["canon"], Canon(report), what + ": the server's report is the owner's, marker included");
                    else
                    {
                        ctx.AssertEqual(seen.Values["canon"], Canon(report, marker: false), what + ": the server's report is the owner's apart from the marker");
                        ctx.AssertEqual(seen.Values["marker"], "", what + ": a 257-byte marker arrives empty");
                        ctx.AssertEqual(seen.Values["complete"], "false", what + ": with LethalMarkerComplete false");
                    }
                    yield return Waits.Until(ctx, () => credited.Any(k => k.KillId == report.KillId), 10f, what + ": Credited arrives");
                    yield return ctx.WaitRealtime(2f);
                    ctx.AssertEqual(credited.Count(k => k.KillId == report.KillId), 1, what + ": one Credited for the kill ID");
                    ctx.AssertEqual(report.Lethal.Marker, markerBytes == 0 ? "" : marker, what + ": the owner keeps the marker exact");

                    Ragdoll corpse = null;
                    yield return Waits.Until(ctx, () => (corpse = NewRagdoll(ragdolls, death.At)) != null, 5f, what + ": the ragdoll is loaded");
                    if (corpse == null) continue;
                    ragdolls.Add(corpse);
                    KillReport onCorpse = null;
                    yield return Waits.Until(ctx, () => Health.TryReadKill(corpse.GetComponent<ZNetView>(), out onCorpse), 5f, what + ": the corpse has a report");
                    SameReport(ctx, report, onCorpse, what + ": the corpse keeps the exact marker and report");
                }
                yield return ServerFixtures.Release(ctx, listener);
                ctx.Fail("missing: a spectator connection (a second client); reconnecting a contributor before the server's lookup and reusing a peer " +
                    "number after it; a disconnected contributor's (absent) notice; an overlapping crash and reconnect; a server restart before forwarding " +
                    "(no control over the server's lookup and forwarding timing)");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator ServerCredited(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            long playerId = player.GetPlayerID();
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var ragdolls = Ragdolls();
                ClearRagdolls(scope, ragdolls);
                var credited = new List<KillReport>();
                Action<KillReport> onCredited = credited.Add;
                scope.Subscribe("credited listener", () => Kills.Credited += onCredited, () => Kills.Credited -= onCredited);
                string listener = null;
                yield return ListenReports(ctx, id => listener = id);
                if (listener == null) yield break;

                Character v = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                if (!v) yield break;
                SetHp(ctx, v, 1000f, 1000f);
                Submit(ctx, v, Plain(v, Blunt(10f)), new CreditTag(playerId, Src("credited")), "the player's hit");
                var death = scope.Add("death watch", new DeathWatch(v));
                bool ok = Health.TryDamage(v, Plain(v, Blunt(1000000f)), null, out var status);
                ctx.Assert(ok && status == HealthSubmission.Submitted, $"the lethal hit is submitted ({status})");
                yield return Waits.Until(ctx, () => death.Died, 5f, "the victim dies");
                if (!death.Died || death.Report == null) { ctx.Fail("no owner report"); yield break; }
                var report = death.Report;
                ctx.Assert(playerId != 0 && report.Contributions.Any(c => c.PlayerId == playerId), "the report credits this client's player");

                ServerReply seen = null;
                yield return Poll(ctx, new[] { "report", report.KillId.ToString("N") }, r => r.Values.TryGetValue("found", out var f) && f == "true", 10f, r => seen = r);
                if (seen == null || seen.Values["found"] != "true") { ctx.Fail("no Reported on the server"); yield break; }
                yield return Waits.Until(ctx, () => credited.Any(k => k.KillId == report.KillId), 10f, "Credited arrives by player ID");
                yield return ctx.WaitRealtime(2f);
                ctx.AssertEqual(credited.Count(k => k.KillId == report.KillId), 1, "one Credited for the kill ID");
                yield return Poll(ctx, new[] { "report", report.KillId.ToString("N") }, _ => true, 5f, r => seen = r);
                string count = null;
                if (seen != null) seen.Values.TryGetValue("count", out count);
                ctx.AssertEqual(count, "1", "one Reported on the server for the kill ID");
                yield return ServerFixtures.Release(ctx, listener);
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator HeldNotice(TestContext ctx)
        {
            const double NoticeBound = 60;
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            long playerId = player.GetPlayerID();
            if (playerId == 0)
            {
                ctx.Fail("not observable: the local player has ID 0");
                yield break;
            }
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ClearRagdolls(scope, Ragdolls());
                var credited = new List<(KillReport Report, double At)>();
                Action<KillReport> onCredited = k => credited.Add((k, Time.realtimeSinceStartupAsDouble));
                scope.Subscribe("credited listener", () => Kills.Credited += onCredited, () => Kills.Credited -= onCredited);
                string listener = null;
                yield return ListenReports(ctx, id => listener = id);
                if (listener == null) yield break;

                Character v = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                if (!v) yield break;
                SetHp(ctx, v, 1000f, 1000f);
                Submit(ctx, v, Plain(v, Blunt(10f)), new CreditTag(playerId, Src("held-notice")), "the player's hit");
                var watch = scope.Add("death watch", new DeathWatch(v));
                double killedAt = double.NaN;
                Action onKilled = () =>
                {
                    if (double.IsNaN(killedAt)) killedAt = Time.realtimeSinceStartupAsDouble;
                };
                scope.Subscribe("kill time", () => v.m_onDeath += onKilled, () => { if (v) v.m_onDeath -= onKilled; });
                if (ctx.Failed) yield break;

                var death = HeldDeath.Open(ctx, scope, "held-notice");
                if (death == null) yield break;
                death.Kill(ctx);
                yield return Waits.Until(ctx, () => !player || player.IsDead(), 10f, "the player's death");
                if (ctx.Failed) yield break;
                yield return Waits.Until(ctx, () => Player.m_localPlayer == null, 20f, "the dead character's removal");
                if (ctx.Failed) yield break;

                ServerReply who = null;
                yield return Poll(ctx, new[] { "who" },
                    r => r.Values.TryGetValue("known", out var k) && k == "true" && r.Values.TryGetValue("player", out var p) && p == "0",
                    10f, r => who = r);
                if (ctx.Failed) yield break;
                if (who == null || who.Values["known"] != "true" || who.Values["player"] != "0")
                {
                    ctx.Fail($"not observable: the server never read ID 0 for this connection with the respawn held (last read {who})");
                    yield break;
                }
                var view = v ? v.GetComponent<ZNetView>() : null;
                if (!view || !view.IsValid() || !view.IsOwner())
                {
                    ctx.Fail("not observable: this client no longer owns the creature in the 0 window, so it cannot land and report the kill");
                    yield break;
                }
                ctx.Assert(Rows(v).Any(c => c.PlayerId == playerId), "the creature still credits this client's player in the 0 window: " + Text(Rows(v)));
                bool ok = Health.TryDamage(v, Plain(v, Blunt(1000000f)), null, out var status);
                ctx.Assert(ok && status == HealthSubmission.Submitted, $"the lethal hit is submitted ({status})");
                yield return Waits.Until(ctx, () => watch.Died, 5f, "the victim dies");
                if (!watch.Died || watch.Report == null)
                {
                    ctx.Fail("no owner report");
                    yield break;
                }
                var report = watch.Report;
                string kill = report.KillId.ToString("N");
                ctx.Assert(report.Contributions.Any(c => c.PlayerId == playerId), "the report credits this client's player");

                ServerReply receipt = null;
                yield return Poll(ctx, new[] { "receipt", kill }, r => r.Values.TryGetValue("found", out var f) && f == "true", 10f, r => receipt = r);
                if (receipt == null || receipt.Values["found"] != "true")
                {
                    ctx.Fail("no Reported on the server");
                    yield break;
                }
                bool reporterKnown = receipt.Values["known"] == "true";
                string reporter = reporterKnown ? "player " + receipt.Values["player"] : "an unidentified connection";
                ctx.Log($"when Kills.Reported fired the server read the reporter as {reporter}");
                if (!reporterKnown || receipt.Values["player"] != "0")
                {
                    ctx.Fail($"not observable: when the kill reached the server it read the reporter as {reporter}, not ID 0; the 0 window was missed");
                    yield break;
                }
                yield return Waits.Never(ctx, () => credited.Any(k => k.Report.KillId == report.KillId), 2f, "none of this kill's Credited arrives in 2 s while the respawn is held");
                if (ctx.Failed) yield break;

                death.Release();
                yield return Waits.Until(ctx, () => Player.m_localPlayer != null && !Player.m_localPlayer.IsDead(), 30f, "the respawn");
                if (ctx.Failed) yield break;
                double left = killedAt + NoticeBound - Time.realtimeSinceStartupAsDouble;
                if (left <= 0)
                {
                    ctx.Fail(FormattableString.Invariant($"the respawn took past {NoticeBound:0} s after the kill, and no Credited had arrived"));
                    yield break;
                }
                yield return Waits.Until(ctx, () => credited.Any(k => k.Report.KillId == report.KillId), (float)left,
                    FormattableString.Invariant($"Kills.Credited for the kill within {NoticeBound:0} s of it"));
                if (ctx.Failed) yield break;
                yield return ctx.WaitRealtime(6f);
                var notices = credited.Where(k => k.Report.KillId == report.KillId).ToList();
                ctx.AssertEqual(notices.Count, 1, "one Credited for the kill ID");
                double delay = notices[0].At - killedAt;
                ctx.Log(FormattableString.Invariant($"kill to Kills.Credited: {delay:0.000} s (bound {NoticeBound:0} s)"));
                ctx.Assert(delay <= NoticeBound, FormattableString.Invariant($"Kills.Credited {delay:0.000} s after the kill, within {NoticeBound:0} s"));
                yield return Poll(ctx, new[] { "receipt", kill }, _ => true, 5f, r => receipt = r);
                string count = null;
                if (receipt != null) receipt.Values.TryGetValue("count", out count);
                ctx.AssertEqual(count, "1", "one Reported on the server for the kill ID");
                yield return ServerFixtures.Release(ctx, listener);
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static int s_frames;

        private static void SeeFrame(string method)
        {
            if (method == Peer) s_frames++;
        }

        private sealed class Asked
        {
            internal readonly List<OwnerAnswer> Answers = new List<OwnerAnswer>();
            internal OwnerRequestTicket Ticket;
            internal OwnerAnswer Final => Answers.Count > 0 ? Answers[0] : default;
        }

        private static Asked Request(Character target, HitData hit, CreditTag tag)
        {
            var asked = new Asked();
            asked.Ticket = Health.RequestHit(target, hit, tag, asked.Answers.Add);
            return asked;
        }

        private static IEnumerator RequestOwn(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            ctx.Assert(Api.IsUsable(ServiceNames.OwnerRequests), "owner-requests usable");
            var player = Player.m_localPlayer;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var harmony = Probes(scope, "request-own");
                harmony.Patch(GameMethod(typeof(ZRpc), nameof(ZRpc.Invoke), typeof(string), typeof(object[])), prefix: Method(nameof(SeeFrame)));
                s_frames = 0;
                int before = s_frames;
                Peers.AskAdmin(_ => { });
                yield return Waits.Until(ctx, () => s_frames > before, 5f, "control: a library frame to the server is counted");

                Character v = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                if (!v) yield break;
                SetHp(ctx, v, 1000f, 1000f);
                var applied = scope.Add("damage log", new Applied(v));
                var mark = FixtureEffect(scope, "VolundRequestMark", 0f);
                int otherCalls = 0, early = 0, final = 0;
                scope.Add("other plugin's gate", Health.AcceptCredit(new Source(PeerGuid, "gate"), request => { otherCalls++; return null; }));
                scope.Add("early rule", Health.Intercept(Src("request-early"), DamageStage.BeforeResistance, (cause, amount) =>
                {
                    if (ReferenceEquals(cause.Victim, v) && cause.CreditPlayerId == PlayerC) early++;
                    return DamageChange.Keep;
                }));
                scope.Add("final rule", Health.Intercept(Src("request-final"), DamageStage.Final, (cause, amount) =>
                {
                    if (ReferenceEquals(cause.Victim, v) && cause.CreditPlayerId == PlayerC) final++;
                    return DamageChange.Keep;
                }));
                var tag = new CreditTag(PlayerC, Src("request"), "on-behalf");
                HitData Hit()
                {
                    var hit = Hits.Melee(player, v, Blunt(20f));
                    return hit;
                }

                float hp = v.GetHealth();
                var none = Request(v, Hit(), tag);
                yield return Waits.Until(ctx, () => none.Answers.Count > 0, 6f, "an answer without a gate");
                ctx.AssertEqual(none.Final.Kind, OwnerAnswerKind.Refused, "no gate of this GUID: refused");
                ctx.AssertEqual(none.Final.Reason, "No credit gate", "no gate of this GUID: reason");
                ctx.AssertEqual(v.GetHealth(), hp, "no gate: no damage");

                var refusing = Health.AcceptCredit(Src("gate-refuse"), request => "scenario refuses");
                var refused = Request(v, Hit(), tag);
                yield return Waits.Until(ctx, () => refused.Answers.Count > 0, 6f, "an answer with a refusing gate");
                refusing.Dispose();
                ctx.AssertEqual(refused.Final.Kind, OwnerAnswerKind.Refused, "refusing gate: refused");
                ctx.AssertEqual(refused.Final.Reason, "scenario refuses", "refusing gate: its reason");
                ctx.AssertEqual(v.GetHealth(), hp, "refusing gate: no damage");
                yield return ctx.WaitFrames(2);

                bool refuseMark = true;
                PeerIdentity from = default;
                int gateCalls = 0;
                scope.Add("gate", Health.AcceptCredit(Src("gate"), request =>
                {
                    gateCalls++;
                    from = request.Request.From;
                    var copy = (HitData)request.Hit;
                    return refuseMark && copy.m_statusEffectHash == mark.NameHash() ? "fixture status refused" : null;
                }));
                yield return ctx.WaitFrames(1);
                int framesBefore = s_frames, hitsBefore = applied.Hits.Count;
                hp = v.GetHealth();
                var admitted = Request(v, Hit(), tag);
                yield return Waits.Until(ctx, () => admitted.Answers.Count > 0, 6f, "an answer with an admitting gate");
                ctx.AssertEqual(admitted.Final.Kind, OwnerAnswerKind.Admitted, "admitted");
                ctx.AssertEqual(s_frames, framesBefore, "the local request sent no frame (no network round trip)");
                ctx.AssertEqual(admitted.Final.Connection.Peer, Peers.Local, "the answer names the answering owner's connection (this one)");
                ctx.AssertEqual(admitted.Final.OwnerSeen, Peers.Local, "the answering owner is this machine");
                ctx.AssertEqual(from.Peer, Peers.Local, "the gate saw this client's server-stamped identity");
                ctx.AssertEqual(applied.Hits.Count, hitsBefore + 1, "the hit is applied once");
                ctx.AssertEqual(early, 1, "the hit entered the early damage rules once");
                ctx.AssertEqual(final, 1, "the hit entered the final damage rules once");
                if (applied.Hits.Count == hitsBefore + 1)
                {
                    var h = applied.Hits[applied.Hits.Count - 1];
                    ctx.AssertEqual(h.Attacker, (Character)player, "the native attacker is preserved");
                    ctx.AssertApprox(hp - v.GetHealth(), h.Damage, 0.001f, "HP before minus after is the applied damage");
                    var row = One(ctx, Rows(v), r => r.PlayerId == PlayerC, "the third player's row");
                    if (row is Contribution c)
                    {
                        ctx.AssertEqual(c.Damage, hp - v.GetHealth(), "the row is the HP removed");
                        ctx.AssertEqual(c.SourceKey, KeyOf(tag.Source), "the row's source key");
                        ctx.AssertEqual(c.Marker, "on-behalf", "the row's marker");
                        ctx.AssertEqual(c.Count, 1, "the row's count");
                        ctx.AssertEqual(c.Contributor, Peers.KeyOf(player), "the row keeps the native attacker's key");
                    }
                }
                ctx.Assert(Flagged(v, player), "the native attacker entered the game's attacker flags (Character.cs:2296-2305)");
                yield return ctx.WaitRealtime(6f);
                ctx.AssertEqual(admitted.Answers.Count, 1, "exactly one final answer");
                ctx.AssertEqual(otherCalls, 0, "a gate under another plugin's GUID never saw a request");

                var withMark = Hit();
                withMark.m_statusEffectHash = mark.NameHash();
                var markRefused = Request(v, withMark, tag);
                yield return Waits.Until(ctx, () => markRefused.Answers.Count > 0, 6f, "an answer for the refused status hash");
                ctx.AssertEqual(markRefused.Final.Reason, "fixture status refused", "the gate refused the fixture status hash");
                ctx.Assert(!Has(v, mark.NameHash()), "the refused hit applied no effect");
                refuseMark = false;
                var markAdmitted = Request(v, withMark, tag);
                yield return Waits.Until(ctx, () => markAdmitted.Answers.Count > 0, 6f, "an answer for the admitted status hash");
                ctx.AssertEqual(markAdmitted.Final.Kind, OwnerAnswerKind.Admitted, "the gate admitted the fixture status hash");
                ctx.Assert(Has(v, mark.NameHash()), "only the admitted hit applied the effect (Character.cs:2368-2384)");

                yield return ctx.WaitRealtime(1.2f);
                var ten = Enumerable.Range(0, 10).Select(_ => Request(v, Hit(), tag)).ToList();
                yield return Waits.Until(ctx, () => ten.All(t => t.Answers.Count > 0), 8f, "ten answers");
                ctx.AssertEqual(ten.Count(t => t.Final.Kind == OwnerAnswerKind.RateLimited), 2, "two of ten simultaneous requests are RateLimited");
                ctx.AssertEqual(ten.Count(t => t.Final.Kind == OwnerAnswerKind.Admitted), 8, "eight are admitted");

                var id = v.GetZDOID();
                float stored = Zdo(v).GetFloat(ZDOVars.s_health);
                var stale = Hit();
                yield return ctx.TeleportTo(ctx.HomePosition + new Vector3(600f, 0f, 0f));
                yield return Waits.Until(ctx, () => !v, 30f, "the creature's instance unloads");
                var unloaded = Request(v, stale, tag);
                yield return Waits.Until(ctx, () => unloaded.Answers.Count > 0, 8f, "an answer for the unloaded creature");
                ctx.Assert(unloaded.Final.Kind != OwnerAnswerKind.Admitted, $"an unloaded creature is not hit ({unloaded.Final.Kind})");
                yield return ctx.TeleportHome();
                ZNetView back = null;
                yield return Waits.Until(ctx, () => ZDOMan.instance.GetZDO(id) is ZDO z && (back = ZNetScene.instance.FindInstance(z)) != null, 30f, "the creature loads again");
                if (back) ctx.AssertEqual(back.GetZDO().GetFloat(ZDOVars.s_health), stored, "the unloaded creature took no damage");
                ctx.AssertEqual(otherCalls, 0, "the other plugin's gate never saw a request");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static readonly Dictionary<Character, short> s_weakSpots = new Dictionary<Character, short>();

        private static void SeeWeakSpot(Character __instance, HitData hit)
        {
            if (s_weakSpots.ContainsKey(__instance) && hit != null) s_weakSpots[__instance] = hit.m_weakSpot;
        }

        private static (string Prefab, short Index) WeakSpotPrefab()
        {
            foreach (var go in ZNetScene.instance.m_prefabs.Where(p => p).OrderBy(p => p.name, StringComparer.Ordinal))
            {
                var c = go.GetComponent<Character>();
                if (!c || c is Player || c.IsBoss()) continue;
                var spots = go.GetComponentsInChildren<WeakSpot>(true);
                for (short i = 0; i < spots.Length; i++)
                    if (spots[i].m_damageModifiers.m_blunt != c.m_damageModifiers.m_blunt) return (go.name, i);
            }
            return (null, -1);
        }

        private static IEnumerator RequestFromServer(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                var harmony = Probes(scope, "request-from-server");
                harmony.Patch(GameMethod(typeof(Character), "RPC_Damage"), prefix: Method(nameof(SeeWeakSpot)));
                scope.Undo("weak spot watch", () => s_weakSpots.Clear());
                var (weakPrefab, weakIndex) = WeakSpotPrefab();
                if (weakPrefab == null) { ctx.Fail("no non-boss creature with a weak spot that changes blunt damage"); yield break; }
                Character v = null, twin = null, weak = null, weakTwin = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                yield return Spawn(ctx, Boar, 120f, c => twin = c);
                yield return Spawn(ctx, weakPrefab, 200f, c => weak = c, 9f);
                yield return Spawn(ctx, weakPrefab, 280f, c => weakTwin = c, 9f);
                if (ctx.Failed) yield break;
                foreach (var each in new[] { v, twin, weak, weakTwin }) SetHp(ctx, each, 1000f, 1000f);
                var applied = scope.Add("damage log", new Applied(v));
                int otherCalls = 0;
                scope.Add("other plugin's gate", Health.AcceptCredit(new Source(PeerGuid, "gate"), request => { otherCalls++; return null; }));
                var key = Peers.KeyOf(v);

                float hp = v.GetHealth();
                ServerReply reply = null;
                yield return Ask(ctx, Args("server-hit", key.User, key.Id, PlayerC, -1, "none"), r => reply = r);
                if (reply == null) yield break;
                yield return Poll(ctx, new[] { "answers", "none" }, r => r.Values.TryGetValue("n", out var n) && n != "0", 8f, r => reply = r);
                ctx.AssertEqual(reply?.Text("kind0"), OwnerAnswerKind.Refused.ToString(), "no gate of the requester's GUID: refused");
                ctx.AssertEqual(reply?.Text("reason0"), "No credit gate", "no gate of the requester's GUID: reason");
                ctx.AssertEqual(v.GetHealth(), hp, "no gate: no damage");

                PeerIdentity from = default;
                scope.Add("gate", Health.AcceptCredit(Src("gate"), request => { from = request.Request.From; return null; }));
                yield return ctx.WaitFrames(1);
                float twinBefore = twin.GetHealth();
                Health.TryHit(twin, Plain(twin, Blunt(20f)));
                float expected = twinBefore - twin.GetHealth();
                hp = v.GetHealth();
                yield return Ask(ctx, Args("server-hit", key.User, key.Id, PlayerC, -1, "admit"), r => reply = r);
                yield return Waits.Until(ctx, () => applied.Hits.Count > 0, 8f, "the requested hit lands on the owner");
                yield return ctx.WaitRealtime(6f);
                yield return Ask(ctx, new[] { "answers", "admit" }, r => reply = r);
                ctx.AssertEqual(reply?.Text("n"), "1", "exactly one final answer reaches the server-side requester");
                ctx.AssertEqual(reply?.Text("kind0"), OwnerAnswerKind.Admitted.ToString(), "admitted");
                ctx.AssertEqual(reply?.Text("connection0"), "true", "the answer names this client's connection, as the server sees it");
                ctx.AssertEqual(applied.Hits.Count, 1, "the damage is applied once on the owner");
                ctx.AssertEqual(hp - v.GetHealth(), expected, $"exact HP: {R(hp)} before, {R(v.GetHealth())} after, the loss of the same hit submitted on the owner");
                var row = One(ctx, Rows(v), r => r.PlayerId == PlayerC, "the requested player's row");
                if (row is Contribution c) ctx.AssertEqual(c.Damage, expected, "the row credits the requested player with the HP removed");
                var server = ZNet.instance.GetServerPeer();
                ctx.AssertEqual(from.Peer, server != null ? server.m_uid : 0L, "a client owner identifies the requester by the server-stamped From");
                ctx.AssertEqual(from.Backend, PeerBackend.Other, "a server-originated request has backend Other");
                ctx.AssertEqual(from.PlatformUser, "", "a server-originated request has no platform user");

                s_weakSpots[weak] = -2;
                s_weakSpots[weakTwin] = -2;
                var ownSpot = weakTwin.GetComponentsInChildren<WeakSpot>(true)[weakIndex];
                float wBefore = weakTwin.GetHealth();
                var local = Plain(weakTwin, Blunt(20f));
                local.m_hitCollider = ownSpot.GetComponent<Collider>();
                Hits.Land(weakTwin, local);
                float weakExpected = wBefore - weakTwin.GetHealth();
                ctx.AssertEqual(s_weakSpots[weakTwin], weakIndex, "control: the owner's own hit lands on the weak spot");
                var weakKey = Peers.KeyOf(weak);
                float weakHp = weak.GetHealth();
                yield return Ask(ctx, Args("server-hit", weakKey.User, weakKey.Id, PlayerC, weakIndex, "weak"), r => reply = r);
                yield return Waits.Until(ctx, () => s_weakSpots[weak] != -2, 8f, "the requested weak-spot hit lands");
                ctx.AssertEqual(s_weakSpots[weak], weakIndex, "the requested hit lands on the same weak spot");
                ctx.AssertEqual(weakHp - weak.GetHealth(), weakExpected, "and removes what the owner's own weak-spot hit removed");
                ctx.AssertEqual(otherCalls, 0, "a gate under another plugin's GUID never saw the requests");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator VanillaServer(TestContext ctx)
        {
            bool free = false;
            yield return VolundFreeServer.Require(ctx, "volund.credit.vanilla-server", f => free = f);
            if (!free) yield break;
            if (!Ready(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ClearRagdolls(scope, Ragdolls());
                long server = ZNet.instance.GetServerPeer()?.m_uid ?? 0;
                yield return Waits.Never(ctx, () => Peers.Ready.Contains(server), 5f, "the server connection never advertises Volund");

                Character v = null, kept = null;
                yield return Spawn(ctx, Boar, 60f, c => v = c);
                yield return Spawn(ctx, Boar, 120f, c => kept = c);
                if (ctx.Failed) yield break;
                SetHp(ctx, v, 1000f, 1000f);
                SetHp(ctx, kept, 1000f, 1000f);

                var asked = Request(v, Plain(v, Blunt(5f)), new CreditTag(PlayerC, Src("vanilla")));
                yield return Waits.Until(ctx, () => asked.Answers.Count > 0, 8f, "RequestHit answers");
                yield return ctx.WaitRealtime(6f);
                ctx.AssertEqual(asked.Answers.Count, 1, "RequestHit returns one answer");
                ctx.AssertEqual(asked.Final.Kind, OwnerAnswerKind.Unavailable, "the answer is Unavailable");

                var death = scope.Add("death watch", new DeathWatch(v));
                Submit(ctx, v, Plain(v, Blunt(1000000f)), new CreditTag(Player.m_localPlayer.GetPlayerID(), Src("vanilla")), "a credited kill");
                yield return Waits.Until(ctx, () => death.Died, 5f, "the kill happens");
                yield return ctx.WaitRealtime(3f);

                Submit(ctx, kept, Plain(kept, Blunt(5f)), new CreditTag(PlayerB, Src("vanilla")), "a hit that publishes a summary");
                ctx.Assert(Summary(kept) != null, "the creature has a live summary");
                string sent = Sha256(Summary(kept));
                ZDOID keptId = Zdo(kept)?.m_uid ?? ZDOID.None;
                string mark = Zdo(kept)?.GetString(SavedFixtureMark);
                ctx.Assert(!string.IsNullOrEmpty(mark), "the creature carries the harness's fixture mark: " + mark);
                ServerLink.Reply stored = null;
                float until = Time.realtimeSinceStartup + 10f;
                do
                {
                    yield return ctx.WaitRealtime(0.5f);
                    yield return StoredSummary(keptId, r => stored = r);
                } while ((stored == null || !stored.Ok || stored.Get("sha256") != sent) && Time.realtimeSinceStartup < until);
                ctx.Assert(stored != null && stored.Ok && stored.Get("present") == "true" && stored.Get("sha256") == sent,
                    "the Volund-free server (BepInEx and the bench harness only) stores the summary bytes the owner sent: " + stored);
                yield return ctx.WaitRealtime(3f);
                Run.ExpectDisconnect();
                ServerLink.Reply restart = null;
                yield return ServerLink.Query("restart", new string[0], r => restart = r);
                if (restart == null || !restart.Ok) { ctx.Fail("restart: " + (restart?.Error ?? "no reply")); yield break; }
                string lost = null;
                yield return AutoLoader.RejoinAfterLoss(e => lost = e, 180f);
                if (lost != null) { ctx.Fail("rejoin after the restart: " + lost); yield break; }
                Character reloaded = null;
                yield return Waits.Until(ctx, () => (reloaded = WithMark(mark).FirstOrDefault()) != null, 30f,
                    "the saved creature reloads (found by its fixture mark)");
                if (reloaded == null) yield break;
                ctx.AssertEqual(WithMark(mark).Count, 1, "exactly one creature carries the fixture mark");
                ZDOID reloadedId = Zdo(reloaded).m_uid;
                ctx.Log($"the fixture {mark} was {keptId} before the restart and is {reloadedId} after it");
                ServerLink.Reply same = null, stale = null;
                yield return ServerLink.Query("zdo", new[]
                {
                    reloadedId.UserID.ToString(CultureInfo.InvariantCulture), reloadedId.ID.ToString(CultureInfo.InvariantCulture), "fixture",
                }, r => same = r);
                yield return StoredSummary(reloadedId, r => stale = r);
                ctx.Assert(same != null && same.Ok && same.Get("fixture") == mark, "the server's object " + reloadedId + " carries the same fixture mark: " + same);
                ctx.Assert(stale != null && stale.Ok && stale.Get("present") == "true" && stale.Get("sha256") == sent,
                    "after the reload the server holds that fixture's saved summary bytes, as sent before the restart: " + stale);
                byte[] arrived = Summary(reloaded);
                ctx.Log("this client's copy on arrival: " + (arrived == null ? "none" : Sha256(arrived)));
                if (arrived != null) ctx.AssertEqual(Sha256(arrived), sent, "a copy this client still holds is the saved summary");
                if (ctx.Failed) yield break;
                yield return Advance(ctx, 61.0);
                yield return ctx.WaitRealtime(1f);
                ctx.AssertEqual(Rows(reloaded).Count, 0, "a Volund reader returns no contribution from the expired summary");
                ctx.Assert(Summary(reloaded) == null, "a Volund reader removes the expired bytes");
                var reloadedView = reloaded.GetComponent<ZNetView>();
                yield return Waits.Until(ctx, () => reloaded && reloadedView.IsValid() && reloadedView.IsOwner(), 10f, "this client owns the reloaded creature");
                if (ctx.Failed) yield break;
                ctx.Assert(Summary(reloaded) == null, "the owner holds no summary bytes before the probe");
                int probe = UnityEngine.Random.Range(1, int.MaxValue);
                Zdo(reloaded).Set(SnapshotProbe, probe);
                ZDOMan.instance.ForceSendZDO(reloadedId);
                ServerLink.Reply seen = null;
                float probeUntil = Time.realtimeSinceStartup + 10f;
                do
                {
                    yield return ctx.WaitRealtime(0.5f);
                    yield return ServerLink.Query("zdo_value", new[]
                    {
                        reloadedId.UserID.ToString(CultureInfo.InvariantCulture), reloadedId.ID.ToString(CultureInfo.InvariantCulture), "int", SnapshotProbe,
                    }, r => seen = r);
                } while ((seen == null || !seen.Ok || seen.Get("value") != probe.ToString(CultureInfo.InvariantCulture))
                    && Time.realtimeSinceStartup < probeUntil);
                ctx.Assert(seen != null && seen.Ok && seen.Get("value") == probe.ToString(CultureInfo.InvariantCulture),
                    "the server received a snapshot this owner sent after removing the bytes: " + seen);
                ctx.Assert(Summary(reloaded) == null, "the owner held no summary bytes until the server had that snapshot");
                ServerLink.Reply after = null;
                yield return StoredSummary(reloadedId, r => after = r);
                ctx.Log("the Volund-free server's summary after the omitting snapshot: " + after);
                ctx.Assert(after != null && after.Ok && after.Get("exists") == "true"
                        && (after.Get("present") == "false" || after.Get("sha256") == sent),
                    "after a snapshot omitting the key the server holds the stale summary or none");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private const string SavedFixtureMark = "bench.test.fixture";

        private const string SnapshotProbe = "volund.test.snapshot-probe";

        private static List<Character> WithMark(string mark) => UnityEngine.Object.FindObjectsByType<Character>(FindObjectsSortMode.None)
            .Where(c => c && !(c is Player) && Zdo(c)?.GetString(SavedFixtureMark) == mark).ToList();

        private static IEnumerator StoredSummary(ZDOID id, Action<ServerLink.Reply> got) =>
            ServerLink.Query("zdo_value", new[]
            {
                id.UserID.ToString(CultureInfo.InvariantCulture), id.ID.ToString(CultureInfo.InvariantCulture), "bytes", SummaryKey,
            }, got);

        private static string Sha256(byte[] data)
        {
            if (data == null) return null;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        private sealed class ReportLog : IDisposable
        {
            internal readonly List<(KillReport Report, double At, bool Known, long Player)> Reports =
                new List<(KillReport, double, bool, long)>();
            private readonly Action<KillReport> handler;
            internal ReportLog()
            {
                handler = r =>
                {
                    bool known = Peers.TryIdentify(r.ReportingConnection, out var who);
                    Reports.Add((r, Time.realtimeSinceStartupAsDouble, known, known ? who.ReportedPlayerId : 0));
                };
                Kills.Reported += handler;
            }
            public void Dispose()
            {
                Kills.Reported -= handler;
                if (ReferenceEquals(s_reports, this)) s_reports = null;
            }
        }

        private static readonly Dictionary<string, List<OwnerAnswer>> s_serverAnswers = new Dictionary<string, List<OwnerAnswer>>(StringComparer.Ordinal);
        private static readonly Dictionary<string, long> s_serverAsker = new Dictionary<string, long>(StringComparer.Ordinal);

        private static string Answer(long sender, string[] args, ServerAnswer answer)
        {
            string verb = args.Length > 0 ? args[0] : "";
            switch (verb)
            {
                case "listen":
                    if (args.Length != 1) break;
                    try
                    {
                        s_reports?.Dispose();
                        s_reports = new ReportLog();
                    }
                    catch (Exception e) { return "Kills.Reported unavailable: " + e.Message; }
                    answer.Put("id", ServerFixtures.Hold("credit report listener", s_reports));
                    return null;
                case "reports":
                {
                    if (s_reports == null) return "no report listener held";
                    var list = s_reports.Reports;
                    answer.Put("n", list.Count);
                    for (int i = 0; i < list.Count; i++)
                        answer.Put("id" + i, list[i].Report.KillId.ToString("N")).Put("t" + i, list[i].At);
                    return null;
                }
                case "report":
                {
                    if (args.Length != 2 || !Guid.TryParseExact(args[1], "N", out var kill)) break;
                    if (s_reports == null) return "no report listener held";
                    var matches = s_reports.Reports.Where(x => x.Report.KillId == kill).Select(x => x.Report).ToList();
                    answer.Put("found", matches.Count > 0).Put("count", matches.Count);
                    if (matches.Count == 0) return null;
                    var r = matches[0];
                    var connection = r.ReportingConnection;
                    bool reporter = connection.Peer == sender && Peers.TryIdentify(connection, out var who) && who.Peer == sender;
                    answer.Put("canon", Canon(r, r.LethalMarkerComplete)).Put("marker", r.Lethal.Marker ?? "")
                        .Put("complete", r.LethalMarkerComplete).Put("reporter", reporter);
                    return null;
                }
                case "receipt":
                {
                    if (args.Length != 2 || !Guid.TryParseExact(args[1], "N", out var kill)) break;
                    if (s_reports == null) return "no report listener held";
                    var matches = s_reports.Reports.Where(x => x.Report.KillId == kill).ToList();
                    answer.Put("found", matches.Count > 0).Put("count", matches.Count);
                    if (matches.Count == 0) return null;
                    answer.Put("known", matches[0].Known).Put("player", matches[0].Player).Put("at", matches[0].At);
                    return null;
                }
                case "who":
                {
                    if (args.Length != 1) break;
                    bool known = Peers.TryIdentify(sender, out var who) && who.Peer == sender;
                    answer.Put("known", known).Put("player", known ? who.ReportedPlayerId : 0L).Put("at", Time.realtimeSinceStartupAsDouble);
                    return null;
                }
                case "read":
                {
                    if (args.Length != 3 || !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long user)
                        || !uint.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint id)) break;
                    var key = new ObjectKey(user, id);
                    var rows = new List<Contribution>();
                    Health.ReadContributions(key, rows);
                    var zdo = ZDOMan.instance.GetZDO(new ZDOID(user, id));
                    answer.Put("exists", zdo != null)
                        .Put("rows", string.Join(";", rows.Select(x => $"{x.PlayerId}|{(int)x.Kind}|{R(x.Damage)}|{x.SummaryOnly}")))
                        .Put("summary", zdo?.GetByteArray(SummaryKey)?.Length ?? 0)
                        .Put("health", zdo != null ? R(zdo.GetFloat(ZDOVars.s_health, -1f)) : "")
                        .Put("owner", zdo?.GetOwner() ?? 0L);
                    return null;
                }
                case "near":
                {
                    if (args.Length != 5) break;
                    var at = new Vector3(float.Parse(args[2], CultureInfo.InvariantCulture), float.Parse(args[3], CultureInfo.InvariantCulture),
                        float.Parse(args[4], CultureInfo.InvariantCulture));
                    var all = new List<ZDO>();
                    int index = 0;
                    while (!ZDOMan.instance.GetAllZDOsWithPrefabIterative(args[1], all, ref index)) { }
                    var nearest = all.OrderBy(z => (z.GetPosition() - at).sqrMagnitude).FirstOrDefault();
                    bool found = nearest != null && (nearest.GetPosition() - at).magnitude < 3f;
                    answer.Put("found", found).Put("summary", found ? nearest.GetByteArray(SummaryKey)?.Length ?? 0 : 0);
                    return null;
                }
                case "channel":
                    if (args.Length != 1) break;
                    try { answer.Put("id", ServerFixtures.Hold("floor callback channel", Channels.Open(Src("floor-cb-channel"), 16, _ => { }))); }
                    catch (Exception e) { return "could not open the channel: " + e.Message; }
                    return null;
                case "server-hit":
                {
                    if (args.Length != 6 || !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long user)
                        || !uint.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint id)
                        || !long.TryParse(args[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long credited)
                        || !short.TryParse(args[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out short weak)) break;
                    var zdo = ZDOMan.instance.GetZDO(new ZDOID(user, id));
                    if (zdo == null) return $"no record {user}:{id} on the server";
                    var view = ZNetScene.instance.FindInstance(zdo);
                    var target = view ? view.GetComponent<Character>() : null;
                    if (!target) return $"the dedicated server holds no Character for {user}:{id}, and Health.RequestHit takes one";
                    var hit = Plain(target, Blunt(20f));
                    if (weak >= 0)
                    {
                        if (!view.IsValid() || view.IsOwner()) return "the weak-spot requester needs a valid remote-owned view";
                        var spots = target.GetComponentsInChildren<WeakSpot>(true);
                        if (weak >= spots.Length) return "no such weak spot on the server's instance";
                        hit.m_hitCollider = spots[weak].GetComponent<Collider>();
                        if (!hit.m_hitCollider) return "the requester's weak spot has no collider";
                    }
                    string label = args[5];
                    var answers = new List<OwnerAnswer>();
                    s_serverAnswers[label] = answers;
                    s_serverAsker[label] = sender;
                    Health.RequestHit(target, hit, new CreditTag(credited, Src("from-server")), answers.Add);
                    answer.Put("sent", true);
                    return null;
                }
                case "answers":
                {
                    if (args.Length != 2) break;
                    if (!s_serverAnswers.TryGetValue(args[1], out var answers)) return "no request labelled " + args[1];
                    answer.Put("n", answers.Count);
                    long asker = s_serverAsker[args[1]];
                    for (int i = 0; i < answers.Count; i++)
                        answer.Put("kind" + i, answers[i].Kind.ToString()).Put("reason" + i, answers[i].Reason ?? "")
                            .Put("connection" + i, answers[i].Connection.Peer == asker && Peers.TryIdentify(answers[i].Connection, out var who) && who.Peer == asker);
                    return null;
                }
            }
            return "usage: volund-credit listen | reports | report <kill> | receipt <kill> | who | read <user> <id> | near <prefab> <x> <y> <z> | channel | " +
                   "server-hit <user> <id> <player> <weak spot> <label> | answers <label>";
        }

        private const int FireCall = 0, SpiritCall = 1, PoisonCall = 2;
        private static ServerQuery s_splitServer;
        private static readonly List<(Character Victim, int Call, float Dose)> s_doses = new List<(Character, int, float)>();
        private static readonly FieldInfo FireLeft = AccessTools.Field(typeof(SE_Burning), "m_fireDamageLeft");
        private static int s_serverSplitCalls;
        private static readonly Dictionary<long, string> s_pairRoles = new Dictionary<long, string>();
        private static ZDOID s_pairTarget = ZDOID.None;
        private static long s_pairOwnerCalls = -1;

        private static void SeenFire(Character __instance, float damage) => s_doses.Add((__instance, FireCall, damage));
        private static void SeenSpirit(Character __instance, float damage) => s_doses.Add((__instance, SpiritCall, damage));
        private static void SeenPoison(Character __instance, float damage) => s_doses.Add((__instance, PoisonCall, damage));

        private static void WatchDoses(Scope scope)
        {
            var harmony = new Harmony(ScenarioPlugin.Guid + ".split-doses");
            scope.Undo("effect-call observers", () =>
            {
                harmony.UnpatchSelf();
                s_doses.Clear();
            });
            s_doses.Clear();
            var calls = new[] { ("AddFireDamage", nameof(SeenFire)), ("AddSpiritDamage", nameof(SeenSpirit)), ("AddPoisonDamage", nameof(SeenPoison)) };
            foreach (var (method, observer) in calls)
                harmony.Patch(AccessTools.DeclaredMethod(typeof(Character), method) ?? throw new MissingMethodException(nameof(Character), method),
                    prefix: new HarmonyMethod(typeof(CreditScenarios), observer));
        }

        private static float Dose(TestContext ctx, Character victim, int call, int since, string what)
        {
            var doses = s_doses.Skip(since).Where(d => d.Victim == victim && d.Call == call).Select(d => d.Dose).ToList();
            if (doses.Count == 1) return doses[0];
            ctx.Fail($"{what}: {doses.Count} calls since the hit");
            return float.NaN;
        }

        private static bool Close(float actual, float expected) => Math.Abs(actual - expected) <= 1e-5f * Math.Max(1f, Math.Abs(expected));

        private static float CreatureRate(Character c) =>
            ValheimGame.instance.GetDifficultyDamageScaleEnemy(c.transform.position) * ValheimGame.m_playerDamageRate;

        private sealed class SplitProbe
        {
            internal readonly List<DamageCause> Causes = new List<DamageCause>();
            internal readonly List<bool> Receipts = new List<bool>();
            internal int Debits;
            internal Func<DamageCause, float, float?> Pay;
        }

        private static SplitProbe Probe(Scope scope, Character victim, string name)
        {
            var probe = new SplitProbe();
            scope.Add("status-damage rule " + name, Health.Intercept(Src("split-" + name), DamageStage.BeforeStatusDamage, (cause, amount) =>
            {
                if (!ReferenceEquals(cause.Victim, victim)) return DamageChange.Keep;
                probe.Causes.Add(cause);
                float? to = probe.Pay?.Invoke(cause, amount);
                return to.HasValue ? DamageChange.Paid(to.Value, () => { probe.Debits++; return true; }, probe.Receipts.Add) : DamageChange.Keep;
            }));
            return probe;
        }

        private static List<(DamageCause Cause, float Amount)> FinalSeen(Scope scope, Character victim, string name)
        {
            var seen = new List<(DamageCause, float)>();
            scope.Add("final observer " + name, Health.Intercept(Src("split-final-" + name), DamageStage.Final, (cause, amount) =>
            {
                if (ReferenceEquals(cause.Victim, victim)) seen.Add((cause, amount));
                return DamageChange.Keep;
            }));
            return seen;
        }

        private static int TickRows(Character c) => Rows(c).Where(x => x.Kind == ContributionKind.StatusTick).Sum(x => x.Count);

        private static IEnumerator AskSplit(TestContext ctx, Action<ServerReply> got, params string[] args) => s_splitServer.Ask(ctx, args, got, 15f);

        private static IEnumerator SplitFull(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                if (player.GetBodyArmor() > 0f || !Normal(player.GetDamageModifiers().m_fire))
                {
                    ctx.Fail($"the fixture needs an unarmoured player with a Normal fire modifier (armour {R(player.GetBodyArmor())})");
                    yield break;
                }
                Character boar = null;
                yield return Spawn(ctx, Boar, 60f, x => boar = x);
                if (ctx.Failed) yield break;
                string serverRule = null;
                if (ServerLink.Connected)
                {
                    ServerReply held = null;
                    yield return AskSplit(ctx, r => held = r, "rule");
                    if (ctx.Failed) yield break;
                    serverRule = held.Text("id");
                }
                float rate = ValheimGame.m_localDamgeTakenRate;
                scope.Undo("the damage-taken rate", () => ValheimGame.m_localDamgeTakenRate = rate);
                ValheimGame.m_localDamgeTakenRate = 0.5f;
                WatchDoses(scope);
                var damage = new HitData.DamageTypes { m_fire = 40f, m_slash = 10f };
                void Restore()
                {
                    player.GetSEMan().RemoveStatusEffect(SEMan.s_statusEffectBurning, quiet: true);
                    player.SetHealth(player.GetMaxHealth());
                }

                Restore();
                int mark = s_doses.Count;
                Hits.Land(player, Hits.Melee(boar, player, damage));
                float control = Dose(ctx, player, FireCall, mark, "control: the game's fire call");
                Restore();
                if (ctx.Failed || !(control > 0)) { ctx.Fail($"the control hit passed no fire ({R(control)})"); yield break; }

                var probe = Probe(scope, player, "full");
                probe.Pay = (_, _) => 0f;
                var finals = FinalSeen(scope, player, "full");
                int ticks = TickRows(player);
                mark = s_doses.Count;
                float before = player.GetHealth();
                Hits.Land(player, Hits.Melee(boar, player, damage));
                float after = player.GetHealth();
                ctx.AssertEqual(probe.Causes.Count, 1, "the stage rule ran once, on the owner");
                ctx.AssertEqual(finals.Count, 1, "Final saw the hit's physical part once");
                if (ctx.Failed) yield break;
                var cause = probe.Causes[0];
                var final = finals[0].Cause;
                ctx.AssertEqual(cause.HitId, final.HitId, "the stage's HitId is Final's");
                ctx.AssertEqual(cause.Kind, final.Kind, "the stage's kind is Final's");
                ctx.Assert(ReferenceEquals(cause.Attacker, final.Attacker) && ReferenceEquals(cause.Attacker, boar), "the stage's attacker is Final's, the creature");
                ctx.Assert(Close(cause.Split.Fire, control * 0.5f), $"Split.Fire is the control times the rate ({R(cause.Split.Fire)} vs {R(control)} x 0.5)");
                ctx.AssertEqual(cause.Split.Spirit, 0f, "no spirit part");
                ctx.AssertEqual(cause.Split.Poison, 0f, "no poison part");
                ctx.AssertEqual(cause.Split.PoisonRemaining, 0f, "no running poison");
                ctx.AssertEqual(probe.Debits, 1, "the debit was called once");
                ctx.AssertEqual(Dose(ctx, player, FireCall, mark, "the paid fire call"), 0f, "the game's fire call receives 0");
                ctx.AssertApprox(before - after, finals[0].Amount, 0.001f, "the HP loss is the physical Final amount");
                yield return Waits.Never(ctx, () => Has(player, SEMan.s_statusEffectBurning), 6f, "no burning after the paid hit");
                ctx.AssertEqual(TickRows(player), ticks, "no StatusTick row");
                ctx.AssertEqual(string.Join(",", probe.Receipts), "True", "settled(true) fired once");

                probe.Pay = null;
                Restore();
                mark = s_doses.Count;
                Hits.Land(player, Hits.Melee(boar, player, damage));
                ctx.AssertEqual(Dose(ctx, player, FireCall, mark, "the kept fire call"), control, "with Keep the game's fire call receives the control amount");
                Restore();

                if (serverRule != null)
                {
                    ServerReply calls = null;
                    yield return AskSplit(ctx, r => calls = r, "calls");
                    if (calls != null) ctx.AssertEqual(calls.Long("calls"), 0L, "a stage rule registered on the dedicated server is never called");
                    yield return ServerFixtures.Release(ctx, serverRule);
                }
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator SplitPart(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            long a = player.GetPlayerID();
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                string prefab = FindPrefab(c => Normal(c.m_damageModifiers.m_fire) && Normal(c.m_damageModifiers.m_spirit) && Normal(c.m_damageModifiers.m_poison),
                    Boar, "Deer", "Neck");
                if (prefab == null || ValheimGame.m_worldLevel > 0)
                {
                    ctx.Fail($"no creature with Normal fire, spirit and poison modifiers at world level 0 (level {ValheimGame.m_worldLevel})");
                    yield break;
                }
                if (FireLeft == null) { ctx.Fail("SE_Burning.m_fireDamageLeft is missing"); yield break; }
                Character control = null, v = null, mixedControl = null, mixed = null;
                yield return Spawn(ctx, prefab, 60f, x => control = x);
                yield return Spawn(ctx, prefab, 120f, x => v = x);
                yield return Spawn(ctx, prefab, 180f, x => mixedControl = x);
                yield return Spawn(ctx, prefab, 240f, x => mixed = x);
                if (ctx.Failed) yield break;
                foreach (var c in new[] { control, v, mixedControl, mixed }) SetHp(ctx, c, 100000f, 100000f);
                WatchDoses(scope);
                var fire = new HitData.DamageTypes { m_fire = 100f };

                int mark = s_doses.Count;
                Hits.Land(control, Hits.Melee(player, control, fire));
                float controlFire = Dose(ctx, control, FireCall, mark, "control: the game's fire call");
                if (ctx.Failed) yield break;

                var probe = Probe(scope, v, "part");
                probe.Pay = (_, amount) => amount * 0.25f;
                var finals = FinalSeen(scope, v, "part");
                float rate = CreatureRate(v);
                mark = s_doses.Count;
                Hits.Land(v, Hits.Melee(player, v, fire));
                float dose = Dose(ctx, v, FireCall, mark, "the paid fire call");
                ctx.Assert(Close(dose, controlFire * 0.25f), $"the game's fire call receives a quarter of the control ({R(dose)} vs {R(controlFire)})");
                var burn = v.GetSEMan().GetStatusEffect(SEMan.s_statusEffectBurning) as SE_Burning;
                if (burn == null) { ctx.Fail("the paid dose started no burning"); yield break; }
                ctx.Assert(Close((float)FireLeft.GetValue(burn), dose), "burning starts with the paid amount left");
                float firstTick = dose / (int)(burn.m_ttl / burn.m_damageInterval) * rate;
                yield return Waits.Until(ctx, () => finals.Any(f => f.Cause.IsStatusTick), 5f, "the first burn tick reaches Final");
                if (ctx.Failed) yield break;
                float tick = finals.First(f => f.Cause.IsStatusTick).Amount;
                ctx.Assert(Close(tick, firstTick), $"the first tick's Final amount is the dose per tick times the rate at the hit ({R(tick)} vs {R(firstTick)})");
                yield return Waits.Until(ctx, () => Ticks(v, a) >= 1, 5f, "burn ticks credit the player");
                yield return Waits.Until(ctx, () => !Has(v, SEMan.s_statusEffectBurning), 30f, "the burn ends");
                ctx.AssertEqual(probe.Causes.Count, 1, "the stage ran once through every tick");
                ctx.AssertEqual(string.Join(",", probe.Receipts), "True", "settled(true) fired once");

                var mixedHit = new HitData.DamageTypes { m_fire = 30f, m_spirit = 10f, m_poison = 20f };
                mark = s_doses.Count;
                Hits.Land(mixedControl, Hits.Melee(player, mixedControl, mixedHit));
                var controls = new[] { FireCall, SpiritCall, PoisonCall }.Select(call => Dose(ctx, mixedControl, call, mark, "control: mixed call " + call)).ToArray();
                var half = Probe(scope, mixed, "half");
                half.Pay = (_, amount) => amount / 2f;
                mark = s_doses.Count;
                Hits.Land(mixed, Hits.Melee(player, mixed, mixedHit));
                foreach (int call in new[] { FireCall, SpiritCall, PoisonCall })
                {
                    float got = Dose(ctx, mixed, call, mark, "mixed call " + call);
                    ctx.Assert(Close(got, controls[call] / 2f), $"mixed call {call} receives half its control ({R(got)} vs {R(controls[call])})");
                }
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator SplitPoison(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            var player = Player.m_localPlayer;
            long a = player.GetPlayerID();
            int poison = SEMan.s_statusEffectPoison;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                Character v = null;
                yield return Spawn(ctx, Boar, 60f, x => v = x);
                if (ctx.Failed) yield break;
                if (!Normal(v.m_damageModifiers.m_poison) || ValheimGame.m_worldLevel > 0)
                {
                    ctx.Fail($"the fixture needs a Normal poison modifier and world level 0 (found {v.m_damageModifiers.m_poison}, level {ValheimGame.m_worldLevel})");
                    yield break;
                }
                SetHp(ctx, v, 100000f, 100000f);
                WatchDoses(scope);
                var applied = scope.Add("damage log", new Applied(v));
                var probe = Probe(scope, v, "poison");
                var tagB = new CreditTag(PlayerB, Src("split-poison"));
                var dose80 = new HitData.DamageTypes { m_poison = 80f };
                SE_Poison Effect() => v.GetSEMan().GetStatusEffect(poison) as SE_Poison;
                float Left() => Effect() is SE_Poison running ? (float)PoisonLeft.GetValue(running) : float.NaN;

                Hits.Land(v, Hits.Melee(player, v, new HitData.DamageTypes { m_poison = 60f }));
                yield return Waits.Until(ctx, () => Ticks(v, a) >= 1, 5f, "A's poison ticks credit A");
                if (ctx.Failed) yield break;

                probe.Pay = (cause, _) => cause.Split.PoisonRemaining * 0.5f;
                float left = Left();
                float rate = CreatureRate(v);
                int calls = probe.Causes.Count;
                Submit(ctx, v, Plain(v, dose80), tagB, "B's poison 80 lowered below the remainder");
                ctx.AssertEqual(probe.Causes.Count, calls + 1, "the stage ran for B's hit");
                if (ctx.Failed) yield break;
                ctx.Assert(Close(probe.Causes.Last().Split.PoisonRemaining, Math.Max(0f, left) * rate),
                    $"PoisonRemaining is m_damageLeft times the rate read before the hit ({R(probe.Causes.Last().Split.PoisonRemaining)} vs {R(left)} x {R(rate)})");
                ctx.AssertEqual(Left(), left, "B's lowered dose does not reset m_damageLeft");
                int aTicks = Ticks(v, a);
                yield return NextTick(ctx, applied, 5f, "the next poison tick");
                ctx.AssertEqual(Ticks(v, a), aTicks + 1, "after B's lowered dose the ticks keep crediting A");
                ctx.AssertEqual(Ticks(v, PlayerB), 0, "B has no tick");

                probe.Pay = (_, _) => 0f;
                left = Left();
                Submit(ctx, v, Plain(v, dose80), tagB, "B's poison 80 paid to 0");
                ctx.AssertEqual(Left(), left, "Paid(0) leaves A's poison");
                aTicks = Ticks(v, a);
                yield return NextTick(ctx, applied, 5f, "a poison tick after Paid(0)");
                ctx.AssertEqual(Ticks(v, a), aTicks + 1, "after Paid(0) the ticks keep crediting A");
                ctx.AssertEqual(Ticks(v, PlayerB), 0, "B still has no tick");

                probe.Pay = (cause, amount) => Math.Min(amount, cause.Split.PoisonRemaining * 1.05f);
                int mark = s_doses.Count;
                Submit(ctx, v, Plain(v, dose80), tagB, "B's poison 80 paid to just above the remainder");
                float dose = Dose(ctx, v, PoisonCall, mark, "B's accepted poison call");
                ctx.AssertEqual(Left(), dose, "the accepted dose is the new m_damageLeft");
                yield return Waits.Until(ctx, () => Ticks(v, PlayerB) >= 1, 5f, "after the accepted dose the ticks credit B");
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static IEnumerator PairSplit(TestContext ctx)
        {
            if (!Ready(ctx)) yield break;
            if (!ServerLink.Connected) { ctx.Fail("needs two clients on the dedicated server"); yield break; }
            var player = Player.m_localPlayer;
            using (var scope = Scope.Open(ctx))
            {
                var problems = LogCapture.VolundProblems(scope);
                ServerReply reply = null;
                yield return AskSplit(ctx, r => reply = r, "pair-join");
                if (ctx.Failed) yield break;
                int calls = 0;
                if (reply.Text("role") == "B")
                {
                    Character mine = null;
                    yield return Spawn(ctx, Boar, 60f, x => mine = x);
                    if (ctx.Failed) yield break;
                    SetHp(ctx, mine, 100000f, 100000f);
                    scope.Add("B's status-damage rule", Health.Intercept(Src("split-pair-b"), DamageStage.BeforeStatusDamage, (cause, _) =>
                    {
                        if (ReferenceEquals(cause.Victim, mine)) calls++;
                        return DamageChange.Keep;
                    }));
                    var id = mine.GetZDOID();
                    yield return AskSplit(ctx, r => reply = r, "pair-target", id.UserID.ToString(CultureInfo.InvariantCulture), id.ID.ToString(CultureInfo.InvariantCulture));
                    yield return Waits.Until(ctx, () => calls >= 1, 120f, "B's stage rule runs for A's hit");
                    yield return ctx.WaitRealtime(1f);
                    ctx.AssertEqual(calls, 1, "B's stage rule ran once");
                    yield return AskSplit(ctx, r => reply = r, "pair-done", calls.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    scope.Add("A's status-damage rule", Health.Intercept(Src("split-pair-a"), DamageStage.BeforeStatusDamage, (_, _) =>
                    {
                        calls++;
                        return DamageChange.Keep;
                    }));
                    var target = ZDOID.None;
                    float end = Time.realtimeSinceStartup + 120f;
                    while (target == ZDOID.None && Time.realtimeSinceStartup < end)
                    {
                        yield return AskSplit(ctx, r => reply = r, "pair-target");
                        if (ctx.Failed) yield break;
                        if (reply.Bool("found") == true) target = new ZDOID(reply.Long("user") ?? 0, (uint)(reply.Long("id") ?? 0));
                        else yield return ctx.WaitRealtime(0.5f);
                    }
                    Character victim = null;
                    yield return Waits.Until(ctx, () => (victim = ZNetScene.instance.FindInstance(target)?.GetComponent<Character>()) != null, 30f, "B's creature loads on A");
                    if (ctx.Failed) yield break;
                    ctx.Assert(!victim.GetComponent<ZNetView>().IsOwner(), "B owns the creature");
                    Hits.Land(victim, Hits.Melee(player, victim, new HitData.DamageTypes { m_fire = 40f }));
                    long ownerCalls = -1;
                    end = Time.realtimeSinceStartup + 120f;
                    while (ownerCalls < 0 && Time.realtimeSinceStartup < end)
                    {
                        yield return AskSplit(ctx, r => reply = r, "pair-result");
                        if (ctx.Failed) yield break;
                        ownerCalls = reply.Long("calls") ?? -1;
                        if (ownerCalls < 0) yield return ctx.WaitRealtime(0.5f);
                    }
                    ctx.AssertEqual(ownerCalls, 1L, "only B's stage rule ran");
                    ctx.AssertEqual(calls, 0, "A's stage rule never ran");
                }
                ctx.AssertEqual(problems.Lines.Count, 0, "no Volund warning or error: " + string.Join(" / ", problems.Lines));
            }
        }

        private static string SplitAnswer(long sender, string[] args, ServerAnswer answer)
        {
            switch (args.Length > 0 ? args[0] : "")
            {
                case "rule" when args.Length == 1:
                    s_serverSplitCalls = 0;
                    answer.Put("id", ServerFixtures.Hold("server status-damage rule", Health.Intercept(Src("split-server"), DamageStage.BeforeStatusDamage, (_, _) =>
                    {
                        s_serverSplitCalls++;
                        return DamageChange.Keep;
                    })));
                    return null;
                case "calls" when args.Length == 1:
                    answer.Put("calls", s_serverSplitCalls);
                    return null;
                case "pair-join" when args.Length == 1:
                    if (!s_pairRoles.ContainsKey(sender) && s_pairRoles.Count >= 2)
                    {
                        s_pairRoles.Clear();
                        s_pairTarget = ZDOID.None;
                        s_pairOwnerCalls = -1;
                    }
                    if (!s_pairRoles.ContainsKey(sender)) s_pairRoles[sender] = s_pairRoles.ContainsValue("B") ? "A" : "B";
                    answer.Put("role", s_pairRoles[sender]);
                    return null;
                case "pair-target" when args.Length == 3:
                    if (!long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long user) ||
                        !uint.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint id)) break;
                    s_pairTarget = new ZDOID(user, id);
                    return null;
                case "pair-target" when args.Length == 1:
                    answer.Put("found", s_pairTarget != ZDOID.None).Put("user", s_pairTarget.UserID).Put("id", (long)s_pairTarget.ID);
                    return null;
                case "pair-done" when args.Length == 2:
                    if (!long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long calls)) break;
                    s_pairOwnerCalls = calls;
                    return null;
                case "pair-result" when args.Length == 1:
                    answer.Put("calls", s_pairOwnerCalls);
                    return null;
            }
            return "unknown status-damage query: " + string.Join(" ", args);
        }
    }

    internal static class CreditScenarioExtensions
    {
        internal static T Also<T>(this T value, Action<T> change)
        {
            change(value);
            return value;
        }
    }
}
