namespace Volund.Registry.Dependencies
{
    internal static class OwnerDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.BodyHolds) };
        internal static readonly FieldDependency Users = Declare.Field("owner.key-users", "Reject unknown users before interning a wire key.",
            Assemblies.Valheim, "ZDOID", "m_userIDs", Scope.Static, "System.Collections.Generic.List<long>", Required);
        internal static readonly MethodDependency Key = Declare.Method("owner.key-create", "Resolve a session key using the game's user table.",
            Assemblies.Valheim, "ZDOID", ".ctor", Scope.Instance, "void", new[] { "long", "uint" }, Required);
    }
}
