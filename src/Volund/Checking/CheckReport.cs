using System.Collections.Generic;
using System.Linq;
using System.Text;
using Volund.Registry;

namespace Volund.Checking
{
    /// <summary>How a method's body compares with the committed baseline (offline checker only).</summary>
    internal enum BodyStatus
    {
        /// <summary>Same fingerprint as the baseline.</summary>
        Unchanged,
        /// <summary>The signature matches but the code differs: behaviour may have moved.</summary>
        Changed,
        /// <summary>The baseline has no fingerprint for this entry (new entry, or baseline not refreshed).</summary>
        NoBaseline,
        /// <summary>The method has no IL body (abstract or external).</summary>
        NoBody,
    }

    /// <summary>A normalised fingerprint of a method body: a hash plus the members it references.</summary>
    internal sealed class MethodFingerprint
    {
        internal string Hash;
        internal int Instructions;
        /// <summary>Sorted, distinct members the body calls or reads/writes, in canonical spelling.</summary>
        internal List<string> References = new List<string>();
    }

    internal sealed class BodyComparison
    {
        internal BodyStatus Status;
        internal MethodFingerprint Baseline;
        internal MethodFingerprint Current;
        internal List<string> ReferencesAdded = new List<string>();
        internal List<string> ReferencesRemoved = new List<string>();

        internal string StatusName
        {
            get
            {
                switch (Status)
                {
                    case BodyStatus.Unchanged: return "unchanged";
                    case BodyStatus.Changed: return "changed";
                    case BodyStatus.NoBaseline: return "no-baseline";
                    default: return "no-body";
                }
            }
        }
    }

    /// <summary>Identity of one assembly a check ran against.</summary>
    internal sealed class AssemblyIdentity
    {
        internal string Name;
        internal string Mvid;
        internal string Sha256; // Optional in schema 1. Only the offline checker hashes assembly files.
        internal string FileVersion;
    }

    /// <summary>Which game the check ran against.</summary>
    internal sealed class GameIdentity
    {
        /// <summary>Game version, e.g. <c>1.0.31</c>; null when it could not be read.</summary>
        internal string Version;
        /// <summary>Engine version, when known (runtime only).</summary>
        internal string Unity;
        /// <summary>Where the assemblies came from (offline: the Managed folder).</summary>
        internal string Source;
        internal List<AssemblyIdentity> Assemblies = new List<AssemblyIdentity>();
    }

    /// <summary>An assumption whose scenario should be re-run, and why.</summary>
    internal sealed class Recheck
    {
        internal string AssumptionId;
        internal string Scenario;
        internal string Statement;
        internal List<string> Because = new List<string>();
    }

    /// <summary>
    /// The outcome of one check run (runtime self-check or offline checker), with the renderers for the summary
    /// line, the human report and the JSON report. Both checks produce the same JSON shape (<see cref="SchemaVersion"/>).
    /// </summary>
    internal sealed class CheckReport
    {
        internal const int SchemaVersion = 1;

        /// <summary>Exit codes of the offline checker. Documented in docs/volund-update-runbook.md.</summary>
        internal const int ExitOk = 0, ExitBroken = 1, ExitUsage = 2, ExitBodyChanged = 3, ExitPlaceholder = 4;

        internal string Mode; // "runtime" or "offline"
        internal string VolundVersion = PluginIdentity.Version;
        internal string PluginGuid = PluginIdentity.Guid;
        internal GameIdentity Game = new GameIdentity();
        internal List<EntryResult> Results = new List<EntryResult>();
        internal List<ServiceStatus> Services = new List<ServiceStatus>();
        internal List<Service> ServiceDefinitions = new List<Service>();
        internal string BaselinePath;
        internal GameIdentity BaselineGame;
        internal string Role;
        internal string ReportPath;
        internal long PeerRateDrops, RelayDrops, SuppressedWarnings, QueueRefusals, KeptDrops, KeptSent, LibraryKeptDrops, LibraryKeptSent;
        internal List<string> VanishedDifferences = new List<string>();
        internal List<string> ObsoleteDifferences = new List<string>();
        internal List<string> UnreviewedDifferences = new List<string>();

        internal int Count(EntryOutcome o) => Results.Count(r => r.Outcome == o);
        internal int BodyChangedCount => Results.Count(r => r.Body != null && r.Body.Status == BodyStatus.Changed);
        internal int NoBaselineCount => Results.Count(r => r.Body != null && r.Body.Status == BodyStatus.NoBaseline);
        internal bool AnyFailure => Results.Any(r => r.IsFailure);

