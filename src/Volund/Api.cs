using System;
using System.Collections.Generic;
using System.Linq;
using Volund.Registry;

namespace Volund
{
    /// <summary>Names of the services Volund offers. Pass these to <see cref="Api.GetStatus"/> and friends.</summary>
    public static class ServiceNames
    {
        /// <summary>World-backed server records, latches and protected keys.</summary>
        public const string ServerRecords = "server-records";
        /// <summary>Replicated timed body holds.</summary>
        public const string BodyHolds = "body-holds";
        /// <summary>Requests handled by a loaded body owner.</summary>
        public const string OwnerRequests = "owner-requests";
        /// <summary>World time, schedule inputs and server sleep limits.</summary>
        public const string WorldClock = "world-clock";

        /// <summary>Protects the live server admin list from incoming snapshots.</summary>
        public const string AdminListGuard = "admin-list-guard";
        /// <summary>Connection-based byte channels and server admin checks.</summary>
        public const string PeerChannel = "peer-channel";
        /// <summary>Owner-side hit contributions and kill reports.</summary>
        public const string DamageCredit = "damage-credit";

        /// <summary>Persistent age credit at native plant and animal maturity checks.</summary>
        public const string Growth = "growth";
        /// <summary>Fixed support and swept clearance for an upright player proxy.</summary>
        public const string SurfaceFootprints = "surface-footprints";
        /// <summary>Orient the visible rig and the local camera pivot.</summary>
        public const string OrientedPresentation = "oriented-presentation";
        /// <summary>Raw movement and action gates during a local motion lease.</summary>
        public const string TraversalInput = "traversal-input";
        /// <summary>New character contacts on the local player.</summary>
        public const string PlayerContacts = "player-contacts";

        /// <summary>Speed factors on the local player's native jog and sprint speed.</summary>
        public const string PlayerSpeed = "player-speed";

        /// <summary>The low-slide pose, the crouch-key claim and the native crouch latch of the local player.</summary>
        public const string PlayerPose = "player-pose";

        /// <summary>Owned-player motion: replacing or adjusting the local player's walking and swimming movement.</summary>
        public const string Motion = "motion";
        /// <summary>Experimental fixed-step claims for owned dropped items.</summary>
        public const string LooseBodies = "loose-bodies";
        /// <summary>Experimental owned creature locomotion.</summary>
        public const string Bodies = "bodies";

        /// <summary>Owner-side incoming damage, healing and lethal-hit attribution.</summary>
        public const string Health = "health";

        /// <summary>Additive wind: pushing the local player during vanilla walking and airborne movement.</summary>
        public const string Wind = "wind";

        /// <summary>Test input: replacing the local player's movement direction from an automated scenario.</summary>
        public const string TestInput = "test-input";

        /// <summary>Experimental item records and owner-checked inventory edits.</summary>
        public const string Items = "items";

        /// <summary>Admission at the completion of a timed equip action.</summary>
        public const string EquipCompletion = "equip-completion";

        /// <summary>Diagnostics: game version in reports and the in-game probes for data-side dependencies.</summary>
        public const string Diagnostics = "diagnostics";
    }

    /// <summary>Whether a service can be used.</summary>
    public enum ServiceState
    {
        /// <summary>No service by that name exists in this version of Volund.</summary>
        Unknown = 0,

        /// <summary>The start-up self-check has not finished yet. Treat as not usable.</summary>
        Pending = 1,

        /// <summary>Every dependency checked out. Usable.</summary>
        Available = 2,

        /// <summary>
        /// Usable, with less: an optional dependency failed (for example an animator parameter, so a pose may look
        /// wrong). <see cref="ServiceStatus.Failures"/> says what is missing.
        /// </summary>
        Degraded = 3,

        /// <summary>
        /// Not usable: a required dependency failed at start-up, or the service faulted while running. Its operations
        /// fail as documented (see <see cref="ServiceUnavailableException"/>) and the game's own behaviour is left alone.
        /// </summary>
        Disabled = 4,
    }

