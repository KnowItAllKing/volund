namespace Volund.Registry.Dependencies
{
    internal static class PresentationDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.OrientedPresentation) };

        internal static readonly MethodDependency Camera = Declare.Method("surface.camera",
            "Supply the pivot before the game's camera smoothing and obstruction checks.", Assemblies.Valheim, "GameCamera", "GetCameraBaseOffset", Scope.Instance, "UnityEngine.Vector3", new[] { "Player" }, Required);

        internal static readonly MethodDependency Visual = Declare.Method("surface.visual",
            "Orient the visual and its equipment without rotating the physics root.", Assemblies.Valheim, "Character", "GetVisual", Scope.Instance, "UnityEngine.GameObject", System.Array.Empty<string>(), Required);

        internal static readonly MethodDependency Head = Declare.Method("surface.head",
            "Locate the displayed head for the camera pivot.", Assemblies.Valheim, "Character", "GetHeadPoint", Scope.Instance, "UnityEngine.Vector3", System.Array.Empty<string>(), Required);

        internal static readonly MethodDependency Tilt = Declare.Method("surface.tilt",
            "Apply the oriented presentation after native tilt.", Assemblies.Valheim, "Character", "UpdateGroundTilt", Scope.Instance, "void", new[] { "float" }, Required);

        internal static readonly MethodDependency CameraRay = Declare.Method("surface.camera-ray",
            "Begin the obstruction sweep at the displayed head.", Assemblies.Valheim, "GameCamera", "CollideRay2", Scope.Instance, "void", new[] { "UnityEngine.Vector3", "UnityEngine.Vector3", "ref UnityEngine.Vector3" }, Required);

        internal static readonly MethodDependency Time = Declare.Method("surface.clock",
            "Expire replicated visual frames on the shared game clock.", Assemblies.Valheim, "ZNet", "GetTimeSeconds", Scope.Instance, "double", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.OrientedPresentation), Need.Required(ServiceCatalog.WorldClock), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.BodyHolds) });

        internal static readonly PropertyDependency Net = Declare.Property("surface.net", "Find the shared clock.", Assemblies.Valheim, "ZNet", "instance", Scope.Static, "ZNet", true, false, new[] { Need.Required(ServiceCatalog.OrientedPresentation), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.WorldClock), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.ServerRecords), Need.Required(ServiceCatalog.BodyHolds) });

        internal static readonly MethodDependency GetEnd = Declare.Method("surface.get-end",
            "Read the presentation expiry.", Assemblies.Valheim, "ZDO", "GetLong", Scope.Instance, "long", new[] { "string", "long" }, Required);

        internal static readonly MethodDependency SetEnd = Declare.Method("surface.set-end",
            "Publish presentation expiry.", Assemblies.Valheim, "ZDO", "Set", Scope.Instance, "void", new[] { "string", "long" }, Required);

        internal static readonly MethodDependency GetVector = Declare.Method("surface.get-vector",
            "Read the owner's oriented visual frame.", Assemblies.Valheim, "ZDO", "GetVec3", Scope.Instance, "UnityEngine.Vector3", new[] { "string", "UnityEngine.Vector3" }, Required);

        internal static readonly MethodDependency SetVector = Declare.Method("surface.set-vector",
            "Publish the oriented visual frame.", Assemblies.Valheim, "ZDO", "Set", Scope.Instance, "void", new[] { "string", "UnityEngine.Vector3" }, Required);
    }
}
