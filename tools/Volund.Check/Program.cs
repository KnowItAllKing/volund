using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Volund.Checking;
using Volund.Registry;

namespace Volund.Check
{
    /// <summary>
    /// Command line. Exit codes (also in docs/volund-update-runbook.md):
    ///   0 everything verifiable is ok;
    ///   1 something moved (an entry is missing or changed) or coverage found a violation;
    ///   2 usage or tool error (bad arguments, unreadable files, invalid registry);
    ///   3 structure ok but method bodies changed since the baseline (review needed);
    ///   4 release guard: the plugin GUID is still the placeholder.
    /// </summary>
    internal static class Program
    {
        internal const string Usage =
@"volund-check: check Volund's game dependencies without running the game.

Usage:
  volund-check [check] --assemblies <Managed dir> [--role client|server] [--baseline <file>] [--json <file>] [--update-baseline] [--quiet]
      Check every registry entry against the game assemblies in <Managed dir>.
      --baseline         body-fingerprint baseline (default: the selected role’s baseline under src/Volund/Registry)
      --json             also write the JSON report to <file>
      --update-baseline  bless the current method bodies as the new baseline (refused while anything is broken)
      --quiet            print only the summary line
  volund-check compare-live --report <volund-selfcheck.json>
      Compare the live role and module version IDs with the reviewed build.
  volund-check coverage --volund <Volund.dll> --assemblies <client Managed dir> --server-assemblies <server Managed dir> [--client-baseline <file>] [--server-baseline <file>] [--json <file>]
      Fail if the built Volund.dll touches game members or installs patches outside the registry, or if a service's
      code reaches a registry entry that neither it nor a service it requires lists (see reach).
  volund-check reach --volund <Volund.dll> [--json <file>]
      Print each service's registry reach derived from the built Volund.dll, and every entry reached but not required.
  volund-check release-guard --volund <Volund.dll> [--testing <Volund.Testing.dll>] [--scan <staging-root> [--json <scanned.json>]]
      Check the plugin GUID and release DLLs. With --scan, also check every staged DLL recursively.
      Test-only files (the in-game test harness, scenario plugins) and references to them are refused.
      --json records the relative path and SHA-256 of the bytes scanned for packaging.
  volund-check list [--json <file>]
      List every registry entry (id, kind, services, target, expected, declaration).

Exit codes: 0 ok, 1 something moved / violation, 2 usage or tool error, 3 bodies changed (review), 4 placeholder id.";

        internal static int Main(string[] args) => Guarded(() => Run(args, Console.Out, Console.Error), Console.Error);

        internal static int Guarded(Func<int> run, TextWriter error)
        {
            try
            {
                return run();
            }
            catch (Exception e)
            {
                // Usage errors return through Fail; anything thrown here is a checker defect, so keep its stack trace.
                error.WriteLine("volund-check: unexpected error: " + e);
                return CheckReport.ExitUsage;
            }
        }

        internal static int Run(string[] args, TextWriter output, TextWriter error, Catalog catalog = null)
        {
            var list = new List<string>(args);
            string command = list.Count > 0 && !list[0].StartsWith("-") ? list[0] : "check";
            if (list.Count > 0 && list[0] == command) list.RemoveAt(0);
            var opts = new Dictionary<string, string>();
            var flags = new HashSet<string>();
            for (int i = 0; i < list.Count; i++)
            {
                string a = list[i];
                if (a == "-h" || a == "--help")
                {
                    output.WriteLine(Usage);
                    return CheckReport.ExitOk;
                }
                if (a == "--update-baseline" || a == "--quiet") flags.Add(a);
                else if (a is "--role" or "--assemblies" or "--baseline" or "--json" or "--report" or "--volund"
                    or "--client-baseline" or "--server-baseline" or "--server-assemblies" or "--testing" or "--scan")
                {
                    if (++i >= list.Count || list[i].StartsWith("--")) return Fail(error, $"missing value for {a}.");
                    if (!opts.TryAdd(a, list[i])) return Fail(error, $"duplicate option {a}.");
                }
                else return Fail(error, $"unexpected argument '{a}'.");
            }

            try
            {
                catalog = catalog ?? Catalog.Main;
            }
            catch (Exception e)
            {
                return Fail(error, e.Message, usage: false);
            }

            switch (command)
            {
                case "check": return Check(opts, flags, catalog, output, error);
                case "compare-live":
                    if (!opts.TryGetValue("--report", out string path)) return Fail(error, "--report <file> is required.");
                    return LiveComparison.Run(path, output);
                case "coverage": return CoverageCommand(opts, catalog, output, error);
                case "release-guard": return ReleaseGuardCommand(opts, output, error);
                case "list": return ListCommand(opts, catalog, output);
                case "reach": return ReachCommand(opts, catalog, output, error);
                default: return Fail(error, $"unknown command '{command}'.");
            }
        }