    /// <summary>One failed dependency behind a degraded or disabled service. Immutable.</summary>
    public sealed class DependencyFailure
    {
        internal DependencyFailure(string entryId, bool required, string expected, string found, string detail,
            string outcome, string declaredAt)
        {
            EntryId = entryId;
            Required = required;
            Expected = expected;
            Found = found;
            Detail = detail;
            Outcome = outcome;
            DeclaredAt = declaredAt;
        }

        /// <summary>
        /// The registry entry id, e.g. <c>character.update-walking</c>; for a fault, the entry whose use failed when one
        /// did (otherwise <c>fault</c>); for a dependency, the other service's name.
        /// </summary>
        public string EntryId { get; }

        /// <summary>True when the service requires the entry (so it is disabled), false when optional (degraded).</summary>
        public bool Required { get; }

        /// <summary>The declared shape, e.g. <c>instance void UpdateWalking(float)</c>.</summary>
        public string Expected { get; }

        /// <summary>What the game has instead, or null if nothing with that name exists.</summary>
        public string Found { get; }

        /// <summary>One sentence explaining the failure.</summary>
        public string Detail { get; }

        /// <summary>
        /// <c>missing</c>, <c>changed</c>, <c>error</c>, <c>faulted</c>, or <c>dependency</c> when the service builds on
        /// another service that is not usable; then <see cref="EntryId"/> names that service and <see cref="Detail"/>
        /// quotes its summary.
        /// </summary>
        public string Outcome { get; }

        /// <summary>Source file and line of the declaration in Volund's repository.</summary>
        public string DeclaredAt { get; }

        /// <inheritdoc />
        public override string ToString() => $"{EntryId} {Outcome}: {Detail}";
    }

    /// <summary>A snapshot of one service's state and why. Immutable.</summary>
    public sealed class ServiceStatus
    {
        internal ServiceStatus(string service, ServiceState state, IReadOnlyList<DependencyFailure> failures, string summary)
        {
            Service = service;
            State = state;
            Failures = failures ?? Array.Empty<DependencyFailure>();
            Summary = summary;
        }

        /// <summary>The service name (see <see cref="ServiceNames"/>).</summary>
        public string Service { get; }

        /// <summary>Current state.</summary>
        public ServiceState State { get; }

        /// <summary>True when the service may be used (<see cref="ServiceState.Available"/> or <see cref="ServiceState.Degraded"/>).</summary>
        public bool IsUsable => State == ServiceState.Available || State == ServiceState.Degraded;

        /// <summary>The dependencies that failed; empty when available.</summary>
        public IReadOnlyList<DependencyFailure> Failures { get; }

        /// <summary>One human-readable line, suitable for a log or an error message.</summary>
        public string Summary { get; }

        /// <inheritdoc />
        public override string ToString() => Summary;
    }

    /// <summary>
    /// Thrown by a Volund operation whose service is not usable (disabled, pending or unknown). This is the only
    /// exception a disabled service throws at its callers; operations named <c>Try...</c> return false instead.
    /// Catch it, or check <see cref="Api.IsUsable"/> first.
    /// </summary>
    public sealed class ServiceUnavailableException : InvalidOperationException
    {
        internal ServiceUnavailableException(ServiceStatus status)
            : base($"Volund service '{status.Service}' is not usable ({status.State}). {status.Summary}")
        {
            Status = status;
        }

        /// <summary>The service name.</summary>
        public string Service => Status.Service;

        /// <summary>The status at the time of the call, including the failed dependencies.</summary>
        public ServiceStatus Status { get; }
    }

    /// <summary>
    /// Volund's entry point for consumer mods: identity, and the state of each service as decided by the start-up
    /// self-check. Safe to call at any time from the game thread; never throws except where documented.
    /// </summary>
    public static class Api
    {
        /// <summary>
        /// Volund's BepInEx plugin GUID, <c>knowitallking.volund</c>, for <c>[BepInDependency(Volund.Api.PluginGuid)]</c>.
        /// It is permanent: consumers compile it into their dependency attribute.
        /// </summary>
        public const string PluginGuid = PluginIdentity.Guid;

