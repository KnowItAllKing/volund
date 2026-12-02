using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// Volund's runtime self-check report as a mod reads it: the JSON file at <see cref="Api.ReportPath"/>. Only the
    /// fields the gates name are read: the role, the summary counts, each service's state and each entry's status.
    /// </summary>
    public sealed class SelfCheckReport
    {
        public sealed class Entry
        {
            public string Id;
            public string Kind;
            public string Status;
            public string Detail;
        }

        public string Role { get; private set; }
        public string Mode { get; private set; }
        public string SummaryLine { get; private set; }
        public IReadOnlyDictionary<string, long> Summary { get; private set; }
        public IReadOnlyDictionary<string, string> Services { get; private set; }
        public IReadOnlyList<Entry> Entries { get; private set; }

        /// <summary>A summary count by its JSON name (entries, ok, missing, changed, error, deferred, notApplicable, awaitingScenario); -1 when absent.</summary>
        public long Count(string name) => Summary.TryGetValue(name, out long n) ? n : -1;

        public Entry Find(string id) => Entries.FirstOrDefault(e => e.Id == id);

        /// <summary>Reads the current report; null with <paramref name="problem"/> set when there is none or it is unreadable.</summary>
        public static SelfCheckReport Read(out string problem)
        {
            problem = null;
            string path = Api.ReportPath;
            if (path == null) { problem = "Volund has written no self-check report yet (Api.ReportPath is null)"; return null; }
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                problem = $"the self-check report could not be read: {e.GetType().Name}";
                return null;
            }
            try { return From(MiniJson.Parse(text)); }
            catch (Exception e) when (e is FormatException || e is InvalidCastException || e is KeyNotFoundException)
            {
                problem = $"the self-check report is not the expected JSON: {e.Message}";
                return null;
            }
        }

        private static SelfCheckReport From(object json)
        {
            var root = (Dictionary<string, object>)json;
            var summary = ((Dictionary<string, object>)root["summary"])
                .Where(kv => kv.Value is double)
                .ToDictionary(kv => kv.Key, kv => (long)(double)kv.Value, StringComparer.Ordinal);
            var services = ((List<object>)root["services"]).Cast<Dictionary<string, object>>()
                .ToDictionary(s => (string)s["id"], s => s.TryGetValue("state", out object st) ? st as string : null, StringComparer.Ordinal);
            var entries = ((List<object>)root["entries"]).Cast<Dictionary<string, object>>().Select(e => new Entry
            {
                Id = (string)e["id"],
                Kind = e.TryGetValue("kind", out object k) ? k as string : null,
                Status = e.TryGetValue("status", out object s) ? s as string : null,
                Detail = e.TryGetValue("detail", out object d) ? d as string : null,
            }).ToList();
            var line = ((Dictionary<string, object>)root["summary"]).TryGetValue("summaryLine", out object l) ? l as string : null;
            return new SelfCheckReport
            {
                Role = root.TryGetValue("role", out object role) ? role as string : null,
                Mode = root.TryGetValue("mode", out object mode) ? mode as string : null,
                SummaryLine = line,
                Summary = summary,
                Services = services,
                Entries = entries,
            };
        }

        /// <summary>The role named on Volund's latest "Volund self-check | role ..." line in this process's BepInEx log, or null.</summary>
        public static string RoleInLog(out string line)
        {
            line = LogFile.LastContaining("Volund self-check | role ");
            if (line == null) return null;
            int start = line.IndexOf("| role ", StringComparison.Ordinal) + "| role ".Length;
            int end = line.IndexOf(" |", start, StringComparison.Ordinal);
            return end < 0 ? null : line.Substring(start, end - start);
        }
    }
}
