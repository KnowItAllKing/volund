using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Volund.Checking;
using Volund.Registry;

namespace Volund.Check
{
    /// <summary>
    /// Runs every registry entry against assembly files: the same <see cref="EntryChecker"/> as the in-game
    /// self-check, plus body fingerprints compared with the baseline. Pure function of its inputs; the CLI decides
    /// what to print and where to write.
    /// </summary>
    internal static class OfflineChecker
    {
        internal static CheckReport Run(Catalog catalog, CecilView view, Baseline baseline, string baselinePath, string role = "client")
        {
            var report = new CheckReport
            {
                Mode = "offline",
                Role = role,
                ServiceDefinitions = catalog.Services.ToList(),
                BaselinePath = baselinePath,
                BaselineGame = baseline?.Game,
                Game = Identify(catalog, view),
            };
            foreach (Dependency d in catalog.Entries)
            {
                EntryResult r = EntryChecker.Check(d, view, CheckMode.Offline);
                if (d is MethodDependency && r.Outcome == EntryOutcome.Ok && r.Native is MethodDefinition md)
                {
                    MethodFingerprint before = null;
                    bool recorded = baseline?.Methods.TryGetValue(d.Id, out before) == true;
                    r.Body = Fingerprint.Compare(before, Fingerprint.Of(md), recorded);
                }
                else if (d is FieldDependency { FingerprintConstant: true } && r.Native is FieldDefinition field)
                {
                    MethodFingerprint before = null;
                    bool recorded = baseline?.Methods.TryGetValue(d.Id, out before) == true;
                    string literal = field.HasConstant ? System.FormattableString.Invariant($"{field.FullName}={field.Constant}") : null;
                    var current = literal == null ? null : new MethodFingerprint
                    {
                        Hash = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(literal))).ToLowerInvariant(),
                        References = new List<string> { literal }
                    };
                    r.Body = Fingerprint.Compare(before, current, recorded);
                }
                report.Results.Add(r);
            }
            report.Services = ServiceStatusRules.Follow(ServiceStatusRules.EvaluateAll(catalog.Services, report.Results), catalog.Links);
            return report;
        }

        /// <summary>The identity of the game the view points at: version (if readable) and every referenced assembly.</summary>
        internal static GameIdentity Identify(Catalog catalog, CecilView view)
        {
            var game = new GameIdentity { Source = view.Directory };
            IEnumerable<string> names = catalog.Entries.OfType<AssemblyTypeTarget>().Select(t => t.Assembly)
                .Concat(catalog.Entries.OfType<NamedKeyDependency>().Where(k => k.LandmarkAssembly != null).Select(k => k.LandmarkAssembly))
                .Distinct().OrderBy(n => n, System.StringComparer.Ordinal);
            foreach (string name in names)
            {
                AssemblyIdentity id = view.Identity(name);
                if (id != null) game.Assemblies.Add(id);
            }
            game.Version = names.Select(view.GameVersion).FirstOrDefault(v => v != null);
            return game;
        }

        /// <summary>A baseline holding the current fingerprint of every method entry that checks out.</summary>
        internal static Baseline MakeBaseline(CheckReport report)
        {
            var b = new Baseline { Game = new GameIdentity { Version = report.Game.Version, Assemblies = report.Game.Assemblies } };
            foreach (EntryResult r in report.Results)
                if (r.Body != null) b.Methods[r.Entry.Id] = r.Body.Current;
            return b;
        }
    }
}
