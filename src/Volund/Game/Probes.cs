using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Volund.Checking;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Game
{
    /// <summary>
    /// The in-game half of the self-check: data-side entries that only exist once the game is running. Animator
    /// parameters need a local player's controller. Optional location types can be checked once the world's scene
    /// exists on either client or server. Prefab and environment keys use their respective managers.
    /// </summary>
    internal sealed class Probes
    {
        private static readonly GameStaticField<Player> s_localPlayer = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private static readonly GameField<Character, Animator> s_animator = Bind.Field<Character, Animator>(DiagnosticsDependencies.Animator);
        private static readonly GameProperty<AnimatorControllerParameter[]> s_parameters = Bind.Property<AnimatorControllerParameter[]>(DiagnosticsDependencies.AnimatorParameters);
        private static readonly GameProperty<ZNetScene> s_scene = Bind.Property<ZNetScene>(DiagnosticsDependencies.SceneInstance);
        private static readonly GameMethod<Func<ZNetScene, string, GameObject>> s_getPrefab = Bind.Method<Func<ZNetScene, string, GameObject>>(DiagnosticsDependencies.GetPrefab);
        private static readonly GameProperty<EnvMan> s_env = Bind.Property<EnvMan>(DiagnosticsDependencies.EnvInstance);
        private static readonly GameField<EnvMan, List<EnvSetup>> s_environments = Bind.Field<EnvMan, List<EnvSetup>>(DiagnosticsDependencies.Environments);
        private static readonly GameField<EnvSetup, string> s_envName = Bind.Field<EnvSetup, string>(DiagnosticsDependencies.EnvName);

        private static readonly GameProperty<ZNet> s_net = Bind.Property<ZNet>(PresentationDependencies.Net);
        private static readonly GameMethod<Func<ZNet, ZNetPeer>> s_serverPeer = Bind.Method<Func<ZNet, ZNetPeer>>(BodyDependencies.ServerPeer);

        private ZNet _classifiedSession;
        private readonly SelfCheck _check;
        private float _next;
        private bool _roleWarningLogged;

        internal Probes(SelfCheck check) => _check = check;

        /// <summary>Called every frame; does real work about once a second, and nothing once all probes are done.</summary>
        internal void Tick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 1f;
            try { UpdateRole(); }
            catch (Exception e)
            {
                if (!_roleWarningLogged) VolundPlugin.Warn("Volund: could not update the self-check role: " + e.Message);
                _roleWarningLogged = true;
            }
            if (_check.PendingTypes.Count != 0 && DiagnosticsDependencies.SceneInstance.Resolved != null && s_scene.Get(null) != null)
                VolundPlugin.CompleteWorldTypes(inspectingLocation: false);
            if (!Api.IsUsable(ServiceNames.Diagnostics)) return;
            ProbeAnimator();
            ProbeWorld(DependencyKind.Prefab, ProbePrefabs);
            ProbeWorld(DependencyKind.Environment, ProbeEnvironments);
        }

        private void UpdateRole()
        {
            if (_check.Report.Role == "dedicated server" || PresentationDependencies.Net.Resolved == null ||
                BodyDependencies.ServerPeer.Resolved == null || MotionDependencies.LocalPlayer.Resolved == null) return;
            var net = s_net.Get(null);
            if (net == null)
            {
                _classifiedSession = null;
                _check.ReportHost(false);
            }
            else if (net != _classifiedSession && s_localPlayer.Get() != null)
            {
                // A joining client can lack a server peer until connected. Wait for its player to spawn.
                _check.ReportHost(s_serverPeer.Call(net) == null);
                _classifiedSession = net;
            }
        }

        private void ProbeAnimator()
        {
            List<NamedKeyDependency> pending = _check.Deferred(DependencyKind.AnimatorParameter);
            if (pending.Count == 0) return;
            ServiceGate.TryRun(ServiceNames.Diagnostics, "the animator probe", () =>
            {
                Player player = s_localPlayer.Get();
                if (player == null) return;
                Animator animator = s_animator.Get(player);
                if (animator == null) return;
                AnimatorControllerParameter[] parameters = s_parameters.Get(animator);
                if (parameters == null || parameters.Length == 0) return; // controller not bound yet; try again later
                var results = new List<EntryResult>();
                foreach (NamedKeyDependency d in pending)
                {
                    AnimatorControllerParameter p = parameters.FirstOrDefault(x => x.name == d.Key);
                    results.Add(AnimatorProbeRules.Judge(d, p?.type.ToString(), parameters.Length));
                }
                _check.ApplyProbe(results);
                _check.Log();
            });
        }

        private void ProbeWorld(DependencyKind kind, Func<List<NamedKeyDependency>, List<EntryResult>> probe)
        {
            List<NamedKeyDependency> pending = _check.Deferred(kind);
            if (pending.Count == 0) return;
            ServiceGate.TryRun(ServiceNames.Diagnostics, "the " + kind.ToString().ToLowerInvariant() + " probe", () =>
            {
                List<EntryResult> results = probe(pending);
                if (results == null) return;
                _check.ApplyProbe(results);
                _check.Log();
            });
        }

        private static List<EntryResult> ProbePrefabs(List<NamedKeyDependency> pending)
        {
            ZNetScene scene = s_scene.Get(null);
            if (scene == null) return null;
            return pending.Select(d => s_getPrefab.Call(scene, d.Key) != null
                ? new EntryResult(d, EntryOutcome.Ok, found: $"\"{d.Key}\" exists")
                : new EntryResult(d, EntryOutcome.Missing, detail: $"No prefab named \"{d.Key}\" is registered with the scene.")).ToList();
        }

        private static List<EntryResult> ProbeEnvironments(List<NamedKeyDependency> pending)
        {
            EnvMan env = s_env.Get(null);
            if (env == null) return null;
            List<EnvSetup> list = s_environments.Get(env);
            if (list == null || list.Count == 0) return null;
            var names = new HashSet<string>(list.Where(e => e != null).Select(e => s_envName.Get(e)));
            return pending.Select(d => names.Contains(d.Key)
                ? new EntryResult(d, EntryOutcome.Ok, found: $"\"{d.Key}\" exists")
                : new EntryResult(d, EntryOutcome.Missing, detail: $"No environment named \"{d.Key}\" ({names.Count} known).")).ToList();
        }
    }
}
