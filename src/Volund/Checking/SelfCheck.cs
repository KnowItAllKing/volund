using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Checking
{
    internal sealed class SelfCheck
    {
        internal const double CounterWriteSeconds = 60;
        private double _nextCounterWrite = double.NegativeInfinity;
        private bool _countersUnwritten;
        private int _seenFaults = -1;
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

        internal string ReportPath { get; set; }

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

        internal void ApplyProbe(IEnumerable<EntryResult> probed, bool deferWrite = false)
        {
            try
            {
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

        internal void FlushPendingWrite()
        {
            if (_writePending) Write();
        }

        internal void PeerCounters(PeerChannelCounters counters, double now, bool final)
        {
            if (Report == null) return;
            var current = new PeerChannelCounters(Report.PeerRateDrops, Report.RelayDrops, Report.SuppressedWarnings, Report.QueueRefusals,
                Report.LibraryKeptSent, Report.LibraryKeptDrops, Report.KeptSent - Report.LibraryKeptSent, Report.KeptDrops - Report.LibraryKeptDrops);
            if (counters != current)
            {
                Report.PeerRateDrops = counters.RateDrops;
                Report.RelayDrops = counters.RelayDrops;
                Report.SuppressedWarnings = counters.WarningsSuppressed;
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
