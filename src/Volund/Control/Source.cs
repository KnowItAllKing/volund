using System;

namespace Volund
{
    /// <summary>
    /// Who is asking: the registering plugin's BepInEx GUID, a local name unique within that plugin, and a priority.
    /// Every exclusive decision in Volund ranks sources the same way, independent of registration or load order:
    /// higher <see cref="Priority"/> wins; on equal priority the ordinally smaller <see cref="PluginGuid"/> wins, then
    /// the ordinally smaller <see cref="Name"/>. Additive contributions are summed in that same order. A second
    /// registration with the same GUID and name never replaces the first, whatever its priority: it is ignored with
    /// a warning or throws, depending on the service.
    /// </summary>
    public readonly struct Source : IEquatable<Source>
    {
        /// <summary>Creates a source. <paramref name="pluginGuid"/> and <paramref name="name"/> must be non-empty.</summary>
        public Source(string pluginGuid, string name, int priority = 0)
        {
            if (string.IsNullOrEmpty(pluginGuid)) throw new ArgumentException("A source needs the registering plugin's GUID.", nameof(pluginGuid));
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A source needs a local name.", nameof(name));
            PluginGuid = pluginGuid;
            Name = name;
            Priority = priority;
        }

        /// <summary>The registering plugin's BepInEx GUID.</summary>
        public string PluginGuid { get; }

        /// <summary>A name unique within the registering plugin.</summary>
        public string Name { get; }

        /// <summary>Higher wins exclusive decisions. Default 0.</summary>
        public int Priority { get; }

        /// <summary>False for <c>default(Source)</c>.</summary>
        public bool IsValid => !string.IsNullOrEmpty(PluginGuid) && !string.IsNullOrEmpty(Name);

        /// <summary>
        /// Negative when <paramref name="a"/> outranks <paramref name="b"/>, positive when <paramref name="b"/> outranks
        /// <paramref name="a"/>, zero only for the same GUID and name (whatever the priorities).
        /// </summary>
        public static int CompareRank(Source a, Source b)
        {
            if (a.SameKey(b)) return 0;
            if (a.Priority != b.Priority) return a.Priority > b.Priority ? -1 : 1;
            int c = string.CompareOrdinal(a.PluginGuid, b.PluginGuid);
            if (c != 0) return c;
            return string.CompareOrdinal(a.Name, b.Name);
        }

        /// <summary>True when both have the same GUID and name (the registration key).</summary>
        public bool SameKey(Source other) =>
            string.Equals(PluginGuid, other.PluginGuid, StringComparison.Ordinal) && string.Equals(Name, other.Name, StringComparison.Ordinal);

        /// <inheritdoc />
        public bool Equals(Source other) => SameKey(other) && Priority == other.Priority;

        /// <inheritdoc />
        public override bool Equals(object obj) => obj is Source s && Equals(s);

        /// <inheritdoc />
        public override int GetHashCode() => ((PluginGuid?.GetHashCode() ?? 0) * 397) ^ (Name?.GetHashCode() ?? 0) ^ Priority;

        /// <inheritdoc />
        public override string ToString() => $"{PluginGuid}/{Name} (priority {Priority})";
    }
}