        /// <summary>
        /// Volund's plugin version as a constant. A consumer compiles in the value it was built against, so
        /// <c>[BepInDependency(Volund.Api.PluginGuid, Volund.Api.PluginVersion)]</c> makes BepInEx refuse to load it
        /// beside an older Volund.
        /// </summary>
        public const string PluginVersion = PluginIdentity.Version;

        /// <summary>Volund's version.</summary>
        public static System.Version Version => typeof(Api).Assembly.GetName().Version;

        /// <summary>All service names this version knows.</summary>
        public static IReadOnlyList<string> Services => ServiceStates.Names;

        /// <summary>The state of a service; <see cref="ServiceState.Unknown"/> for a name this version does not know.</summary>
        public static ServiceState GetState(string service) => ServiceStates.Get(service).State;

        /// <summary>The full status of a service, including failed dependencies. Never null.</summary>
        public static ServiceStatus GetStatus(string service) => ServiceStates.Get(service);

        /// <summary>True when the service is <see cref="ServiceState.Available"/> or <see cref="ServiceState.Degraded"/>.</summary>
        public static bool IsUsable(string service) => ServiceStates.Get(service).IsUsable;

        /// <summary>Throws <see cref="ServiceUnavailableException"/> unless the service is usable.</summary>
        public static void Require(string service)
        {
            ServiceStatus s = ServiceStates.Get(service);
            if (!s.IsUsable) throw new ServiceUnavailableException(s);
        }

        /// <summary>
        /// Raised on the game thread when a service's state changes (end of the self-check, a later in-game probe, a
        /// fault). Handlers that throw are logged and skipped; they never affect Volund or other handlers. A handler runs
        /// as a Volund callback: it cannot claim motion, and registration changes it makes apply when it returns.
        /// Startup changes are delivered synchronously. Probe results and faults update <see cref="GetStatus"/>
        /// immediately. Subscribers receive them on the next Volund Update, outside physics.
        /// </summary>
        public static event Action<ServiceStatus> StatusChanged
        {
            add => ServiceStates.Changed += value;
            remove => ServiceStates.Changed -= value;
        }

        /// <summary>Path of the last self-check report (JSON), or null before the first one is written.</summary>
        public static string ReportPath => ServiceStates.ReportPath;
    }

    /// <summary>The live service states behind <see cref="Api"/>.</summary>
    internal static class ServiceStates
    {
        private static readonly Dictionary<string, ServiceStatus> s_checked = new Dictionary<string, ServiceStatus>();
        private static readonly Dictionary<string, ServiceStatus> s_faults = new Dictionary<string, ServiceStatus>();
        private static readonly Dictionary<string, DependencyFailure> s_outages = new Dictionary<string, DependencyFailure>();
        private static readonly Dictionary<string, long> s_interruptions = new Dictionary<string, long>();
        private static readonly Dictionary<string, ServiceStatus> s_states = new Dictionary<string, ServiceStatus>();
        private static IReadOnlyList<Registry.ServiceLink> s_links = Registry.ServiceCatalog.Links;
        private static readonly HashSet<string> s_logged = new HashSet<string>();
        private static readonly object s_lock = new object();

        /// <summary>Writes one plain line per fault and per change a fault causes in another service (the plugin logs it).</summary>
        internal static Action<string> Warn;

        // Subscribers, each held in its wrapper (consumer code is invoked only through the guard). Copy-on-write.
        private static Control.ConsumerAction<ServiceStatus>[] s_handlers = new Control.ConsumerAction<ServiceStatus>[0];
        // Probe and fault notifications waiting for the next Volund Update.
        private static readonly Queue<ServiceStatus> s_pending = new Queue<ServiceStatus>();

