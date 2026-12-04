using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Volund.Registry;

namespace Volund.Game
{
    /// <summary>
    /// The only place Volund installs Harmony patches, and only on declared <see cref="MethodDependency"/> entries
    /// that passed the self-check, for a service that lists the entry and is usable. Attribute patches and
    /// <c>PatchAll</c> are not used (the coverage check rejects them), so every patched game method appears in the
    /// registry and a broken one disables only its own services. Each service patches under its own Harmony id.
    /// </summary>
    internal static class Hooks
    {
        private static readonly Dictionary<string, Harmony> s_harmony = new Dictionary<string, Harmony>();

        /// <summary>Installs a prefix. Returns null (and logs why) when the service or target is not usable.</summary>
        internal static Hook Prefix(Service service, MethodDependency target, MethodInfo patch, int priority = Priority.Normal) =>
            Install(service, target, patch, priority, isPrefix: true);

        /// <summary>Installs a postfix. Returns null (and logs why) when the service or target is not usable.</summary>
        internal static Hook Postfix(Service service, MethodDependency target, MethodInfo patch, int priority = Priority.Normal,
            Action<Exception> optionalFailure = null) =>
            Install(service, target, patch, priority, isPrefix: false, optionalFailure: optionalFailure);

        internal static Hook Transpiler(Service service, MethodDependency target, MethodInfo patch) =>
            Install(service, target, patch, Priority.Normal, false, true);

        internal static Hook Finalizer(Service service, MethodDependency target, MethodInfo patch, int priority = Priority.Normal) =>
            Install(service, target, patch, priority, false, false, true);

        private static Hook Install(Service service, MethodDependency target, MethodInfo patch, int priority, bool isPrefix, bool transpiler = false, bool finalizer = false,
            Action<Exception> optionalFailure = null)
        {
            if (!target.Needs.Any(n => n.Service == service))
                throw new InvalidOperationException($"Hook on {target.Id} for {service.Id}: the entry does not list that service. Declare the need first.");
            if (!Api.IsUsable(service.Id))
            {
                VolundPlugin.Warn($"Volund: not hooking {target.Id}; service {service.Id} is {Api.GetState(service.Id)}.");
                return null;
            }
            if (!(target.Resolved is MethodInfo method))
            {
                VolundPlugin.Warn($"Volund: not hooking {target.Id}; it did not pass the self-check.");
                return null;
            }
            try
            {
                Harmony harmony = HarmonyFor(service);
                var hm = new HarmonyMethod(patch) { priority = priority };
                harmony.Patch(method, prefix: isPrefix ? hm : null, postfix: isPrefix || transpiler || finalizer ? null : hm, transpiler: transpiler ? hm : null, finalizer: finalizer ? hm : null, ilmanipulator: null);
                return new Hook(harmony, method, patch, target);
            }
            catch (Exception e)
            {
                if (target.Needs.Any(n => n.Service == service && n.Kind == NeedKind.Required))
                    ServiceStates.Fault(service.Id, "installing the hook on " + target.Id, e);
                else if (optionalFailure != null) optionalFailure(e);
                else VolundPlugin.Warn($"Volund: optional hook {target.Id} unavailable: {e.Message}");
                return null;
            }
        }

        private static Harmony HarmonyFor(Service service)
        {
            if (!s_harmony.TryGetValue(service.Id, out Harmony h))
                s_harmony[service.Id] = h = new Harmony(PluginIdentity.Guid + "." + service.Id);
            return h;
        }

        internal static void Remove(Service service)
        {
            if (!s_harmony.TryGetValue(service.Id, out var harmony)) return;
            harmony.UnpatchSelf();
            s_harmony.Remove(service.Id);
        }

        /// <summary>Removes every patch Volund installed (plugin teardown).</summary>
        internal static void UnpatchAll()
        {
            foreach (Harmony h in s_harmony.Values)
            {
                try
                {
                    h.UnpatchSelf();
                }
                catch (Exception e)
                {
                    VolundPlugin.Warn("Volund: unpatching " + h.Id + " failed: " + e.Message);
                }
            }
            s_harmony.Clear();
        }
    }

    /// <summary>An installed patch; dispose to remove it.</summary>
    internal sealed class Hook : IDisposable
    {
        private Harmony _harmony;
        private readonly MethodBase _target;
        private readonly MethodInfo _patch;

        internal Hook(Harmony harmony, MethodBase target, MethodInfo patch, MethodDependency entry)
        {
            _harmony = harmony;
            _target = target;
            _patch = patch;
            Entry = entry;
        }

        internal MethodDependency Entry { get; }

        public void Dispose()
        {
            if (_harmony == null) return;
            try
            {
                _harmony.Unpatch(_target, _patch);
            }
            catch (Exception e)
            {
                VolundPlugin.Warn($"Volund: removing the hook on {Entry.Id} failed: {e.Message}");
            }
            _harmony = null;
        }
    }
}
