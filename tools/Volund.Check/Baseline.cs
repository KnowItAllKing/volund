using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Volund.Checking;

namespace Volund.Check
{
    /// <summary>
    /// The committed body-fingerprint baseline (<c>src/Volund/Registry/baseline.json</c>): for each method entry, the
    /// fingerprint of its body in the last game build that was checked and blessed, plus that build's identity.
    /// Written only by <c>--update-baseline</c>, deliberately.
    /// </summary>
    internal sealed class Baseline
    {
        internal const int Schema = 1;

        internal GameIdentity Game = new GameIdentity();
        internal SortedDictionary<string, MethodFingerprint> Methods = new SortedDictionary<string, MethodFingerprint>(System.StringComparer.Ordinal);

        /// <summary>Loads a baseline; null when the file does not exist. Throws on a malformed file.</summary>
        internal static Baseline Load(string path)
        {
            if (path == null || !File.Exists(path)) return null;
            JsonNode root = JsonNode.Parse(File.ReadAllText(path));
            var b = new Baseline();
            JsonNode game = root["game"];
            if (game != null)
            {
                b.Game.Version = (string)game["version"];
                foreach (JsonNode a in game["assemblies"]?.AsArray() ?? new JsonArray())
                    b.Game.Assemblies.Add(new AssemblyIdentity { Name = (string)a["name"], Mvid = (string)a["mvid"], Sha256 = (string)a["sha256"], FileVersion = (string)a["fileVersion"] });
            }
            foreach (KeyValuePair<string, JsonNode> kv in root["methods"]?.AsObject() ?? new JsonObject())
            {
                if ((string)kv.Value["status"] == "no-body")
                {
                    b.Methods.Add(kv.Key, null);
                    continue;
                }
                if (!System.Text.RegularExpressions.Regex.IsMatch((string)kv.Value["hash"] ?? "", "^[0-9a-f]{64}$"))
                    throw new InvalidDataException("Invalid method fingerprint for " + kv.Key);
                b.Methods[kv.Key] = new MethodFingerprint
                {
                    Hash = (string)kv.Value["hash"],
                    Instructions = (int)kv.Value["instructions"],
                    References = kv.Value["references"]?.AsArray().Select(x => (string)x).ToList() ?? new List<string>(),
                };
            }
            return b;
        }

        internal void Save(string path, string role = "client")
        {
            var assemblies = new JsonArray();
            foreach (AssemblyIdentity a in Game.Assemblies)
                assemblies.Add(new JsonObject { ["name"] = a.Name, ["mvid"] = a.Mvid, ["sha256"] = a.Sha256, ["fileVersion"] = a.FileVersion });
            var methods = new JsonObject();
            foreach (KeyValuePair<string, MethodFingerprint> kv in Methods)
                methods[kv.Key] = kv.Value == null ? new JsonObject { ["status"] = "no-body" } : new JsonObject
                {
                    ["hash"] = kv.Value.Hash,
                    ["instructions"] = kv.Value.Instructions,
                    ["references"] = new JsonArray(kv.Value.References.Select(r => (JsonNode)r).ToArray()),
                };
            var root = new JsonObject
            {
                ["schema"] = Schema,
                ["note"] = "Body fingerprints of Volund's method dependencies in the last blessed game build. " +
                           $"Refresh only with '{CheckReport.UpdateCommand(role)}' after reviewing body changes (docs/volund-update-runbook.md).",
                ["game"] = new JsonObject { ["version"] = Game.Version, ["assemblies"] = assemblies },
                ["methods"] = methods,
            };
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
        }
    }
}