        /// <summary>0 all verifiable entries ok; 1 something missing/changed; 3 only method bodies changed.</summary>
        // A divergence review that no longer matches anything (vanished) means one baseline was blessed from the wrong
        // build or a review is stale; either needs a person, like an unreviewed one.
        private bool NeedsReview => BodyChangedCount > 0 || UnreviewedDifferences.Count > 0 || VanishedDifferences.Count > 0;
        internal int ExitCode => AnyFailure ? ExitBroken : NeedsReview ? ExitBodyChanged : ExitOk;

        internal string Verdict => AnyFailure ? "broken" : NeedsReview ? "review" : "ok";

        /// <summary>Assumptions to re-verify because an entry they watch failed or its body changed.</summary>
        internal List<Recheck> Rechecks()
        {
            var list = new List<Recheck>();
            foreach (EntryResult r in Results)
            {
                if (!(r.Entry is AssumptionDependency a)) continue;
                var rc = new Recheck { AssumptionId = a.Id, Scenario = a.Scenario, Statement = a.Statement };
                foreach (Dependency w in a.Watch)
                {
                    EntryResult wr = Results.FirstOrDefault(x => x.Entry == w);
                    if (wr == null) continue;
                    if (wr.IsFailure) rc.Because.Add($"{w.Id} {EntryOutcomes.Name(wr.Outcome)}");
                    else if (wr.Body != null && wr.Body.Status == BodyStatus.Changed) rc.Because.Add($"{w.Id} body changed");
                }
                if (rc.Because.Count > 0) list.Add(rc);
            }
            return list;
        }

        // ------------------------------------------------------------------ text

        internal string SummaryLine()
        {
            string game = Game.Version ?? "unknown";
            string services = string.Join(", ", Services.Select(s => $"{s.Service} {s.State.ToString().ToLowerInvariant()}"));
            var counts = new List<string> { $"ok {Count(EntryOutcome.Ok)}" };
            foreach (EntryOutcome o in new[] { EntryOutcome.Missing, EntryOutcome.Changed, EntryOutcome.Error, EntryOutcome.Deferred, EntryOutcome.NotApplicable, EntryOutcome.AwaitingScenario, EntryOutcome.UnverifiableOffline })
                if (Count(o) > 0) counts.Add($"{EntryOutcomes.Name(o)} {Count(o)}");
            if (Mode == "offline")
            {
                if (BodyChangedCount > 0) counts.Add($"body-changed {BodyChangedCount}");
                if (NoBaselineCount > 0) counts.Add($"no-baseline {NoBaselineCount}");
                if (UnreviewedDifferences.Count > 0) counts.Add($"unreviewed-divergence {UnreviewedDifferences.Count}");
                if (VanishedDifferences.Count > 0) counts.Add($"vanished-divergence {VanishedDifferences.Count}");
            }
            string head = Mode == "offline" ? $"volund-check {Verdict}" : "Volund self-check";
            if (Role != null) head += " | role " + Role;
            string line = $"{head} | Volund {VolundVersion} | game {game} | {Results.Count} entries: {string.Join(", ", counts)} | {services}";
            if (Mode == "runtime") line += $" | peerQueueRefusals {QueueRefusals}, peerKeptDrops {KeptDrops} (library {LibraryKeptDrops}, channels {KeptDrops - LibraryKeptDrops}), " +
                $"peerKeptSent {KeptSent} (library {LibraryKeptSent}, channels {KeptSent - LibraryKeptSent})";
            return line;
        }

