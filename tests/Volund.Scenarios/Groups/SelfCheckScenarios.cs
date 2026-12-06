using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Bench.Harness;
using UnityEngine;
using Volund.Scenarios.Framework;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.SelfCheckScenarios))]

namespace Volund.Scenarios.Groups
{
    public sealed class SelfCheckScenarios : ScenarioGroup
    {
        private const string AssetHolder = "body.location-asset-holder";
        private const string ServerRole = "dedicated server";

        private static ServerQuery s_report;

        private static ServerReading s_beforeJoin;
        private static float s_nextReading;
        private static int s_zoneSystemFrame = -1;
        private static bool s_joined;

        public override string Name => "selfcheck";

        public override void Register(Registrar r)
        {
            r.Scenario("volund.selfcheck.report", Report);
            r.Scenario("volund.selfcheck.creature-hit", CreatureHit);
            r.FixturePrefab(Creatures.Boar);
            r.ServerCheck("volund.server.selfcheck.report", ServerReport);
            s_report = r.Query("volund-selfcheck", AnswerReport);
            r.EveryFrame("dedicated server before its first client", WatchServerBeforeJoin);
        }

        private static IEnumerator Report(TestContext ctx)
        {
            string expected = HarnessMode.ClientOfServer ? "client" : "host";
            ctx.AssertEqual(Observe.Role, expected, "the game's own role for this process");

            SelfCheckReport report = null;
            string problem = null;
            float nextRead = 0f;
            yield return Waits.Until(ctx, () =>
            {
                if (Time.realtimeSinceStartup < nextRead) return false;
                nextRead = Time.realtimeSinceStartup + 0.5f;
                report = SelfCheckReport.Read(out problem);
                return report != null && report.Role == expected && report.Count("deferred") == 0;
            }, 30f, $"the self-check report names role {expected} with nothing deferred");
            if (report == null)
            {
                ctx.Fail(problem);
                yield break;
            }
            ctx.Log(report.SummaryLine ?? "(no summary line)");

            ctx.AssertEqual(report.Mode, "runtime", "a runtime report");
            ctx.AssertEqual(report.Role, expected, "the report's role");
            AssertNoFailedEntries(ctx, report);
            ctx.AssertEqual(report.Count("ok") + report.Count("awaitingScenario"), report.Count("entries"),
                "every entry is ok or awaiting a scenario");
            ctx.AssertEqual(Lookup(report.Services, ServiceNames.Health), "available", "the report lists health as available");
            ctx.AssertEqual(Api.GetState(ServiceNames.Health), ServiceState.Available, "Api.GetState(health)");
            AssertAssetHolder(ctx, report.Find(AssetHolder)?.Status, LogFile.LastContaining(AssetHolder + " resolved at"));

            string logRole = null, line = null;
            yield return Waits.Until(ctx, () => (logRole = SelfCheckReport.RoleInLog(out line)) == report.Role, 10f,
                $"the latest 'Volund self-check' line in {LogFile.RelativePath} names role {report.Role}");
            ctx.Log("log: " + (line ?? "(none)"));
        }

        private static IEnumerator CreatureHit(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                var player = ctx.Player;
                var view = player.GetComponent<ZNetView>();
                ctx.Assert(view != null && view.IsValid() && view.IsOwner(), "the test character is owned by this client");
                ctx.AssertEqual(Api.GetState(ServiceNames.Health), ServiceState.Available, "health is available before the hit");

                Character creature = null;
                yield return Creatures.Spawn(ctx, Creatures.Boar, Creatures.Beside(ctx), c => creature = c);
                if (creature == null) yield break;
                ctx.Assert(!(creature is Player), "the attacker is a creature");

                var problems = LogCapture.VolundProblems(scope);
                var damage = scope.Add("damage log on the test character", new DamageLog(player));
                float before = player.GetHealth();
                var amount = new HitData.DamageTypes { m_blunt = 5f };
                Hits.Land(player, Hits.Melee(creature, player, amount));

                yield return Waits.Until(ctx, () => damage.Count > 0, 5f, "the creature's hit is applied to the test character");
                if (damage.Count == 0) yield break;
                yield return Waits.Never(ctx, () => damage.Count > 1, 1f, "no second HP loss follows");

                var hit = damage.Entries[0];
                ctx.AssertEqual(damage.Count, 1, "one HP loss");
                ctx.Assert(ReferenceEquals(hit.Attacker, creature), "the HP loss is the creature's hit");
                ctx.Assert(hit.Damage > 0f, $"the hit removed HP ({hit.Damage})");
                ctx.AssertApprox(before - hit.HealthAfter, hit.Damage, 0.001f, "the HP lost equals the damage the game applied");

                var status = Api.GetStatus(ServiceNames.Health);
                ctx.AssertEqual(status.State, ServiceState.Available, "health is available after the hit");
                ctx.Assert(!status.Failures.Any(f => f.Outcome == "faulted"),
                    $"no health fault ({string.Join("; ", status.Failures.Select(f => f.ToString()))})");
                var lines = problems.Lines;
                ctx.Assert(lines.Count == 0, $"Volund logged no warning or error around the hit ({string.Join(" | ", lines)})");
                var report = SelfCheckReport.Read(out string problem);
                ctx.Assert(report != null, problem ?? "the self-check report is readable");
                if (report != null) ctx.AssertEqual(Lookup(report.Services, ServiceNames.Health), "available", "the report lists health as available");
            }
        }

