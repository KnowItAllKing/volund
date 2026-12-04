using System;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// One service's scenarios, in one file. A group registers everything through the <see cref="Registrar"/> it is
    /// given and nothing else: no game state is touched while registering, because the plugin also loads on a dedicated
    /// server with no player, camera or graphics device.
    /// </summary>
    /// <remarks>
    /// Adding a group is one new file holding the class and one line naming it:
    /// <code>[assembly: ScenarioGroup(typeof(ClockScenarios))]</code>
    /// The plugin finds every such line in its own assembly; no shared file changes.
    /// </remarks>
    public abstract class ScenarioGroup
    {
        /// <summary>A short lower-case name (letters, digits, '-'), used in messages and in the load-failure scenario.</summary>
        public abstract string Name { get; }

        /// <summary>Registers the group's scenarios, server queries and hooks.</summary>
        public abstract void Register(Registrar registrar);
    }

    /// <summary>Names a <see cref="ScenarioGroup"/> for the plugin to register. Put it in the group's own file.</summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class ScenarioGroupAttribute : Attribute
    {
        public ScenarioGroupAttribute(Type group) => Group = group;

        public Type Group { get; }
    }
}
