using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Bench.Harness;
using BepInEx;
using BepInEx.Logging;

namespace Volund.Scenarios.Framework
{
    public sealed class LogCapture : ILogListener
    {
        private readonly Func<LogEventArgs, bool> keep;
        private readonly List<string> lines = new List<string>();
        private readonly object gate = new object();

        private LogCapture(Func<LogEventArgs, bool> keep) => this.keep = keep;

        public static LogCapture Start(Scope scope, Func<LogEventArgs, bool> keep)
        {
            var capture = new LogCapture(keep);
            scope.Subscribe("log capture", () => Logger.Listeners.Add(capture), () => Logger.Listeners.Remove(capture));
            return capture;
        }

        public static LogCapture VolundProblems(Scope scope) => Start(scope, e =>
            e.Source?.SourceName == "Volund" && (e.Level & (LogLevel.Warning | LogLevel.Error | LogLevel.Fatal)) != 0);

        public IReadOnlyList<string> Lines
        {
            get { lock (gate) return lines.ToList(); }
        }

        public void LogEvent(object sender, LogEventArgs eventArgs)
        {
            bool wanted;
            try { wanted = keep(eventArgs); }
            catch (Exception) { wanted = false; }
            if (!wanted) return;
            lock (gate) lines.Add($"{eventArgs.Level}: {eventArgs.Data}");
        }

        public void Dispose() { }
    }

    public static class ThrowWarnings
    {
        private const float RepeatSeconds = 60f, Slack = 5f;

        /// <summary>Volund writes a place's first throw at once and counts a repeat until a minute after that place's last line.</summary>
        public static IEnumerator One(TestContext ctx, LogCapture problems, string place)
        {
            if (problems.Lines.Count == 0) ctx.Log($"{place} threw in this game less than a minute ago; the row waits for its next line");
            yield return Waits.Until(ctx, () => problems.Lines.Count != 0, RepeatSeconds + Slack, $"Volund's warning of the throw in {place}");
            var lines = problems.Lines;
            var expected = new Regex(Regex.Escape(place) + @" threw (\d+ more times?, the last time )?InvalidOperationException");
            ctx.Assert(lines.Count == 1 && lines[0].StartsWith("Warning") && expected.IsMatch(lines[0]) && lines[0].Contains("the service stays on"),
                "exactly one Volund warning, of the throw, and no error: " + string.Join(" / ", lines));
        }
    }

    public static class LogFile
    {
        public static string RelativePath => HarnessMode.LogFile ?? "the BepInEx log (the harness does not name it)";

        public static List<string> ReadLines()
        {
            try
            {
                string relative = HarnessMode.LogFile;
                string profile = Directory.GetParent(Paths.BepInExRootPath)?.FullName;
                if (string.IsNullOrEmpty(relative) || string.IsNullOrEmpty(profile)) return null;
                string path = Path.Combine(profile, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path)) return null;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                {
                    var result = new List<string>();
                    string line;
                    while ((line = reader.ReadLine()) != null) result.Add(line);
                    return result;
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        public static string LastContaining(string text) => ReadLines()?.LastOrDefault(l => l.Contains(text));
    }
}
