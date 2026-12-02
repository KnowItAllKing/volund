using System;
using System.Collections.Generic;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// Per-frame observers that run from the plugin's load on every role, outside any scenario: for what happens before
    /// a scenario can run (a world loading, a dedicated server before its first client). Register with
    /// <see cref="Registrar.EveryFrame"/>. A watcher that throws is logged once and removed.
    /// </summary>
    internal static class Watchers
    {
        private static readonly List<(string What, Action Tick)> s_watchers = new List<(string, Action)>();

        internal static void Add(string what, Action tick) => s_watchers.Add((what, tick));

        internal static void Tick()
        {
            for (int i = 0; i < s_watchers.Count; i++)
            {
                try { s_watchers[i].Tick(); }
                catch (Exception e)
                {
                    ScenarioPlugin.Log?.LogError($"watcher '{s_watchers[i].What}' threw {e.GetType().Name}: {e.Message}; removed");
                    s_watchers.RemoveAt(i--);
                }
            }
        }
    }
}
