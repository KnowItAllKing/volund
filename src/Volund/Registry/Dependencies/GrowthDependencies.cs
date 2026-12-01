namespace Volund.Registry.Dependencies
{
    internal static class GrowthDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.Growth) };
        internal static readonly MethodDependency PlantAge = Declare.Method("growth.plant-age", "Add saved credit to the plant's elapsed age.",
            Assemblies.Valheim, "Plant", "TimeSincePlanted", Scope.Instance, "double", new string[0], Required);
        internal static readonly MethodDependency GrowUpdate = Declare.Method("growth.animal-update", "Adjust the maturity threshold in the owner's growth comparison.",
            Assemblies.Valheim, "Growup", "GrowUpdate", Scope.Instance, "void", new string[0], Required);
        internal static readonly MethodDependency PlantDuration = Declare.Method("growth.plant-duration", "Read the plant's seeded maturation time with active modifiers.",
            Assemblies.Valheim, "Plant", "GetGrowTime", Scope.Instance, "float", new string[0], Required);
        internal static readonly FieldDependency GrowTime = Declare.Field("growth.animal-duration", "Identify the duration operand of the native maturity check.",
            Assemblies.Valheim, "Growup", "m_growTime", Scope.Instance, "float", Required);
        internal static readonly MethodDependency Read = Declare.Method("growth.read-credit", "Read credited seconds from world data.",
            Assemblies.Valheim, "ZDO", "GetFloat", Scope.Instance, "float", new[] { "string", "float" }, Required);
        internal static readonly MethodDependency Write = Declare.Method("growth.write-credit", "Store credited seconds on the owning client.",
            Assemblies.Valheim, "ZDO", "Set", Scope.Instance, "void", new[] { "string", "float" }, Required);
    }
}
