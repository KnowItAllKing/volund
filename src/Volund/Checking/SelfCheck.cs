using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Checking
{
    /// <summary>The peer channel's cumulative counters, as the self-check report records them.</summary>
    internal readonly struct PeerCounters : IEquatable<PeerCounters>
    {
        internal PeerCounters(long rateDrops, long relayDrops, long suppressedWarnings, long queueRefusals, long keptDrops, long keptSent,
            long libraryKeptDrops = 0, long libraryKeptSent = 0)
        {
            RateDrops = rateDrops; RelayDrops = relayDrops; SuppressedWarnings = suppressedWarnings;
            QueueRefusals = queueRefusals; KeptDrops = keptDrops; KeptSent = keptSent;
            LibraryKeptDrops = libraryKeptDrops; LibraryKeptSent = libraryKeptSent;
        }
        internal long RateDrops { get; }
        internal long RelayDrops { get; }
        internal long SuppressedWarnings { get; }
        internal long QueueRefusals { get; }
        internal long KeptDrops { get; }
        internal long KeptSent { get; }
        internal long LibraryKeptDrops { get; }
        internal long LibraryKeptSent { get; }
        public bool Equals(PeerCounters o) => RateDrops == o.RateDrops && RelayDrops == o.RelayDrops &&
            SuppressedWarnings == o.SuppressedWarnings && QueueRefusals == o.QueueRefusals && KeptDrops == o.KeptDrops && KeptSent == o.KeptSent &&
            LibraryKeptDrops == o.LibraryKeptDrops && LibraryKeptSent == o.LibraryKeptSent;
        public override bool Equals(object o) => o is PeerCounters c && Equals(c);
        public override int GetHashCode() => HashCode.Combine(RateDrops, RelayDrops, SuppressedWarnings, QueueRefusals, KeptDrops, KeptSent,
            LibraryKeptDrops, LibraryKeptSent);
    }

    /// <summary>
    /// The start-up self-check, without any game or BepInEx code so it runs in unit tests: checks every entry against
    /// the loaded assemblies, records the resolved members on the entries, computes and publishes service states, and
    /// writes the report. Data-side entries stay <see cref="EntryOutcome.Deferred"/> until an in-game probe calls
    /// <see cref="ApplyProbe"/>. Nothing here throws to its caller.
    /// </summary>
    internal sealed class SelfCheck
    {
        /// <summary>A change in the counters alone rewrites the report at most this often (seconds). A change of any
        /// service's status, and shutdown, write it at once.</summary>
        internal const double CounterWriteSeconds = 60;
        private double _nextCounterWrite = double.NegativeInfinity;
        private bool _countersUnwritten;
        private int _seenFaults = -1;
        /// <summary>Report file writes, for tests.</summary>
        internal int Writes { get; private set; }

        private readonly Catalog _catalog;
        private readonly Action<string> _info;
        private readonly Action<string> _warn;
        private readonly Dictionary<Dependency, EntryResult> _results = new Dictionary<Dependency, EntryResult>();

        private bool _writePending;
        private readonly HashSet<string> _warnedIds = new HashSet<string>();
        private readonly List<TypeDependency> _pendingTypes = new List<TypeDependency>();
        internal IReadOnlyList<TypeDependency> PendingTypes => _pendingTypes;

        internal SelfCheck(Catalog catalog, Action<string> info, Action<string> warn)
        {
            _catalog = catalog;
            _info = info ?? (_ => { });
            _warn = warn ?? (_ => { });
        }

        internal CheckReport Report { get; private set; }

        /// <summary>Where the JSON report is written; null to skip writing.</summary>
        internal string ReportPath { get; set; }

        /// <summary>
        /// Runs the structural checks and publishes service states. On an unexpected exception every service is
        /// disabled with that reason and the report says so.
        /// </summary>
        internal CheckReport Run(IMetadataView view, GameIdentity game, bool dedicated = false)
        {
            try
            {
                Report = new CheckReport { Mode = "runtime", Role = dedicated ? "dedicated server" : "client", Game = game ?? new GameIdentity() };
                _results.Clear();
                _warnedIds.Clear();
                _pendingTypes.Clear();
                foreach (Dependency d in _catalog.Entries)
                {
                    EntryResult r;
                    if (dedicated && d.Kind == DependencyKind.AnimatorParameter)
                        r = new EntryResult(d, EntryOutcome.NotApplicable, detail: "not-applicable (dedicated server)");
                    else if (d is TypeDependency type && (type == LocationComponents.LodFade || type == LocationComponents.AssetHolder)
                        && !view.HasAssembly(type.Assembly))
                    {
                        _pendingTypes.Add(type);
                        r = new EntryResult(type, EntryOutcome.Deferred, detail: $"Waiting for the game to load {type.Assembly} before checking world geometry.");
                    }
                    else r = EntryChecker.Check(d, view, CheckMode.Runtime);
                    d.Resolved = r.Outcome == EntryOutcome.Ok ? r.Native : null;
                    _results[d] = r;
                }
                Republish();
            }
            catch (Exception e)
            {
                _pendingTypes.Clear();
                FailEverything("the self-check itself threw " + e.GetType().Name + ": " + e.Message);
            }
            return Report;
        }

        /// <summary>
        /// Records the outcome of an in-game probe for a deferred entry (an animator parameter seen on the live
        /// player, a prefab found by name), then republishes states and rewrites the report.
        /// </summary>
        internal void ApplyProbe(IEnumerable<EntryResult> probed, bool deferWrite = false)
        {
            try
            {
                // Other probes run in Update. Finish a preceding inspection's report before applying their results.
                if (!deferWrite) FlushPendingWrite();
                bool any = false;
                foreach (EntryResult r in probed)
                {
                    if (!_results.ContainsKey(r.Entry)) continue;
                    _results[r.Entry] = r;
                    any = true;
                }
                if (any) Republish(fromProbe: true, deferWrite: deferWrite);
            }
            catch (Exception e)
            {
                _warn("Volund: applying an in-game probe failed: " + e);
            }
        }

        /// <summary>World geometry can now exist. An assembly still absent at this point is a missing dependency.</summary>
        internal void CompleteWorldTypes(IMetadataView view, bool inspectingLocation)
        {
            if (_pendingTypes.Count == 0) return;
            var results = new List<EntryResult>();
            foreach (TypeDependency type in _pendingTypes)
            {
                var result = EntryChecker.Check(type, view, CheckMode.Runtime);
                type.Resolved = result.Outcome == EntryOutcome.Ok ? result.Native : null;
                results.Add(result);
            }
            _pendingTypes.Clear();
            ApplyProbe(results, deferWrite: inspectingLocation);
            Log(inspectingLocation ? "first location inspection" : "first world probe", results);
        }

        /// <summary>Named keys of the given kind still waiting for their in-game probe.</summary>
        internal List<NamedKeyDependency> Deferred(DependencyKind kind) =>
            _results.Values.Where(r => r.Outcome == EntryOutcome.Deferred && r.Entry.Kind == kind)
                .Select(r => r.Entry).OfType<NamedKeyDependency>().ToList();

        internal EntryResult ResultFor(Dependency d) => _results.TryGetValue(d, out EntryResult r) ? r : null;

        private void Republish(bool fromProbe = false, bool deferWrite = false)
        {
            List<EntryResult> ordered = _catalog.Entries.Select(d => _results[d]).ToList();
            Report.Results = ordered;
            Report.ServiceDefinitions = _catalog.Services.ToList();
            List<ServiceStatus> own = ServiceStatusRules.EvaluateAll(_catalog.Services, ordered);
            ServiceStates.Publish(own, queue: fromProbe);
            // The report includes runtime faults, never a test outage, and follows this catalog's links.
            Report.Services = ServiceStatusRules.Follow(own.Select(s => ServiceStates.GetChecked(s.Service)).ToList(), _catalog.Links);
            if (deferWrite) _writePending = true;
            else Write();
        }

        internal void ReportHost(bool host)
        {
            string role = host ? "host" : "client";
            if (Report.Role == "dedicated server" || Report.Role == role) return;
            Report.Role = role;
            Write();
            Log();
        }

        private void FailEverything(string reason)
        {
            Report = Report ?? new CheckReport { Mode = "runtime" };
            Report.ServiceDefinitions = _catalog?.Services.ToList() ?? new List<Service>();
            Report.Services = Report.ServiceDefinitions
                .Select(s => new ServiceStatus(s.Id, ServiceState.Disabled,
                    new[] { new DependencyFailure("self-check", true, "a completed self-check", null, reason, "error", null) },
                    $"{s.Id}: disabled because {reason}"))
                .ToList();
            ServiceStates.Publish(Report.Services);
            _warn("Volund: " + reason);
            Write();
        }

        /// <summary>Flush once at the next Update, or at shutdown after the active callback returns.</summary>
        internal void FlushPendingWrite()
        {
            if (_writePending) Write();
        }

        /// <summary>
        /// Records the peer channel's counters. A change is written at once the first time, then at most once every
        /// <see cref="CounterWriteSeconds"/>; <paramref name="final"/> (shutdown) writes any change not yet written. A
        /// write for another reason (a status change) carries the latest counters with it.
        /// </summary>
        internal void PeerCounters(PeerCounters counters, double now, bool final)
        {
            if (Report == null) return;
            var current = new PeerCounters(Report.PeerRateDrops, Report.RelayDrops, Report.SuppressedWarnings,
                Report.QueueRefusals, Report.KeptDrops, Report.KeptSent, Report.LibraryKeptDrops, Report.LibraryKeptSent);
            if (!counters.Equals(current))
            {
                Report.PeerRateDrops = counters.RateDrops;
                Report.RelayDrops = counters.RelayDrops;
                Report.SuppressedWarnings = counters.SuppressedWarnings;
                Report.QueueRefusals = counters.QueueRefusals;
                Report.KeptDrops = counters.KeptDrops;
                Report.KeptSent = counters.KeptSent;
                Report.LibraryKeptDrops = counters.LibraryKeptDrops;
                Report.LibraryKeptSent = counters.LibraryKeptSent;
                _countersUnwritten = true;
            }
            if (!_countersUnwritten || (!final && now < _nextCounterWrite)) return;
            Write();
            _nextCounterWrite = now + CounterWriteSeconds;
        }

        /// <summary>
        /// Writes the report at once when a runtime fault changed any service's recorded status since the last call
        /// (the plugin calls it every update; with no new fault it compares one number). Test outages are never recorded.
        /// </summary>
        internal void WriteStatusChanges()
        {
            int faults = ServiceStates.FaultCount;
            if (faults == _seenFaults || Report == null || _catalog == null) return;
            bool first = _seenFaults < 0;
            _seenFaults = faults;
            if (first && faults == 0) return;
            try
            {
                var own = _catalog.Services.Select(s => ServiceStates.GetChecked(s.Id)).ToList();
                var services = ServiceStatusRules.Follow(own, _catalog.Links);
                if (SameStatuses(Report.Services, services)) return;
                Report.Services = services;
                Write();
            }
            catch (Exception e)
            {
                _warn("Volund: recording a service status change in the self-check report failed: " + e.Message);
            }
        }

        private static bool SameStatuses(List<ServiceStatus> a, List<ServiceStatus> b) =>
            a != null && a.Count == b.Count && a.Zip(b, (x, y) => x.Service == y.Service && x.State == y.State &&
                x.Summary == y.Summary && x.Failures.Count == y.Failures.Count).All(same => same);

        internal void Write()
        {
            _writePending = false;
            _countersUnwritten = false;
            Writes++;
            Report.ReportPath = ReportPath;
            if (ReportPath == null) return;
            try
            {
                string dir = Path.GetDirectoryName(ReportPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(ReportPath, Report.ToJson());
                ServiceStates.ReportPath = ReportPath;
            }
            catch (Exception e)
            {
                _warn($"Volund: could not write the self-check report to {ReportPath}: {e.Message}");
            }
        }

        private void WarnOnce(string key, string message)
        {
            if (_warnedIds.Add(key)) _warn(message);
        }

        /// <summary>
        /// Log the summary and failures. At a type check, also log which types resolved at that point.
        /// </summary>
        internal void Log(string typeCheckPoint = null, IEnumerable<EntryResult> checkedEntries = null)
        {
            try
            {
                _info(Report.SummaryLine() + (ReportPath != null ? " | report " + ReportPath : ""));
                if (typeCheckPoint != null)
                {
                    foreach (EntryResult r in checkedEntries ?? Report.Results)
                    {
                        if (r.Entry is TypeDependency type && r.Outcome == EntryOutcome.Ok)
                            _info($"Volund: {type.Id} resolved at {typeCheckPoint} ({type.DeclaringType}).");
                    }
                }
                foreach (EntryResult r in Report.Results.Where(r => r.IsFailure))
                {
                    string needs = string.Join(", ", r.Entry.Needs.Select(n => $"{n.Service.Id} ({n.Kind.ToString().ToLowerInvariant()})"));
                    WarnOnce("entry:" + r.Entry.Id, $"Volund: {r.Entry.Id} {EntryOutcomes.Name(r.Outcome)} in game {Report.Game.Version ?? "unknown"}: {r.Entry.Target}; " +
                          $"expected {r.Entry.Expected}; found {r.Found ?? "nothing"}. {r.Detail} Needed by {needs}. Declared at {r.Entry.DeclaredAt}.");
                }
                foreach (ServiceStatus s in Report.Services.Where(s => s.State != ServiceState.Available))
                    WarnOnce("service:" + s.Service + ":" + s.State, "Volund: " + s.Summary);
            }
            catch (Exception e)
            {
                _warn("Volund: logging the self-check failed: " + e.Message);
            }
        }
    }
}