        internal static event Action<ServiceStatus> Changed
        {
            add
            {
                if (value == null) return;
                lock (s_lock)
                {
                    // One wrapper per target, so a decision follows each handler of a combined delegate too.
                    Delegate[] targets = value.GetInvocationList();
                    var next = new Control.ConsumerAction<ServiceStatus>[s_handlers.Length + targets.Length];
                    Array.Copy(s_handlers, next, s_handlers.Length);
                    for (int i = 0; i < targets.Length; i++)
                        next[s_handlers.Length + i] = new Control.ConsumerAction<ServiceStatus>((Action<ServiceStatus>)targets[i]);
                    s_handlers = next;
                }
            }
            remove
            {
                if (value == null) return;
                lock (s_lock)
                {
                    // Like a multicast delegate: for each target, the last matching subscription goes.
                    foreach (Delegate target in value.GetInvocationList())
                    {
                        for (int i = s_handlers.Length - 1; i >= 0; i--)
                        {
                            if (!s_handlers[i].Wraps((Action<ServiceStatus>)target)) continue;
                            var next = new Control.ConsumerAction<ServiceStatus>[s_handlers.Length - 1];
                            Array.Copy(s_handlers, 0, next, 0, i);
                            Array.Copy(s_handlers, i + 1, next, i, s_handlers.Length - i - 1);
                            s_handlers = next;
                            break;
                        }
                    }
                }
            }
        }

        internal static string ReportPath { get; set; }

        /// <summary>Called for every exception a <see cref="Changed"/> handler throws (the plugin logs it).</summary>
        internal static Action<string> HandlerError;

        static ServiceStates() => Reset(Registry.ServiceCatalog.All.Select(s => s.Id));

        internal static IReadOnlyList<string> Names
        {
            get { lock (s_lock) return s_states.Keys.ToList(); }
        }

        /// <summary>
        /// Forgets all states and marks the given services pending. Tests use this to start clean; they may pass their
        /// own links (none by default for a test's names, the catalog's for Volund's).
        /// </summary>
        internal static void Reset(IEnumerable<string> services, IReadOnlyList<Registry.ServiceLink> links = null)
        {
            lock (s_lock)
            {
                s_pending.Clear();
                s_states.Clear();
                s_checked.Clear();
                s_faults.Clear();
                s_outages.Clear();
                s_interruptions.Clear();
                s_logged.Clear();
                s_links = links ?? Registry.ServiceCatalog.Links;
                foreach (string id in services)
                    s_checked[id] = s_states[id] = new ServiceStatus(id, ServiceState.Pending, null, $"{id}: pending; the self-check has not finished.");
            }
        }

        /// <summary>How many times the service has stopped being usable this session, for any reason: a fault, a test outage
        /// or a service it builds on. A runtime object built while the count had one value is stale once it has another,
        /// even if the service is usable again.</summary>
        internal static long Interruptions(string service)
        {
            lock (s_lock) return service != null && s_interruptions.TryGetValue(service, out long n) ? n : 0;
        }

        internal static ServiceStatus Get(string service)
        {
            lock (s_lock)
            {
                if (service != null && s_states.TryGetValue(service, out ServiceStatus s)) return s;
            }
            return new ServiceStatus(service ?? "(null)", ServiceState.Unknown, null, $"'{service}' is not a Volund service.");
        }

        /// <summary>The service's own status, before following the services it builds on.</summary>
        internal static ServiceStatus GetOwn(string service) => Own(service, outages: true);

        /// <summary>The service's own status from check results and genuine faults only, without any test outage: what
        /// the self-check report records.</summary>
        internal static ServiceStatus GetChecked(string service) => Own(service, outages: false);

        private static ServiceStatus Own(string service, bool outages)
        {
            lock (s_lock)
            {
                if (service != null && s_checked.TryGetValue(service, out ServiceStatus status))
                {
                    if (s_faults.TryGetValue(service, out var fault))
                        status = AddFailures(status, fault.State, fault.Failures, fault.Summary);
                    if (outages && s_outages.TryGetValue(service, out var outage))
                        status = AddFailures(status, ServiceState.Disabled, new[] { outage }, $"{service}: disabled by an {outage.Detail}.");
                    return status;
                }
            }
            return Get(service);
        }

