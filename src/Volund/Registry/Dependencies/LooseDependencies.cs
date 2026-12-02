namespace Volund.Registry.Dependencies
{
    internal static class LooseDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.LooseBodies) };
        private static readonly Need[] Both = { Need.Optional(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies) };
        internal static readonly MethodDependency Sweep = Declare.Method("loose.sweep",
            "Sweep every attached collider before commanding travel.", Assemblies.UnityPhysics, "UnityEngine.Rigidbody", "SweepTest", Scope.Instance, "bool", new[] { "UnityEngine.Vector3", "out UnityEngine.RaycastHit", "float", "UnityEngine.QueryTriggerInteraction" }, Both);

        internal static readonly MethodDependency BoxSweep = Declare.Method("loose.box-sweep",
            "Check beyond an allowed character or support contact.", Assemblies.UnityPhysics, "UnityEngine.Physics", "BoxCastNonAlloc", Scope.Static, "int", new[] { "UnityEngine.Vector3", "UnityEngine.Vector3", "UnityEngine.Vector3", "UnityEngine.RaycastHit[]", "UnityEngine.Quaternion", "float", "int", "UnityEngine.QueryTriggerInteraction" }, Both);

        internal static readonly MethodDependency Nearby = Declare.Method("loose.nearby",
            "Check clearance along the descent to the landing patch.", Assemblies.UnityPhysics, "UnityEngine.Physics", "OverlapCapsuleNonAlloc", Scope.Static, "int", new[] { "UnityEngine.Vector3", "UnityEngine.Vector3", "float", "UnityEngine.Collider[]", "int", "UnityEngine.QueryTriggerInteraction" }, new[] { Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PlayerContacts), Need.Required(ServiceCatalog.SurfaceFootprints), Need.Required(ServiceCatalog.OrientedPresentation) });

        internal static readonly MethodDependency Penetration = Declare.Method("loose.character-overlap",
            "Test the solved item shape against a character even when their physics layers ignore each other.",
            Assemblies.UnityPhysics, "UnityEngine.Physics", "ComputePenetration", Scope.Static, "bool",
            new[] { "UnityEngine.Collider", "UnityEngine.Vector3", "UnityEngine.Quaternion", "UnityEngine.Collider",
                "UnityEngine.Vector3", "UnityEngine.Quaternion", "out UnityEngine.Vector3", "out float" }, new[] { Need.Optional(ServiceCatalog.LooseBodies) });

        internal static readonly MethodDependency Players = Declare.Method("loose.players",
            "Locate players beneath an uncontrolled release.", Assemblies.Valheim, "Player", "GetAllPlayers", Scope.Static, "System.Collections.Generic.List<Player>", new string[0], Required);

        internal static readonly MethodDependency Ground = Declare.Method("loose.ground",
            "Measure static support while ignoring the drop itself and dynamic bodies.", Assemblies.UnityPhysics, "UnityEngine.Physics", "RaycastNonAlloc", Scope.Static, "int", new[] { "UnityEngine.Vector3", "UnityEngine.Vector3", "UnityEngine.RaycastHit[]", "float", "int", "UnityEngine.QueryTriggerInteraction" }, new[] { Need.Optional(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.SurfaceFootprints) });

        internal static readonly FieldDependency Width = Declare.Field("loose.terrain-width",
            "Bound local vertex coordinates to the measured terrain collider.", Assemblies.Valheim, "Heightmap", "m_width", Scope.Instance, "int", Required);
        internal static readonly FieldDependency Scale = Declare.Field("loose.terrain-scale",
            "Locate the triangle under a landing sample.", Assemblies.Valheim, "Heightmap", "m_scale", Scope.Instance, "float", Required);
        internal static readonly MethodDependency Vertex = Declare.Method("loose.terrain-height",
            "Read live terrain vertices along the landing corridor.", Assemblies.Valheim, "Heightmap", "GetHeight", Scope.Instance, "float", new[] { "int", "int" }, Required);
        internal static readonly MethodDependency WaterSurface = Declare.Method("loose.water-surface",
            "Read the live wave height in the measured water volume.", Assemblies.Valheim, "WaterVolume", "GetWaterSurface", Scope.Instance, "float", new[] { "UnityEngine.Vector3", "float" }, Both);
        internal static readonly MethodDependency LiquidSurface = Declare.Method("loose.liquid-surface",
            "Read the live height of a non-water liquid in the measured corridor.", Assemblies.Valheim, "LiquidSurface", "GetSurface", Scope.Instance, "float", new[] { "UnityEngine.Vector3" }, Required);
        internal static readonly FieldDependency WardRadius = Declare.Field("loose.ward-radius",
            "Invalidate cached ward bounds when their radius changes.", Assemblies.Valheim, "PrivateArea", "m_radius", Scope.Instance, "float", Required);

        internal static readonly PropertyDependency Zones = Declare.Property("loose.zones",
            "Locate the local loaded-zone map.", Assemblies.Valheim, "ZoneSystem", "instance", Scope.Static, "ZoneSystem", true, false, new[] { Need.Optional(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.SurfaceFootprints) });

        internal static readonly MethodDependency Loaded = Declare.Method("loose.loaded",
            "Refuse a path leaving loaded terrain.", Assemblies.Valheim, "ZoneSystem", "IsZoneLoaded", Scope.Instance, "bool", new[] { "UnityEngine.Vector3" }, Required);

        internal static readonly MethodDependency Zone = Declare.Method("loose.zone",
            "Check each zone touched by the swept footprint.", Assemblies.Valheim, "ZoneSystem", "GetZone", Scope.Static, "Vector2s", new[] { "UnityEngine.Vector3" }, Required);

        internal static readonly MethodDependency Ready = Declare.Method("loose.ready",
            "Require nearby replicated wards and structures to have loaded instances.", Assemblies.Valheim, "ZNetScene", "IsAreaReady", Scope.Instance, "bool", new[] { "UnityEngine.Vector3" }, Required);

        internal static readonly FieldDependency Wards = Declare.Field("loose.wards",
            "Visit enabled wards independent of local access.", Assemblies.Valheim, "PrivateArea", "m_allAreas", Scope.Static, "System.Collections.Generic.List<PrivateArea>", Required);

        internal static readonly MethodDependency Enabled = Declare.Method("loose.enabled",
            "Ignore disabled wards.", Assemblies.Valheim, "PrivateArea", "IsEnabled", Scope.Instance, "bool", new string[0], Required);

        internal static readonly MethodDependency Inside = Declare.Method("loose.inside",
            "Measure the expanded ward boundary.", Assemblies.Valheim, "PrivateArea", "IsInside", Scope.Instance, "bool", new[] { "UnityEngine.Vector3", "float" }, Required);

        internal static readonly MethodDependency Liquid = Declare.Method("loose.liquid",
            "Measure water height for landings and surface movement, with tar filtered separately.", Assemblies.Valheim, "Floating", "GetLiquidLevel", Scope.Static, "float", new[] { "UnityEngine.Vector3", "float", "LiquidType" }, new[] { Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.SurfaceFootprints), Need.Optional(ServiceCatalog.Motion) });

        internal static readonly FieldDependency Identity = Declare.Field("loose.identity",
            "Pin the drop to its network identity.", Assemblies.Valheim, "ZDO", "m_uid", Scope.Instance, "ZDOID", new[] { Need.Optional(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.SurfaceFootprints), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.ServerRecords) });

        internal static readonly MethodDependency Placed = Declare.Method("loose.placed",
            "Refuse placed items.", Assemblies.Valheim, "ItemDrop", "IsPiece", Scope.Instance, "bool", new string[0], Required);

        internal static readonly FieldDependency Drops = Declare.Field("loose.drops",
            "Find nearby dropped bodies for observer presentation.", Assemblies.Valheim, "ItemDrop", "s_instances", Scope.Static, "System.Collections.Generic.List<ItemDrop>", Required);

    }
}