        private static int Fail(TextWriter error, string message, bool usage = true)
        {
            error.WriteLine("volund-check: " + message);
            if (usage) error.WriteLine(Usage);
            return CheckReport.ExitUsage;
        }

        private static int Check(Dictionary<string, string> opts, HashSet<string> flags, Catalog catalog, TextWriter output, TextWriter error)
        {
            if (!opts.TryGetValue("--assemblies", out string dir)) return Fail(error, "--assemblies <Managed dir> is required.");
            if (!Directory.Exists(dir)) return Fail(error, $"assemblies folder '{dir}' does not exist.", usage: false);
            string role = opts.GetValueOrDefault("--role", "client");
            if (role != "server" && role != "client") return Fail(error, "--role must be client or server.");
            string baselinePath = opts.TryGetValue("--baseline", out string bp) ? bp : DefaultBaseline(role);
            if (baselinePath == null) return Fail(error, "no baseline path; pass --baseline <file>.", usage: false);
            string other = DefaultBaseline(role == "client" ? "server" : "client");
            if (other != null && flags.Contains("--update-baseline") && Path.GetFullPath(baselinePath) == other)
                return Fail(error, "cannot update the other role's baseline.", usage: false);
            opts.TryGetValue("--json", out string jsonPath);

            Baseline baseline;
            try
            {
                baseline = Baseline.Load(baselinePath);
            }
            catch (Exception e)
            {
                return Fail(error, $"baseline '{baselinePath}' is unreadable: {e.Message}", usage: false);
            }

            using var view = new CecilView(Path.GetFullPath(dir));
            CheckReport report = OfflineChecker.Run(catalog, view, baseline, baselinePath, role);
            report.ReportPath = jsonPath;

            string registry = Path.GetDirectoryName(Path.GetFullPath(baselinePath));
            if (flags.Contains("--update-baseline"))
            {
                // Each role's baseline must be blessed from that role's build: refuse the build the other role recorded.
                string refusal = OtherRolesBuild(role, report.Game, Baseline.Load(Path.Combine(registry,
                    role == "client" ? "baseline.server.json" : "baseline.json")));
                if (refusal != null) return Fail(error, refusal, usage: false);
            }
            if (role == "server")
            {
                var client = Baseline.Load(Path.Combine(registry, "baseline.json"));
                if (client == null) return Fail(error, "client baseline missing for divergence review.", usage: false);
                try
                {
                    var differences = Divergences.Load(Path.Combine(registry, "baseline.divergence.json"));
                    differences.Check(client, report, output);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException)
                {
                    return Fail(error, $"cannot read divergence reviews: {e.Message}", usage: false);
                }
                if (flags.Contains("--update-baseline"))
                {
                    if (report.VanishedDifferences.Count != 0 && report.UnreviewedDifferences.Count == 0)
                        return Fail(error, "server update refused: verify the server build and review vanished divergences first.", usage: false);
                }
            }

            if (flags.Contains("--update-baseline"))
            {
                if (report.UnreviewedDifferences.Count != 0)
                {
                    WriteOutputs(report, jsonPath, flags, output);
                    return report.ExitCode;
                }
                if (report.AnyFailure)
                {
                    WriteOutputs(report, jsonPath, flags, output);
                    error.WriteLine("volund-check: refusing to update the baseline while entries are missing or changed; fix the registry first.");
                    return CheckReport.ExitBroken;
                }
                OfflineChecker.MakeBaseline(report).Save(baselinePath, role);
                // Re-run against the new baseline so the printed report shows the blessed state.
                report = OfflineChecker.Run(catalog, view, Baseline.Load(baselinePath), baselinePath, role);
                report.ReportPath = jsonPath;
                output.WriteLine($"volund-check: baseline written to {baselinePath} ({report.Results.Count(r => r.Body?.Current != null)} fingerprints, game {report.Game.Version ?? "unknown"}).");
            }

            WriteOutputs(report, jsonPath, flags, output);
            return report.ExitCode;
        }

