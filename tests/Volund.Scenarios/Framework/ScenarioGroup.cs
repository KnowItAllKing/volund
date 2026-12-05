using System;

namespace Volund.Scenarios.Framework
{
    public abstract class ScenarioGroup
    {
        public abstract string Name { get; }

        public abstract void Register(Registrar registrar);
    }

    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class ScenarioGroupAttribute : Attribute
    {
        public ScenarioGroupAttribute(Type group) => Group = group;

        public Type Group { get; }
    }
}
