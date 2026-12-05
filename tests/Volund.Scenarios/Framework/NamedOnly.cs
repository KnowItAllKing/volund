using System;
using System.Collections.Generic;
using Bench.Harness;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// A gate for an explicit row that must run only when its exact name is selected. The bench also runs an explicit row
    /// when a selector part is a prefix of its name at least as long as its group (harness TestRegistry.cs:144-152), so
    /// "volund.server.channel" starts every explicit channel row.
    /// </summary>
    /// <remarks>
    /// The harness keeps the run's selector internal (harness HarnessMode.cs:56, StartupSelector) and TestContext does not
    /// carry it. The one place a scenario can read it is the game's command line, where scripts/game-test.sh passes it as
    /// <c>--bench-test &lt;selector&gt;</c> (bench scripts/game-test.sh:149; harness Bench.Harness.Logic/HarnessArgs.cs:119-140,
    /// a missing value meaning "all"). A console run (bench_test in a --bench-dev session) leaves no selector there, so a
    /// gated row skips in such a run.
    /// </remarks>
    public static class NamedOnly
    {
        private const string TestArgument = "--bench-test";

        /// <summary>
        /// The plain parts of the --bench-test selector in <paramref name="args"/>: split at commas and trimmed, order parts
        /// left out, as the harness's RunOrder.Parse splits them (Bench.Harness.Logic/RunOrder.cs:46-86). Null when the
        /// arguments carry no --bench-test.
        /// </summary>
        public static List<string> StartupParts(IReadOnlyList<string> args)
        {
            for (int i = 0; args != null && i < args.Count; i++)
            {
                if (args[i] != TestArgument) continue;
                bool hasValue = i + 1 < args.Count && args[i + 1] != null && !args[i + 1].StartsWith("-", StringComparison.Ordinal);
                string selector = hasValue ? args[i + 1] : "all";
                var parts = new List<string>();
                foreach (var raw in selector.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string part = raw.Trim();
                    if (part.Length > 0 && !part.StartsWith("order:", StringComparison.Ordinal)) parts.Add(part);
                }
                return parts;
            }
            return null;
        }

        /// <summary>
        /// True when this game's --bench-test selector names <paramref name="row"/> exactly; otherwise records a skip that
        /// says how the row was started and how to run it, and gives false.
        /// </summary>
        public static bool Require(TestContext ctx, string row)
        {
            var parts = StartupParts(Environment.GetCommandLineArgs());
            if (parts != null && parts.Contains(row)) return true;
            string how = parts == null
                ? "this run's selector is not on the command line (a console run)"
                : $"this run's selector '{string.Join(",", parts)}' reaches it by a group prefix";
            ctx.Skip($"runs only when named exactly (--bench-test {row}); {how}");
            return false;
        }
    }
}