        /// <summary>A refusal when <paramref name="current"/>'s assembly_valheim is the build the other role's baseline
        /// records; null otherwise.</summary>
        internal static string OtherRolesBuild(string role, GameIdentity current, Baseline other)
        {
            var module = other?.Game.Assemblies.Find(a => a.Name == "assembly_valheim");
            if (module?.Mvid == null || !current.Assemblies.Any(a => a.Name == module.Name && a.Mvid == module.Mvid)) return null;
            return $"{role} update refused: assembly_valheim matches the {(role == "client" ? "server" : "client")} MVID.";
        }

        private static void WriteOutputs(CheckReport report, string jsonPath, HashSet<string> flags, TextWriter output)
        {
            if (jsonPath != null)
            {
                string d = Path.GetDirectoryName(Path.GetFullPath(jsonPath));
                if (!string.IsNullOrEmpty(d)) Directory.CreateDirectory(d);
                File.WriteAllText(jsonPath, report.ToJson());
            }
            output.Write(flags.Contains("--quiet") ? report.SummaryLine() + Environment.NewLine : report.ToText());
        }

        /// <summary>Walks up from the working directory to the repository's committed baseline.</summary>
        internal static string DefaultBaseline(string role = "client")
        {
            for (DirectoryInfo d = new DirectoryInfo(Directory.GetCurrentDirectory()); d != null; d = d.Parent)
            {
                string candidate = Path.Combine(d.FullName, "src", "Volund", "Registry", role == "server" ? "baseline.server.json" : "baseline.json");
                if (Directory.Exists(Path.Combine(d.FullName, "src", "Volund"))) return candidate;
            }
            return null;
        }