        /// <summary>
        /// Sets services' own statuses and publishes the effective ones that changed: immediately, or, for probe and
        /// fault notifications, at the next Volund Update.
        /// </summary>
        internal static void Publish(IEnumerable<ServiceStatus> statuses, bool queue = false)
        {
            List<ServiceStatus> changed;
            lock (s_lock)
            {
                foreach (ServiceStatus s in statuses) s_checked[s.Service] = s;
                changed = Recompute();
                if (queue)
                {
                    EnqueueAndLog(changed);
                    return;
                }
            }
            foreach (ServiceStatus s in changed)
                if (!Raise(s)) return;
        }

        private static ServiceStatus AddFailures(ServiceStatus status, ServiceState state,
            IEnumerable<DependencyFailure> failures, string summary) =>
            new ServiceStatus(status.Service, state >= status.State ? state : status.State,
                status.Failures.Concat(failures).ToList(), state >= status.State ? summary : status.Summary);

        // Under the lock. Effective states in the order the checked states were first published.
        private static List<ServiceStatus> Recompute()
        {
            var changed = new List<ServiceStatus>();
            foreach (ServiceStatus s in Checking.ServiceStatusRules.Follow(s_checked.Keys.Select(GetOwn).ToList(), s_links))
            {
                s_states.TryGetValue(s.Service, out ServiceStatus old);
                if (old != null && old.State == s.State && old.Summary == s.Summary && SameFailures(old, s)) continue;
                if (old != null && old.IsUsable && !s.IsUsable)
                    s_interruptions[s.Service] = (s_interruptions.TryGetValue(s.Service, out long n) ? n : 0) + 1;
                s_states[s.Service] = s;
                changed.Add(s);
            }
            return changed;
        }

        private static bool SameFailures(ServiceStatus old, ServiceStatus current) =>
            old.Failures.Count == current.Failures.Count && old.Failures.Zip(current.Failures, (a, b) =>
                a.EntryId == b.EntryId && a.Required == b.Required && a.Expected == b.Expected &&
                a.Found == b.Found && a.Detail == b.Detail && a.Outcome == b.Outcome && a.DeclaredAt == b.DeclaredAt).All(equal => equal);

        private static void EnqueueAndLog(List<ServiceStatus> changed)
        {
            foreach (ServiceStatus s in changed) s_pending.Enqueue(s);
            LogChanges(changed);
        }

        // Under the lock. A fault logs itself; this names each other service that changed because of it, once per state.
        private static void LogChanges(List<ServiceStatus> changed)
        {
            foreach (ServiceStatus s in changed)
            {
                if (s.State == ServiceState.Available || s.State == ServiceState.Pending) continue;
                if (!s.Failures.Any(f => f.Outcome == "dependency")) continue;
                Log(s.Service + ":" + s.State, "Volund: " + s.Summary);
            }
        }

        private static void Log(string key, string line)
        {
            if (!s_logged.Add(key)) return;
            WarnSafely(line);
        }

        private static void WarnSafely(string line)
        {
            try { Warn?.Invoke(line); }
            catch { /* Logging must never take anything down. */ }
        }

        /// <summary>
        /// Raises the queued status notifications (the plugin calls this once per frame, outside physics). Stops at the
        /// first failed decision (a subscriber requested unloading): nothing more is delivered.
        /// </summary>
        internal static void Deliver()
        {
            while (!Control.Callbacks.Guard.ShutdownPending)
            {
                ServiceStatus s;
                lock (s_lock)
                {
                    if (s_pending.Count == 0) return;
                    s = s_pending.Dequeue();
                }
                if (!Raise(s)) return;
            }
        }

