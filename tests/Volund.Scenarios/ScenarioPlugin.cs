using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Bench.Harness;
using BepInEx;
using BepInEx.Logging;
using Volund.Scenarios.Framework;

namespace Volund.Scenarios
{
    /// <summary>
    /// Volund's in-game scenarios, test only. Loads on a client and on a dedicated server: its Awake only registers
    /// (no player, camera or graphics device needed). Each service's scenarios are a <see cref="ScenarioGroup"/> in
    /// Groups/, named by an assembly attribute in its own file; this class finds and registers them all.
    /// </summary>
    [BepInPlugin(Guid, "Volund scenarios (test only)", "0.1.0")]
    [BepInDependency(Api.PluginGuid)]
    [BepInDependency(HarnessPlugin.Guid)]
    public sealed class ScenarioPlugin : BaseUnityPlugin
    {
        public const string Guid = "knowitallking.volund.scenarios";

        /// <summary>Hooks filled by the harness's source-only VolundHooks helper (compiled in from BenchHooksDir).</summary>
        private static readonly string[] HelperHooks = { "motionHolder", "hitObserver" };

        internal static ManualLogSource Log { get; private set; }

        private void Awake()
        {
            Log = Logger;
            var registrar = new Registrar(Guid);
            var failures = new List<(string Group, string Error)>();

            registrar.Begin("framework");
            ServerFixtures.Register(registrar);
            registrar.End(keep: true);

            foreach (var group in Groups(failures))
            {
                bool ok = false;
                try
                {
                    registrar.Begin(group.Name);
                    group.Register(registrar);
                    ok = true;
                }
                catch (Exception e)
                {
                    failures.Add((group.GetType().Name, e.GetType().Name + ": " + e.Message));
                }
                finally { registrar.End(ok); }
            }

            // The harness requires the declaration before any registration: the union of every kept group's hooks.
            Hooks.Declare(Guid, registrar.DeclaredHooks.Concat(HelperHooks).Distinct().OrderBy(h => h, StringComparer.Ordinal).ToArray());
            Bench.Harness.VolundHooks.VolundHooks.Install(Guid);
            foreach (string error in registrar.Apply()) failures.Add(("registration", error));

            foreach (var (group, error) in failures)
            {
                Logger.LogError($"scenario group {group} not registered: {error}");
                string name = "volund.load." + new string(group.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
                try { TestRegistry.Register(name, ctx => Failed(ctx, group, error)); }
                catch (Exception e) { Logger.LogError($"could not register {name}: {e.Message}"); }
            }
        }

        private void Update() => Watchers.Tick();

        /// <summary>The groups this assembly names, in a fixed order (by type name).</summary>
        private static IEnumerable<ScenarioGroup> Groups(List<(string Group, string Error)> failures)
        {
            var named = typeof(ScenarioPlugin).Assembly.GetCustomAttributes(typeof(ScenarioGroupAttribute), false)
                .Cast<ScenarioGroupAttribute>().Select(a => a.Group).Distinct().OrderBy(t => t.FullName, StringComparer.Ordinal);
            foreach (var type in named)
            {
                ScenarioGroup group = null;
                try { group = (ScenarioGroup)Activator.CreateInstance(type); }
                catch (Exception e) { failures.Add((type.Name, $"could not be created: {e.GetType().Name}: {e.Message}")); }
                if (group != null) yield return group;
            }
        }

        private static IEnumerator Failed(TestContext ctx, string group, string error)
        {
            ctx.Fail($"scenario group {group} was not registered: {error}");
            yield break;
        }
    }
}