        private static int CoverageCommand(Dictionary<string, string> opts, Catalog catalog, TextWriter output, TextWriter error)
        {
            if (!opts.TryGetValue("--volund", out string dll)) return Fail(error, "--volund <Volund.dll> is required.");
            if (!File.Exists(dll)) return Fail(error, $"'{dll}' does not exist.", usage: false);
            foreach (string flag in new[] { "--assemblies", "--server-assemblies" })
            {
                if (!opts.TryGetValue(flag, out string directory)) return Fail(error, flag + " <Managed dir> is required for the ownership scan.");
                if (!File.Exists(Path.Combine(directory, "assembly_valheim.dll")))
                    return Fail(error, flag + " needs assembly_valheim.dll in " + directory, usage: false);
            }
            var violations = Coverage.Scan(dll, catalog, opts["--assemblies"], opts["--server-assemblies"]);
            // Each service's derived reach against its requirement list (and the services it requires).
            foreach (Reach.Finding f in Reach.Analyse(dll, catalog).Findings)
                violations.Add(new Coverage.Violation { Where = f.Service, What = f.Path == null ? f.Entry : f.Entry + " via " + f.Path,
                    Rule = f.Path == null ? "listed but never reached by the service's code" : "service reaches an entry it does not require", Declared = f.Entry });
            foreach (string role in new[] { "client", "server" })
            {
                string path = opts.GetValueOrDefault("--" + role + "-baseline", DefaultBaseline(role));
                Baseline baseline = Baseline.Load(path);
                foreach (var method in catalog.Entries.Where(d => d is MethodDependency || d is FieldDependency { FingerprintConstant: true }))
                    if (baseline?.Methods.ContainsKey(method.Id) != true)
                        violations.Add(new Coverage.Violation { Where = path, What = method.Id, Rule = "missing " + role + " baseline record" });
            }
            if (opts.TryGetValue("--json", out string jsonPath))
            {
                var w = new JsonWriter();
                w.BeginObject().Prop("schema", 1).Prop("mode", "coverage").Prop("volund", dll).Prop("violations", violations.Count);
                w.Name("items").BeginArray();
                foreach (Coverage.Violation v in violations)
                    w.BeginObject().Prop("where", v.Where).Prop("what", v.What).Prop("rule", v.Rule).Prop("declaredAs", v.Declared).EndObject();
                w.EndArray().EndObject();
                File.WriteAllText(jsonPath, w + "\n");
            }
            if (violations.Count == 0)
            {
                output.WriteLine($"volund-check coverage ok | {dll} reaches the game only through the registry, and every service requires what its code reaches");
                return CheckReport.ExitOk;
            }
            output.WriteLine($"volund-check coverage FAILED | {violations.Count} violation(s) in {dll}");
            foreach (Coverage.Violation v in violations)
                output.WriteLine($"  {v.Where}: {v.What} ({v.Rule}){(v.Declared != null ? " [declared as " + v.Declared + "]" : " [not declared]")}");
            return CheckReport.ExitBroken;
        }

        private static int ReachCommand(Dictionary<string, string> opts, Catalog catalog, TextWriter output, TextWriter error)
        {
            if (!opts.TryGetValue("--volund", out string dll)) return Fail(error, "--volund <Volund.dll> is required.");
            if (!File.Exists(dll)) return Fail(error, $"'{dll}' does not exist.", usage: false);
            Reach.Result result = Reach.Analyse(dll, catalog);
            foreach (Service service in catalog.Services)
            {
                var reached = result.Reached[service.Id];
                int declared = catalog.Entries.Count(e => e.Needs.Any(n => n.Service == service));
                output.WriteLine($"{service.Id}: {result.Roots[service.Id]} roots, {reached.Count} entries reached, {declared} declared");
                foreach (var (entry, path) in reached.OrderBy(p => p.Key, StringComparer.Ordinal))
                    output.WriteLine($"  reaches {entry} via {path}");
                foreach (string entry in result.Unreached[service.Id]) output.WriteLine($"  declared, not seen reached: {entry}");
            }
            foreach (Reach.Finding f in result.Findings) output.WriteLine("FINDING: " + f);
            if (opts.TryGetValue("--json", out string jsonPath))
            {
                var w = new JsonWriter();
                w.BeginObject().Prop("schema", 1).Prop("mode", "reach").Prop("volund", dll);
                w.Name("services").BeginArray();
                foreach (Service service in catalog.Services)
                    w.BeginObject().Prop("id", service.Id).Prop("roots", result.Roots[service.Id])
                        .Prop("reached", result.Reached[service.Id].Keys.OrderBy(k => k, StringComparer.Ordinal))
                        .Prop("declaredNotSeen", result.Unreached[service.Id]).EndObject();
                w.EndArray();
                w.Name("notRequired").BeginArray();
                foreach (Reach.Finding f in result.Findings) w.BeginObject().Prop("service", f.Service).Prop("entry", f.Entry).Prop("path", f.Path).EndObject();
                w.EndArray().EndObject();
                File.WriteAllText(jsonPath, w + "\n");
            }
            return result.Findings.Count == 0 ? CheckReport.ExitOk : CheckReport.ExitBroken;
        }

