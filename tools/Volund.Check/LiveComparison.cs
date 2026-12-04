using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using Volund.Checking;

namespace Volund.Check
{
    internal static class LiveComparison
    {
        internal static int Run(string path, TextWriter output)
        {
            JsonNode report = JsonNode.Parse(File.ReadAllText(path));
            string role = (string)report["role"];
            if ((string)report["mode"] != "runtime" || role is not ("client" or "host" or "dedicated server"))
            {
                output.WriteLine("compare-live: expected a runtime report with a client, host or dedicated server role.");
                return CheckReport.ExitBroken;
            }
            string baselinePath = Program.DefaultBaseline(role == "dedicated server" ? "server" : "client");
            if (baselinePath == null)
            {
                output.WriteLine("compare-live: run from the Volund checkout or use scripts/volund-check.sh.");
                return CheckReport.ExitUsage;
            }
            var baseline = Baseline.Load(baselinePath) ?? throw new FileNotFoundException("Missing baseline", baselinePath);
            var expected = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var assembly in baseline.Game.Assemblies) expected.Add(assembly.Name, Guid.Parse(assembly.Mvid));
            int count = expected.Count;
            bool matches = count > 0;
            foreach (var module in report["game"]?["assemblies"]?.AsArray() ?? new JsonArray())
            {
                string name = (string)module["name"] ?? "";
                if (!expected.Remove(name, out Guid reviewed) || !Guid.TryParse((string)module["mvid"], out Guid live) || live != reviewed)
                {
                    output.WriteLine($"compare-live: unexpected module {name} MVID {module["mvid"]} for {role}.");
                    matches = false;
                }
            }
            foreach (string missing in expected.Keys) output.WriteLine($"compare-live: missing module {missing}.");
            if (!matches || expected.Count != 0) return CheckReport.ExitBroken;
            output.WriteLine($"compare-live ok | role {role} | {count} module version IDs match");
            return CheckReport.ExitOk;
        }
    }
}
