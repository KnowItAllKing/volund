namespace Volund.Registry.Dependencies
{
    internal static class HoldDependencies
    {
        internal static readonly MethodDependency WorldUid = Declare.Method("holds.world-uid",
            "Reject hold records from another world.", Assemblies.Valheim, "ZNet", "GetWorldUID",
            Scope.Instance, "long", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.BodyHolds) });
    }
}
