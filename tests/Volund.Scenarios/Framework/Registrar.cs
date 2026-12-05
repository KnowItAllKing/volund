using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Bench.Harness;

namespace Volund.Scenarios.Framework
{
    public sealed class Registrar
    {
        private static readonly HashSet<string> ReservedQueries = new HashSet<string>(StringComparer.Ordinal)
        {
            "admin", "config", "count_prefab", "edit_settings_file", "fixture-scenery", "info", "log_issues", "mark",
            "quit_unsaved", "restart", "restore_settings_file", "send_queue", "settime", "settings-backup", "sleep_state", "wall-scenery",
            "world-keys", "zdo", "zdo_value",
        };

        private static readonly Regex ScenarioName = new Regex(@"^volund(\.[a-z0-9][a-z0-9-]*)+$", RegexOptions.CultureInvariant);
        private static readonly Regex QueryName = new Regex(@"^volund-[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant);
        private static readonly Regex GroupName = new Regex(@"^[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant);

        private readonly string owner;
        private readonly List<Action> committed = new List<Action>();
        private readonly HashSet<string> hooks = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> queries = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> groups = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> fixturePrefabs = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> s_declaredFixtures = new HashSet<string>(StringComparer.Ordinal);

        public static bool IsDeclaredFixture(string prefab) => prefab != null && s_declaredFixtures.Contains(prefab);

        private string group;
        private List<Action> staged;
        private HashSet<string> stagedHooks, stagedNames, stagedQueries, stagedFixturePrefabs;

        internal Registrar(string owner) => this.owner = owner;

        public string Owner => owner;

        public void Scenario(string name, Func<TestContext, IEnumerator> body, float timeoutSeconds = TestRegistry.DefaultTimeoutSeconds)
        {
            Name(name, server: false);
            Stage(() => TestRegistry.Register(name, ctx => Guarded(ctx, body), timeoutSeconds));
        }

        public void Explicit(string name, string missing, Func<TestContext, IEnumerator> body, float timeoutSeconds = TestRegistry.DefaultTimeoutSeconds)
        {
            if (string.IsNullOrWhiteSpace(missing)) throw new ArgumentException($"{name}: say what an explicit-only scenario needs that the harness does not offer");
            Name(name, server: name.StartsWith("volund.server.", StringComparison.Ordinal));
            Stage(() => TestRegistry.RegisterExplicit(name, ctx =>
            {
                ctx.Log("explicit only: needs " + missing);
                return Guarded(ctx, body);
            }, timeoutSeconds));
        }

        public void WithTestOutages(string name, Func<TestContext, IEnumerator> body, float timeoutSeconds = TestRegistry.DefaultTimeoutSeconds)
        {
            Func<TestContext, IEnumerator> needs = ctx => NeedsTestOutages(ctx, body);
            if (TestOutages.Enabled) Scenario(name, needs, timeoutSeconds);
            else Explicit(name, $"the game argument {TestOutages.Argument} (Volund.TestOutages; a flavour's test_args)", needs, timeoutSeconds);
        }

        private static IEnumerator NeedsTestOutages(TestContext ctx, Func<TestContext, IEnumerator> body)
        {
            if (!TestOutages.Enabled)
            {
                ctx.Fail($"this game was not started with {TestOutages.Argument}: Volund.TestOutages refuses every outage");
                yield break;
            }
            yield return body(ctx);
        }

        public void ServerCheck(string name, Func<TestContext, IEnumerator> body, float timeoutSeconds = TestRegistry.DefaultTimeoutSeconds)
        {
            Name(name, server: true);
            Stage(() => TestRegistry.RegisterServerCheck(name, ctx => Guarded(ctx, body), timeoutSeconds));
        }

        public void ServerAndHostCheck(string name, Func<TestContext, IEnumerator> body, float timeoutSeconds = TestRegistry.DefaultTimeoutSeconds)
        {
            Name(name, server: true);
            Stage(() => TestRegistry.Register(name, ctx => Guarded(ctx, body), timeoutSeconds));
        }

        public void HostOnly(string name, string reason)
        {
            Known(name);
            Stage(() => TestRegistry.MarkHostOnly(name, reason));
        }

        public void RestartsServer(string name)
        {
            Known(name);
            Stage(() => TestRegistry.MarkRestartsServer(name));
        }

        public ServerQuery Query(string name, ServerHandler handler)
        {
            RequireGroup();
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (name == null || !QueryName.IsMatch(name)) throw new ArgumentException($"server query '{name}': a name volund-<lower-case words>");
            if (ReservedQueries.Contains(name)) throw new ArgumentException($"server query '{name}' is the harness's own");
            if (queries.Contains(name) || !stagedQueries.Add(name)) throw new ArgumentException($"server query '{name}' is registered twice");
            var query = new ServerQuery(name, handler);
            Hook("serverCommands", () => Hooks.AddServerCommand(owner, name, query.Answer));
            return query;
        }

        public void EveryFrame(string what, Action tick)
        {
            if (tick == null) throw new ArgumentNullException(nameof(tick));
            Stage(() => Watchers.Add(what, tick));
        }

        public void RecoverStep(Func<List<string>, Action<string>, IEnumerator> step) => Hook("recoverSteps", () => Hooks.AddRecoverStep(owner, step));
        public void LateRecoverStep(Func<List<string>, Action<string>, IEnumerator> step) => Hook("lateRecoverSteps", () => Hooks.AddLateRecoverStep(owner, step));
        public void ResetWaitStep(Func<TestContext, IEnumerator> step) => Hook("resetWaitSteps", () => Hooks.AddResetWaitStep(owner, step));
        public void EarlyResetStep(Action<Player> step) => Hook("earlyResetSteps", () => Hooks.AddEarlyResetStep(owner, step));
        public void PlayerResetStep(Action<Player> step) => Hook("playerResetSteps", () => Hooks.AddPlayerResetStep(owner, step));
        public void NoticeDismissal(Action<TestContext> dismiss) => Hook("noticeDismissals", () => Hooks.AddNoticeDismissal(owner, dismiss));
        public void StateNote(Func<Player, string> note) => Hook("stateNotes", () => Hooks.AddStateNote(owner, note));
        public void RunStartStep(Func<IEnumerator> step) => Hook("runStartSteps", () => Hooks.AddRunStartStep(owner, step));
        public void SessionStartStep(Func<Action<string>, IEnumerator> step) => Hook("sessionStartSteps", () => Hooks.AddSessionStartStep(owner, step));
        public void FixturePrefab(string prefab)
        {
            RequireGroup();
            if (string.IsNullOrEmpty(prefab)) throw new ArgumentException("fixture prefab name is empty", nameof(prefab));
            stagedHooks.Add("fixturePrefabs");
            if (fixturePrefabs.Contains(prefab) || !stagedFixturePrefabs.Add(prefab)) return;
            Stage(() => Hooks.AddFixturePrefab(owner, prefab));
        }
        public void FixtureKeep(Func<ZDO, bool> keep) => Hook("fixtureKeep", () => Hooks.AddFixtureKeep(owner, keep));
        public void ServerStatus(Action<List<KeyValuePair<string, string>>> add) => Hook("serverStatus", () => Hooks.AddServerStatus(owner, add));
        public void ZdoQueryExtra(Action<ZDO, string[], List<KeyValuePair<string, string>>> add) => Hook("zdoQueryExtras", () => Hooks.AddZdoQueryExtra(owner, add));
        public void RestartCheck(Func<long, string[], string> check) => Hook("restartChecks", () => Hooks.AddRestartCheck(owner, check));
        public void RestartAborted(Action undo) => Hook("restartAborted", () => Hooks.AddRestartAborted(owner, undo));
        public void ServerSettingsEdit(string command, string section, string key, float seconds) =>
            Hook("serverSettingsEdits", () => Hooks.AddServerSettingsEdit(owner, command, section, key, seconds));

        public void WorldCheck(string prefix, Func<TestContext, IEnumerator> check)
        {
            if (prefix == null || !prefix.StartsWith("volund.", StringComparison.Ordinal)) throw new ArgumentException($"world check prefix '{prefix}' must start with volund.");
            Hook("worldChecks", () => Hooks.AddWorldCheck(owner, prefix, check));
        }

        public void SkipPlanDescriber(Func<double, double, string> describe)
        {
            RequireGroup();
            if (hooks.Contains("skipPlanDescriber") || stagedHooks.Contains("skipPlanDescriber"))
                throw new InvalidOperationException("skipPlanDescriber is already set by another group");
            Hook("skipPlanDescriber", () => Hooks.SetSkipPlanDescriber(owner, describe));
        }

        internal void Begin(string groupName)
        {
            if (groupName == null || !GroupName.IsMatch(groupName)) throw new ArgumentException($"group name '{groupName}': lower-case letters, digits and '-'");
            if (!groups.Add(groupName)) throw new ArgumentException($"two groups are named '{groupName}'");
            group = groupName;
            staged = new List<Action>();
            stagedHooks = new HashSet<string>(StringComparer.Ordinal);
            stagedNames = new HashSet<string>(StringComparer.Ordinal);
            stagedQueries = new HashSet<string>(StringComparer.Ordinal);
            stagedFixturePrefabs = new HashSet<string>(StringComparer.Ordinal);
        }

        internal void End(bool keep)
        {
            if (keep)
            {
                committed.AddRange(staged);
                hooks.UnionWith(stagedHooks);
                names.UnionWith(stagedNames);
                queries.UnionWith(stagedQueries);
                fixturePrefabs.UnionWith(stagedFixturePrefabs);
                s_declaredFixtures.UnionWith(stagedFixturePrefabs);
            }
            group = null;
            staged = null;
            stagedHooks = stagedNames = stagedQueries = stagedFixturePrefabs = null;
        }

        internal IEnumerable<string> DeclaredHooks => hooks;

        internal List<string> Apply()
        {
            var errors = new List<string>();
            foreach (var registration in committed)
            {
                try { registration(); }
                catch (Exception e) { errors.Add(e.GetType().Name + ": " + e.Message); }
            }
            return errors;
        }

        private void RequireGroup()
        {
            if (staged == null) throw new InvalidOperationException("register from ScenarioGroup.Register only");
        }

        private void Stage(Action registration)
        {
            RequireGroup();
            staged.Add(registration);
        }

        private void Hook(string hook, Action registration)
        {
            Stage(registration);
            stagedHooks.Add(hook);
        }

        private void Name(string name, bool server)
        {
            RequireGroup();
            if (name == null || !ScenarioName.IsMatch(name)) throw new ArgumentException($"scenario '{name}': a name volund.<lower-case words> (the gate document's name after volund.)");
            bool serverName = name.StartsWith("volund.server.", StringComparison.Ordinal);
            if (serverName != server)
                throw new ArgumentException(server
                    ? $"server check '{name}': its name starts with volund.server."
                    : $"scenario '{name}': a volund.server. name is a server check");
            if (names.Contains(name) || !stagedNames.Add(name)) throw new ArgumentException($"scenario '{name}' is registered twice");
        }

        private void Known(string name)
        {
            RequireGroup();
            if (!stagedNames.Contains(name)) throw new ArgumentException($"'{name}' is not a scenario of group '{group}'");
        }

        private static IEnumerator Guarded(TestContext ctx, Func<TestContext, IEnumerator> body)
        {
            int mark = Scope.Mark();
            try
            {
                yield return body(ctx);
            }
            finally
            {
                foreach (string what in Scope.CloseFrom(mark, ctx))
                    ctx.Fail($"cleanup: the scenario left '{what}' registered; removed it");
            }
        }
    }
}
