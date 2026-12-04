using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Volund.Checking;

namespace Volund.Check
{
    internal sealed class Divergences
    {
        private readonly Dictionary<string, (string Client, string Server)> _reviewed = new();

        internal static Divergences Load(string path)
        {
            var result = new Divergences();
            foreach (JsonNode row in JsonNode.Parse(File.ReadAllText(path)).AsArray())
            {
                string id = (string)row["id"];
                if (string.IsNullOrWhiteSpace((string)row["reason"]) ||
                    !DateOnly.TryParseExact((string)row["reviewDate"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    throw new InvalidDataException("Missing divergence review details for " + id);
                result._reviewed.Add(id, ((string)row["client"], (string)row["server"]));
            }
            return result;
        }

        internal void Check(Baseline client, CheckReport server, TextWriter output)
        {
            var seen = new HashSet<string>();
            foreach (EntryResult entry in server.Results.Where(r => r.Body != null))
            {
                string id = entry.Entry.Id;
                seen.Add(id);
                bool recorded = client.Methods.TryGetValue(id, out MethodFingerprint fingerprint);
                string a = fingerprint?.Hash ?? "no-body";
                string b = entry.Body.Current?.Hash ?? "no-body";
                bool listed = _reviewed.TryGetValue(id, out var pair);
                if (recorded && a == b)
                {
                    if (listed)
                    {
                        server.VanishedDifferences.Add(id);
                        output.WriteLine($"Remove vanished divergence {id}.");
                    }
                }
                else if (!recorded || !listed || pair != (a, b))
                {
                    server.UnreviewedDifferences.Add(id);
                    output.WriteLine($"Unreviewed divergence {id}: client {(recorded ? a : "missing")}, server {b}");
                }
            }
            foreach (string id in _reviewed.Keys.Except(seen))
            {
                server.ObsoleteDifferences.Add(id);
                output.WriteLine($"Review obsolete divergence {id}: no resolved server method.");
            }
        }
    }
}