        private static IEnumerator ServerReport(TestContext ctx)
        {
            ServerReply reply = null;
            yield return s_report.Ask(ctx, null, r => reply = r);
            if (reply == null) yield break;
            ctx.Log("server now: " + reply.Text("now.summaryLine"));
            if (reply.Bool("before.taken") != true)
            {
                ctx.Fail("no reading of the server's self-check before its first client joined (" + reply.Text("before.problem") + ")");
                yield break;
            }
            ctx.Log("server before the first client: " + reply.Text("before.summaryLine"));
            ctx.AssertEqual(reply.Text("before.gameRole"), ServerRole, "the game's own role for the server process");
            ctx.AssertEqual(reply.Text("before.role"), ServerRole, "the report's role");
            foreach (string count in new[] { "deferred", "missing", "changed", "error" })
                ctx.AssertEqual(reply.Long("before." + count), 0L, $"{count} entries");
            ctx.AssertEqual(reply.Text("before.oddNotApplicable"), "",
                "every not-applicable entry is an animator parameter with detail 'not-applicable (dedicated server)'");
            ctx.AssertEqual(reply.Text("before.notAvailable"), "", "every service is available");
            ctx.AssertEqual(reply.Text("before.logRole"), reply.Text("before.role"), "the log's role agrees with the report's");
            AssertAssetHolder(ctx, reply.Text("before.assetHolder"), NullIfEmpty(reply.Text("before.assetHolderLine")));
        }

        private sealed class ServerReading
        {
            public SelfCheckReport Report;
            public string Problem;
            public string GameRole;
            public string LogRole;
            public string AssetHolderLine;
        }

        private static ServerReading Read()
        {
            var report = SelfCheckReport.Read(out string problem);
            return new ServerReading
            {
                Report = report,
                Problem = problem,
                GameRole = Observe.Role,
                LogRole = SelfCheckReport.RoleInLog(out _),
                AssetHolderLine = LogFile.LastContaining(AssetHolder + " resolved at"),
            };
        }

        private static void WatchServerBeforeJoin()
        {
            if (s_joined || !Observe.IsDedicated) return;
            if (ZoneSystem.instance == null || ZNet.World == null) return;
            if (s_zoneSystemFrame < 0) s_zoneSystemFrame = Time.frameCount;
            if (Time.frameCount <= s_zoneSystemFrame) return;
            if (ZNet.instance.GetPeers().Count > 0)
            {
                s_joined = true;
                return;
            }
            if (Time.realtimeSinceStartup < s_nextReading) return;
            s_nextReading = Time.realtimeSinceStartup + 1f;
            s_beforeJoin = Read();
        }

        private static string AnswerReport(long sender, string[] args, ServerAnswer answer)
        {
            var now = Read();
            answer.Put("now.summaryLine", now.Report?.SummaryLine ?? now.Problem);
            var before = s_beforeJoin;
            answer.Put("before.taken", before?.Report != null);
            if (before?.Report == null)
            {
                answer.Put("before.problem", before?.Problem ?? (Observe.IsDedicated ? "no reading was taken" : "this is not a dedicated server"));
                return null;
            }
            var report = before.Report;
            answer.Put("before.summaryLine", report.SummaryLine ?? "");
            answer.Put("before.gameRole", before.GameRole ?? "");
            answer.Put("before.role", report.Role ?? "");
            answer.Put("before.logRole", before.LogRole ?? "");
            foreach (string count in new[] { "deferred", "missing", "changed", "error" })
                answer.Put("before." + count, report.Count(count));
            answer.Put("before.oddNotApplicable", string.Join("; ", report.Entries
                .Where(e => e.Status == "not-applicable" && (e.Kind != "animator-parameter" || e.Detail != "not-applicable (dedicated server)"))
                .Select(e => $"{e.Id} ({e.Kind}: {e.Detail})")));
            answer.Put("before.notAvailable", string.Join("; ", Api.Services.Select(s => (s, state: Lookup(report.Services, s)))
                .Where(x => x.state != "available").Select(x => $"{x.s} {x.state ?? "absent"}")));
            answer.Put("before.assetHolder", report.Find(AssetHolder)?.Status ?? "");
            answer.Put("before.assetHolderLine", before.AssetHolderLine ?? "");
            return null;
        }

        private static void AssertNoFailedEntries(TestContext ctx, SelfCheckReport report)
        {
            foreach (string count in new[] { "deferred", "missing", "changed", "error" })
                ctx.AssertEqual(report.Count(count), 0L, $"{count} entries");
        }

        private static void AssertAssetHolder(TestContext ctx, string status, string line)
        {
            ctx.AssertEqual(status, "ok", $"the {AssetHolder} entry");
            ctx.Assert(line != null, $"{LogFile.RelativePath} has the {AssetHolder} resolved-at line");
            if (line != null) ctx.Log("kept: " + line);
        }

        private static string Lookup(IReadOnlyDictionary<string, string> map, string key) => map.TryGetValue(key, out string v) ? v : null;

        private static string NullIfEmpty(string s) => string.IsNullOrEmpty(s) ? null : s;
    }
}