        private static int ReleaseGuardCommand(Dictionary<string, string> opts, TextWriter output, TextWriter error)
        {
            if (!opts.TryGetValue("--volund", out string dll)) return Fail(error, "--volund <Volund.dll> is required.");
            if (!File.Exists(dll)) return Fail(error, $"'{dll}' does not exist.", usage: false);
            string guid = ReleaseGuard.ReadGuid(dll);
            if (guid == null) return Fail(error, $"no [BepInPlugin] attribute found in '{dll}'.", usage: false);
            string refusal = ReleaseGuard.Evaluate(guid);
            if (refusal != null)
            {
                error.WriteLine("volund-check release-guard REFUSED | " + refusal);
                return CheckReport.ExitPlaceholder;
            }

            var paths = new List<string> { dll };
            if (opts.TryGetValue("--testing", out string testing)) paths.Add(testing);
            var libraries = paths.SelectMany(p => new[] { p, Path.Combine(Path.GetDirectoryName(p), "Volund.Contracts.dll") })
                .Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
            opts.TryGetValue("--json", out string manifest);
            opts.TryGetValue("--scan", out string root);
            if (manifest != null && root == null) return Fail(error, "--json requires --scan for release-guard.");
            var staged = new List<string>();
            if (root != null)
            {
                if (!Directory.Exists(root)) return Fail(error, $"staging directory '{root}' does not exist.", usage: false);
                foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    staged.Add(Path.GetFullPath(path));
                    if (Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                        libraries.Add(Path.GetFullPath(path));
                }
            }
            var scanned = new SortedDictionary<string, string>(StringComparer.Ordinal);
            bool refused = false;
            foreach (string file in staged)
            {
                string finding = TestAssemblyGuard.StagedFile(file);
                if (finding == null) continue;
                error.WriteLine($"volund-check release-guard REFUSED | {file} | {finding}");
                refused = true;
            }
            foreach (string library in libraries)
            {
                if (!File.Exists(library)) return Fail(error, $"missing release input '{library}'.", usage: false);
                byte[] bytes = File.ReadAllBytes(library);
                if (manifest != null)
                    scanned.Add(Path.GetRelativePath(root, library).Replace(Path.DirectorySeparatorChar, '/'), Convert.ToHexString(SHA256.HashData(bytes)));
                foreach (string finding in AssemblyLoadGuard.Scan(bytes).Concat(TestAssemblyGuard.Scan(bytes)))
                {
                    error.WriteLine($"volund-check release-guard REFUSED | {library} | {finding}");
                    refused = true;
                }
            }
            if (refused) return CheckReport.ExitBroken;
            if (manifest != null) File.WriteAllText(manifest, JsonSerializer.Serialize(scanned));
            output.WriteLine($"volund-check release-guard ok | plugin GUID '{guid}' | assembly-load scan passed ({libraries.Count} DLLs)");
            return CheckReport.ExitOk;
        }

        private static int ListCommand(Dictionary<string, string> opts, Catalog catalog, TextWriter output)
        {
            var w = new JsonWriter();
            w.BeginObject().Prop("schema", 1).Prop("mode", "list");
            w.Name("services").BeginArray();
            foreach (Service s in catalog.Services) w.BeginObject().Prop("id", s.Id).Prop("description", s.Description).EndObject();
            w.EndArray();
            w.Name("entries").BeginArray();
            foreach (Dependency d in catalog.Entries)
            {
                w.BeginObject().Prop("id", d.Id).Prop("kind", d.Kind.ToString()).Prop("requiredBy", d.RequiredBy.Select(s => s.Id))
                    .Prop("optionalFor", d.OptionalFor.Select(s => s.Id)).Prop("target", d.Target).Prop("expected", d.Expected)
                    .Prop("why", d.Why).Prop("declaredAt", d.DeclaredAt).Prop("handle", d.Handle);
                if (d is AssumptionDependency a) w.Prop("scenario", a.Scenario).Prop("watches", a.Watch.Select(x => x.Id));
                w.EndObject();
            }
            w.EndArray().EndObject();
            if (opts.TryGetValue("--json", out string jsonPath)) File.WriteAllText(jsonPath, w + "\n");
            else output.Write(w + "\n");
            return CheckReport.ExitOk;
        }
    }
}