        internal string ToText()
        {
            var sb = new StringBuilder();
            sb.AppendLine(SummaryLine());
            sb.AppendLine($"Game: {Game.Version ?? "unknown"}{(Game.Unity != null ? ", Unity " + Game.Unity : "")}{(Game.Source != null ? ", from " + Game.Source : "")}");
            foreach (AssemblyIdentity a in Game.Assemblies)
                sb.AppendLine($"  {a.Name}: mvid {a.Mvid}{(a.Sha256 != null ? ", sha256 " + a.Sha256.Substring(0, 16) + "..." : "")}");
            if (BaselinePath != null)
                sb.AppendLine($"Baseline: {BaselinePath}" + (BaselineGame != null ? $" (game {BaselineGame.Version ?? "unknown"})" : " (absent)"));
            sb.AppendLine();
            foreach (Service svc in ServiceDefinitions)
            {
                ServiceStatus st = Services.FirstOrDefault(s => s.Service == svc.Id);
                sb.AppendLine($"[{svc.Id}] {st?.State.ToString().ToUpperInvariant()}: {svc.Description}");
                foreach (EntryResult r in Results.Where(r => r.Entry.Needs.Any(n => n.Service == svc)))
                {
                    if (r.Outcome == EntryOutcome.Ok && (r.Body == null || r.Body.Status != BodyStatus.Changed)) continue;
                    if (r.Outcome == EntryOutcome.UnverifiableOffline || r.Outcome == EntryOutcome.Deferred || r.Outcome == EntryOutcome.AwaitingScenario) continue;
                    AppendEntry(sb, r, svc);
                }
                int quiet = Results.Count(r => r.Entry.Needs.Any(n => n.Service == svc) && r.Outcome == EntryOutcome.Ok && (r.Body == null || r.Body.Status != BodyStatus.Changed));
                int noBaseline = Results.Count(r => r.Entry.Needs.Any(n => n.Service == svc) && r.Body?.Status == BodyStatus.NoBaseline);
                int waiting = Results.Count(r => r.Entry.Needs.Any(n => n.Service == svc) && (r.Outcome == EntryOutcome.UnverifiableOffline || r.Outcome == EntryOutcome.Deferred || r.Outcome == EntryOutcome.AwaitingScenario));
                sb.AppendLine($"  {quiet} ok" + (waiting > 0 ? $", {waiting} {(Mode == "offline" ? "only checkable in game" : "checked later in game")}" : "") +
                              (noBaseline > 0 ? $"; {noBaseline} method bodies have no baseline fingerprint (see the JSON; bless with {UpdateCommand(Role)})" : ""));
            }
            List<Recheck> rechecks = Rechecks();
            if (rechecks.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Scenarios to re-run:");
                foreach (Recheck rc in rechecks)
                    sb.AppendLine($"  {rc.Scenario} (assumption {rc.AssumptionId}; because {string.Join(", ", rc.Because)})");
            }
            if (ReportPath != null)
            {
                sb.AppendLine();
                sb.AppendLine("JSON report: " + ReportPath);
            }
            return sb.ToString();
        }

        private void AppendEntry(StringBuilder sb, EntryResult r, Service svc)
        {
            Need need = r.Entry.Needs.First(n => n.Service == svc);
            string label = r.IsFailure ? EntryOutcomes.Name(r.Outcome).ToUpperInvariant() : r.Body?.Status == BodyStatus.Changed ? "BODY CHANGED" : r.Body?.Status == BodyStatus.NoBaseline ? "NO BASELINE" : EntryOutcomes.Name(r.Outcome);
            sb.AppendLine($"  {label} {r.Entry.Id} ({need.Kind.ToString().ToLowerInvariant()}) {r.Entry.Target}");
            sb.AppendLine($"      expected: {r.Entry.Expected}");
            if (r.IsFailure) sb.AppendLine($"      found:    {r.Found ?? "nothing"}");
            if (r.Detail != null && r.IsFailure) sb.AppendLine($"      detail:   {r.Detail}");
            if (r.Body != null && r.Body.Status == BodyStatus.Changed)
            {
                sb.AppendLine($"      body:     {r.Body.Baseline?.Instructions.ToString() ?? "no body"} -> {r.Body.Current?.Instructions.ToString() ?? "no body"} instructions");
                foreach (string a in r.Body.ReferencesAdded) sb.AppendLine($"        + {a}");
                foreach (string a in r.Body.ReferencesRemoved) sb.AppendLine($"        - {a}");
            }
            sb.AppendLine($"      declared: {r.Entry.DeclaredAt} as {r.Entry.Handle}");
            sb.AppendLine($"      why:      {r.Entry.Why}");
            string fix = FixHint(r);
            if (fix != null) sb.AppendLine($"      fix:      {fix}");
        }

        /// <summary>What a maintainer should do about this result, or null when nothing.</summary>
        internal static string UpdateCommand(string role) => role == "server"
            ? "scripts/volund-check.sh --role server --update-baseline"
            : "scripts/volund-check.sh --update-baseline";

