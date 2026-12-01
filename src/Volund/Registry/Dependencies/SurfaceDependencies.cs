namespace Volund.Registry.Dependencies
{
    internal static class SurfaceDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.SurfaceFootprints) };

        internal static readonly FieldDependency Solid = Declare.Field("surface.solids", "Native character solid geometry layers.",
            Assemblies.Valheim, "Character", "s_groundRayMask", Scope.Static, "int",
            new[] { Need.Required(ServiceCatalog.SurfaceFootprints), Need.Required(ServiceCatalog.OrientedPresentation) });
        internal static readonly MethodDependency SlideAngle = Declare.Method("surface.slide-angle", "Native maximum walking slope in degrees.",
            Assemblies.Valheim, "Character", "GetSlideAngle", Scope.Instance, "float", System.Array.Empty<string>(), Required);

        internal static readonly MethodDependency Sweep = Declare.Method("surface.sweep", "Sweep the upright and oriented capsule envelopes.", Assemblies.UnityPhysics,
            "UnityEngine.Physics", "CapsuleCastNonAlloc", Scope.Static, "int", new[] { "UnityEngine.Vector3", "UnityEngine.Vector3", "float", "UnityEngine.Vector3",
            "UnityEngine.RaycastHit[]", "float", "int", "UnityEngine.QueryTriggerInteraction" }, Required);
    }
}