        /// <summary>
        /// Disables a service that faulted while running (an exception escaped one of its operations). The service
        /// stays disabled for the session; its fault joins any start-up failures. The state changes at once; subscribers
        /// hear about it from <see cref="Deliver"/> (next frame), never from inside the step that faulted.
        /// </summary>
        internal static void Fault(string service, string what, Exception e)
        {
            lock (s_lock)
            {
                if (service == null || !s_checked.ContainsKey(service)) return;
                Dependency entry = (e as DependencyUnavailableException)?.Entry;
                var failure = new DependencyFailure(entry?.Id ?? "fault", true, "no exception", e?.GetType().Name,
                    $"{what} threw {e?.GetType().Name}: {e?.Message}", "faulted", entry?.DeclaredAt);
                RecordFault(service, ServiceState.Disabled, failure,
                    $"{service}: disabled after a fault in {what} ({e?.GetType().Name}: {e?.Message}).");
                Log(service + ":fault", $"Volund: {service} disabled after a fault in {what}" + (entry != null ? $"; the game dependency {entry.Id} ({entry.Target}) is unavailable" : "") +
                    $" ({e?.GetType().Name}: {e?.Message}). It stays disabled for this session.");
            }
        }

        internal static DependencyFailure Inject(string service, string reason)
        {
            lock (s_lock)
            {
                if (s_outages.ContainsKey(service))
                    throw new InvalidOperationException($"'{service}' already has an active test outage.");
                var outage = new DependencyFailure("test-outage", true, "no injected outage", "injected",
                    $"injected test outage ({reason})", "faulted", null);
                s_outages.Add(service, outage);
                EnqueueAndLog(Recompute());
                WarnSafely($"Volund: {service} disabled by an {outage.Detail}.");
                return outage;
            }
        }

        internal static void RestoreInjected(string service, DependencyFailure outage)
        {
            lock (s_lock)
            {
                if (!s_outages.TryGetValue(service, out var active) || !ReferenceEquals(active, outage)) return;
                s_outages.Remove(service);
                EnqueueAndLog(Recompute());
                WarnSafely($"Volund: the {outage.Detail} for {service} ended.");
            }
        }

        /// <summary>Switches off one part of a service and records the degradation for the session. Call it only on a
        /// usable service: on one still Pending it raises the state to Degraded, which reads as usable before its check
        /// has run.</summary>
        internal static void Degrade(string service, string part, string what, Exception e)
        {
            lock (s_lock)
            {
                if (service == null || !s_checked.ContainsKey(service) ||
                    s_faults.TryGetValue(service, out var fault) && fault.Failures.Any(f => f.EntryId == part)) return;
                var failure = new DependencyFailure(part, false, "no exception", e?.GetType().Name,
                    $"{what} threw {e?.GetType().Name}: {e?.Message}", "faulted", (e as DependencyUnavailableException)?.Entry?.DeclaredAt);
                RecordFault(service, ServiceState.Degraded, failure,
                    $"{service}: degraded; {part} faulted in {what} ({e?.GetType().Name}: {e?.Message}).");
                Log(service + ":" + part, $"Volund: {part} switched off after a fault in {what} ({e?.GetType().Name}: {e?.Message}); the rest of {service} carries on.");
            }
        }

        /// <summary>Genuine runtime faults and degradations recorded since the last reset; the self-check report is
        /// rewritten when it changes.</summary>
        internal static int FaultCount { get; private set; }

        private static void RecordFault(string service, ServiceState state, DependencyFailure failure, string summary)
        {
            FaultCount++;
            var failures = new[] { failure };
            s_faults[service] = s_faults.TryGetValue(service, out var previous)
                ? AddFailures(previous, state, failures, summary)
                : new ServiceStatus(service, state, failures, summary);
            EnqueueAndLog(Recompute());
        }

        /// <summary>Calls each subscriber, each followed by the decision; false (and no later subscriber) once one fails.</summary>
        private static bool Raise(ServiceStatus s)
        {
            Control.ConsumerAction<ServiceStatus>[] handlers = s_handlers;
            foreach (Control.ConsumerAction<ServiceStatus> h in handlers)
            {
                bool go = h.Call<object>(Control.Callbacks.Guard, s, null, null, out string e);
                if (e != null)
                {
                    try
                    {
                        HandlerError?.Invoke($"A StatusChanged handler ({h.Describe()}) threw {e}");
                    }
                    catch
                    {
                        // Logging must never take anything down.
                    }
                }
                if (!go) return false;
            }
            return true;
        }
    }
}