        private string FixHint(EntryResult r)
        {
            Dependency d = r.Entry;
            if (r.IsFailure)
            {
                switch (d)
                {
                    case MemberDependency m:
                        return $"Find where {m.DeclaringType}.{m.Name} went in the new game (see candidates; search the decompiled source). " +
                               $"If it was renamed or its signature changed, update the declaration at {d.DeclaredAt}, then every user of {d.Handle} " +
                               "(grep for it, including hook methods bound to it), rebuild and re-run the check. If the game dropped it, " +
                               "make the need optional or remove the feature that uses it, and note it in the changelog.";
                    case NamedKeyDependency k:
                        return $"Find the name's replacement in {k.LandmarkType ?? "the game's data"} and update the key at {d.DeclaredAt}; " +
                               "the in-game probe confirms it when a player spawns or a world loads.";
                    default:
                        return $"Inspect the declaration at {d.DeclaredAt}.";
                }
            }
            if (r.Body != null && r.Body.Status == BodyStatus.Changed)
                return "Signature unchanged but the code differs. Read the new body around the added/removed references, " +
                       "re-run the scenarios listed for the assumptions that watch this entry, and if behaviour still matches, " +
                       $"bless it with '{UpdateCommand(Role)}'.";
            if (r.Body != null && r.Body.Status == BodyStatus.NoBaseline)
                return $"No baseline fingerprint yet: run '{UpdateCommand(Role)}' once the entry is known good.";
            return null;
        }

        // ------------------------------------------------------------------ JSON

        internal string ToJson()
        {
            var w = new JsonWriter();
            w.BeginObject();
            w.Prop("schema", SchemaVersion);
            w.Prop("mode", Mode);
            if (Role != null) w.Prop("role", Role);
            w.Prop("verdict", Mode == "offline" ? Verdict : (AnyFailure ? "degraded" : "ok"));
            if (Mode == "offline") w.Prop("exitCode", ExitCode);
            w.Name("volund").BeginObject().Prop("version", VolundVersion).Prop("pluginGuid", PluginGuid).EndObject();
            w.Name("game");
            WriteGame(w, Game);
            if (Mode == "runtime") w.Prop("peerRateDrops", PeerRateDrops).Prop("peerRelayDrops", RelayDrops).Prop("peerWarningsSuppressed", SuppressedWarnings)
                .Prop("peerQueueRefusals", QueueRefusals).Prop("peerKeptDrops", KeptDrops).Prop("peerKeptSent", KeptSent)
                .Prop("peerKeptDropsLibrary", LibraryKeptDrops).Prop("peerKeptDropsChannels", KeptDrops - LibraryKeptDrops)
                .Prop("peerKeptSentLibrary", LibraryKeptSent).Prop("peerKeptSentChannels", KeptSent - LibraryKeptSent);
            if (Mode == "offline")
            {
                w.Name("baseline").BeginObject().Prop("path", BaselinePath).Prop("present", BaselineGame != null);
                if (BaselineGame != null)
                {
                    w.Name("game");
                    WriteGame(w, BaselineGame);
                }
                w.EndObject();
            }
            w.Name("summary").BeginObject();
            w.Prop("summaryLine", SummaryLine());
            w.Prop("entries", Results.Count);
            foreach (EntryOutcome o in new[] { EntryOutcome.Ok, EntryOutcome.Missing, EntryOutcome.Changed, EntryOutcome.Error, EntryOutcome.UnverifiableOffline, EntryOutcome.Deferred, EntryOutcome.NotApplicable, EntryOutcome.AwaitingScenario })
                w.Prop(Camel(EntryOutcomes.Name(o)), Count(o));
            w.Prop("bodyChanged", BodyChangedCount);
            if (Mode == "offline")
            {
                w.Prop("unreviewedDifferences", UnreviewedDifferences);
                w.Prop("vanishedDifferences", VanishedDifferences);
                w.Prop("obsoleteDifferences", ObsoleteDifferences);
            }
            w.Prop("noBaseline", NoBaselineCount);
            w.Prop("disabledServices", Services.Where(s => s.State == ServiceState.Disabled).Select(s => s.Service));
            w.Prop("degradedServices", Services.Where(s => s.State == ServiceState.Degraded).Select(s => s.Service));
            w.Prop("servicesToReview", ServicesToReview());
            w.EndObject();

            w.Name("services").BeginArray();
            foreach (Service svc in ServiceDefinitions)
            {
                ServiceStatus st = Services.FirstOrDefault(s => s.Service == svc.Id);
                w.BeginObject();
                w.Prop("id", svc.Id);
                w.Prop("state", st?.State.ToString().ToLowerInvariant());
                w.Prop("summary", st?.Summary);
                w.Prop("failedRequired", st?.Failures.Where(f => f.Required).Select(f => f.EntryId));
                w.Prop("failedOptional", st?.Failures.Where(f => !f.Required).Select(f => f.EntryId));
                w.Prop("bodyChanged", Results.Where(r => r.Body?.Status == BodyStatus.Changed && r.Entry.Needs.Any(n => n.Service == svc)).Select(r => r.Entry.Id));
                w.Prop("entries", Results.Where(r => r.Entry.Needs.Any(n => n.Service == svc)).Select(r => r.Entry.Id));
                w.EndObject();
            }
            w.EndArray();

            w.Name("rechecks").BeginArray();
            foreach (Recheck rc in Rechecks())
                w.BeginObject().Prop("assumption", rc.AssumptionId).Prop("scenario", rc.Scenario).Prop("statement", rc.Statement).Prop("because", rc.Because).EndObject();
            w.EndArray();

            w.Name("entries").BeginArray();
            foreach (EntryResult r in Results) WriteEntry(w, r);
            w.EndArray();
            w.EndObject();
            return w.ToString() + "\n";
        }

