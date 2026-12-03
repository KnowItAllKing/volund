using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Bench.Harness;
using BepInEx;
using BepInEx.Logging;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// The log lines written while a scenario runs, as BepInEx delivers them (any thread). Start it in a scenario's
    /// <see cref="Scope"/>: it stops listening when the scope closes.
    /// </summary>
    public sealed class LogCapture : ILogListener
    {
        private readonly Func<LogEventArgs, bool> keep;
        private readonly List<string> lines = new List<string>();
        private readonly object gate = new object();

        private LogCapture(Func<LogEventArgs, bool> keep) => this.keep = keep;

        /// <summary>Captures the lines <paramref name="keep"/> accepts until <paramref name="scope"/> closes.</summary>
        public static LogCapture Start(Scope scope, Func<LogEventArgs, bool> keep)
        {
            var capture = new LogCapture(keep);
            scope.Subscribe("log capture", () => Logger.Listeners.Add(capture), () => Logger.Listeners.Remove(capture));
            return capture;
        }

        /// <summary>Warnings and errors Volund logs (its BepInEx log source is its plugin name).</summary>
        public static LogCapture VolundProblems(Scope scope) => Start(scope, e =>
            e.Source?.SourceName == "Volund" && (e.Level & (LogLevel.Warning | LogLevel.Error | LogLevel.Fatal)) != 0);

        /// <summary>A copy of the lines captured so far, each as "Level: message".</summary>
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

    /// <summary>
    /// BepInEx's own log file of this process, read while the game writes it, for lines logged before this plugin loaded.
    /// The file is the one the harness names (<see cref="HarnessMode.LogFile"/>: BepInEx's own disk listener's file, which
    /// is LogOutput.log.1 when another process took LogOutput.log); never guessed. BepInEx flushes it on a timer, so a line
    /// can arrive a few seconds late: wait on it.
    /// </summary>
    public static class LogFile
    {
        /// <summary>The file's path relative to the profile folder, as scenarios name it in messages.</summary>
        public static string RelativePath => HarnessMode.LogFile ?? "the BepInEx log (the harness does not name it)";

        /// <summary>The file's lines, or null when the harness does not name it or it cannot be read.</summary>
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

        /// <summary>The last line containing <paramref name="text"/>, or null (also when the file cannot be read).</summary>
        public static string LastContaining(string text) => ReadLines()?.LastOrDefault(l => l.Contains(text));
    }
}