        /// <summary>Services that are usable but have entries whose bodies changed.</summary>
        internal List<string> ServicesToReview() =>
            ServiceDefinitions.Where(svc => Results.Any(r => r.Body?.Status == BodyStatus.Changed && r.Entry.Needs.Any(n => n.Service == svc)))
                .Select(s => s.Id).ToList();

        private static void WriteGame(JsonWriter w, GameIdentity g)
        {
            w.BeginObject();
            w.Prop("version", g.Version);
            if (g.Unity != null) w.Prop("unity", g.Unity);
            if (g.Source != null) w.Prop("source", g.Source);
            w.Name("assemblies").BeginArray();
            foreach (AssemblyIdentity a in g.Assemblies)
            {
                w.BeginObject().Prop("name", a.Name).Prop("mvid", a.Mvid);
                if (a.Sha256 != null) w.Prop("sha256", a.Sha256);
                if (a.FileVersion != null) w.Prop("fileVersion", a.FileVersion);
                w.EndObject();
            }
            w.EndArray();
            w.EndObject();
        }

        private void WriteEntry(JsonWriter w, EntryResult r)
        {
            Dependency d = r.Entry;
            w.BeginObject();
            w.Prop("id", d.Id);
            w.Prop("kind", Kebab(d.Kind.ToString()));
            w.Prop("status", EntryOutcomes.Name(r.Outcome));
            w.Prop("requiredBy", d.RequiredBy.Select(s => s.Id));
            w.Prop("optionalFor", d.OptionalFor.Select(s => s.Id));
            w.Prop("target", d.Target);
            w.Prop("expected", d.Expected);
            w.Prop("found", r.Found);
            w.Prop("detail", r.Detail);
            w.Prop("candidates", r.Candidates);
            w.Prop("why", d.Why);
            w.Prop("declaredAt", d.DeclaredAt);
            w.Prop("handle", d.Handle);
            if (d is AssumptionDependency a)
            {
                w.Prop("scenario", a.Scenario);
                w.Prop("watches", a.Watch.Select(x => x.Id));
            }
            if (r.Body != null)
            {
                w.Name("body").BeginObject();
                w.Prop("status", r.Body.StatusName);
                if (r.Body.Baseline != null) w.Prop("baselineHash", r.Body.Baseline.Hash).Prop("baselineInstructions", r.Body.Baseline.Instructions);
                if (r.Body.Current != null) w.Prop("currentHash", r.Body.Current.Hash).Prop("currentInstructions", r.Body.Current.Instructions);
                w.Prop("referencesAdded", r.Body.ReferencesAdded);
                w.Prop("referencesRemoved", r.Body.ReferencesRemoved);
                w.EndObject();
            }
            w.Prop("fix", FixHint(r));
            w.EndObject();
        }

        private static string Camel(string kebab)
        {
            var sb = new StringBuilder();
            bool up = false;
            foreach (char c in kebab)
            {
                if (c == '-') { up = true; continue; }
                sb.Append(up ? char.ToUpperInvariant(c) : c);
                up = false;
            }
            return sb.ToString();
        }

        private static string Kebab(string pascal)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < pascal.Length; i++)
            {
                if (i > 0 && char.IsUpper(pascal[i])) sb.Append('-');
                sb.Append(char.ToLowerInvariant(pascal[i]));
            }
            return sb.ToString();
        }
    }
}
