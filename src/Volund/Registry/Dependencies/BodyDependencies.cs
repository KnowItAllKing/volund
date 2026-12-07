namespace Volund.Registry.Dependencies
{
    internal static class BodyDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.Bodies) };

        private static readonly Need[] LookupNeeds = { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.BodyHolds) };
        private static readonly Need[] Both = { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies) };
        private static readonly Need[] Records = { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.ServerRecords), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.BodyHolds) };
        private static readonly Need[] Network = { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.OwnerRequests) };
        private static readonly Need[] NaturalContacts = { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.LooseBodies) };

        internal static readonly MethodDependency WaterVolumeAt = Declare.Method("body.water-volume-at",
            "Identify the water volume over fixed footing.", Assemblies.Valheim, "Floating", "GetWaterLevel", Scope.Static,
            "float", new[] { "UnityEngine.Vector3", "ref WaterVolume" }, new[] { Need.Optional(ServiceCatalog.Bodies) });
        internal static readonly FieldDependency WaterOffset = Declare.Field("body.water-offset",
            "Read the local still-water line when a wave covers fixed footing.", Assemblies.Valheim, "WaterVolume",
            "m_surfaceOffset", Scope.Instance, "float", new[] { Need.Optional(ServiceCatalog.Bodies) });

        internal static readonly MethodDependency BaseTick = Declare.Method("body.basetick",
            "End the derived decision branch after owner maintenance.", Assemblies.Valheim, "BaseAI", "UpdateAI", Scope.Instance, "bool", new[] { "float" }, Required);

        internal static readonly MethodDependency GetAI = Declare.Method("body.getai",
            "Select the ground creature adapter.", Assemblies.Valheim, "Character", "GetBaseAI", Scope.Instance, "BaseAI", new string[0], Required);

        internal static readonly MethodDependency ContactSweepAll = Declare.Method("body.contact-sweep-all",
            "Find obstructions beyond the selected fixed surface using the subject's real shapes.", Assemblies.UnityPhysics,
            "UnityEngine.Rigidbody", "SweepTestAll", Scope.Instance, "UnityEngine.RaycastHit[]",
            new[] { "UnityEngine.Vector3", "float", "UnityEngine.QueryTriggerInteraction" }, NaturalContacts);

        internal static readonly MethodDependency ContactLocation = Declare.Method("body.contact-location",
            "Find the loaded location whose layout can identify a detached network support.", Assemblies.Valheim,
            "Location", "GetLocation", Scope.Static, "Location", new[] { "UnityEngine.Vector3", "bool" }, new[] { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.LooseBodies), Need.Optional(ServiceCatalog.SurfaceFootprints) });

        internal static readonly MethodDependency ContactGroundHeight = Declare.Method("body.contact-ground-height",
            "Verify a detached location slot after vanilla snaps it to terrain.", Assemblies.Valheim,
            "ZoneSystem", "GetGroundHeight", Scope.Instance, "float", new[] { "UnityEngine.Vector3" }, new[] { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.LooseBodies), Need.Optional(ServiceCatalog.SurfaceFootprints) });

        internal static readonly FieldDependency ContactSnapOffset = Declare.Field("body.contact-snap-offset",
            "Reconstruct the terrain height of a snapped location prefab.", Assemblies.Valheim,
            "SnapToGround", "m_offset", Scope.Instance, "float", new[] { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.LooseBodies), Need.Optional(ServiceCatalog.SurfaceFootprints) });

        internal static readonly FieldDependency StandVisual = Declare.Field("body.stand-visual",
            "Exclude the removable display from the fixed geometry of a location stand.",
            Assemblies.Valheim, "ItemStand", "m_visualItem", Scope.Instance, "UnityEngine.GameObject", new[] { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.LooseBodies), Need.Optional(ServiceCatalog.SurfaceFootprints) });

        internal static readonly FieldDependency StoneEffect = Declare.Field("body.boss-stone-effect",
            "Exclude the switchable effect from a location stone's fixed geometry.",
            Assemblies.Valheim, "BossStone", "m_activeEffect", Scope.Instance, "UnityEngine.GameObject", new[] { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.LooseBodies), Need.Optional(ServiceCatalog.SurfaceFootprints) });

        internal static readonly FieldDependency Vegetation = Declare.Field("body.natural-prefabs",
            "Identify stationary world-generated supports.", Assemblies.Valheim, "ZoneSystem", "m_vegetation",
            Scope.Instance, "System.Collections.Generic.List<ZoneSystem+ZoneVegetation>", new[] { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.SurfaceFootprints) });

        internal static readonly FieldDependency VegetationPrefab = Declare.Field("body.natural-prefab",
            "Resolve each registered natural support prefab.", Assemblies.Valheim, "ZoneSystem+ZoneVegetation",
            "m_prefab", Scope.Instance, "UnityEngine.GameObject", new[] { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.SurfaceFootprints) });

        internal static readonly MethodDependency ViewPrefabName = Declare.Method("body.view-prefab-name",
            "Look up a loaded support in the world's natural prefab list.", Assemblies.Valheim, "ZNetView",
            "GetPrefabName", Scope.Instance, "string", new string[0], new[] { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.SurfaceFootprints) });

        internal static readonly MethodDependency GroundCollider = Declare.Method("body.ground-collider",
            "Match the selected foot contact to the owner's grounded collider.", Assemblies.Valheim,
            "Character", "GetLastGroundCollider", Scope.Instance, "UnityEngine.Collider", new string[0], new[] { Need.Optional(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.SurfaceFootprints) });

        internal static readonly FieldDependency GroundPoint = Declare.Field("body.ground-point",
            "Test the seam between the owner's grounded terrain tile and another one.", Assemblies.Valheim,
            "Character", "m_lastGroundPoint", Scope.Instance, "UnityEngine.Vector3", new[] { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.SurfaceFootprints) });

        internal static readonly MethodDependency Flying = Declare.Method("body.flying",
            "Hand movement back on flight.", Assemblies.Valheim, "Character", "IsFlying", Scope.Instance, "bool", new string[0], Required);

        internal static readonly MethodDependency Liquid = Declare.Method("body.liquid",
            "Hand movement back in liquid.", Assemblies.Valheim, "Character", "InLiquid", Scope.Instance, "bool", new string[0], Required);

        internal static readonly MethodDependency Attack = Declare.Method("body.attack",
            "Reject attacks that already own movement.", Assemblies.Valheim, "Character", "InAttack", Scope.Instance, "bool", new string[0], Required);

        internal static readonly MethodDependency Sleeping = Declare.Method("body.sleeping",
            "A sleeping creature does not enter the walking branch.", Assemblies.Valheim, "BaseAI", "IsSleeping", Scope.Instance, "bool", new string[0], Required);

        internal static readonly FieldDependency PathTime = Declare.Field("body.pathtime",
            "Invalidate path reuse when movement returns.", Assemblies.Valheim, "BaseAI", "m_lastFindPathTime", Scope.Instance, "float", Required);

        internal static readonly FieldDependency JumpTime = Declare.Field("body.jumptime",
            "Clear queued jumping on handback.", Assemblies.Valheim, "BaseAI", "m_jumpTimer", Scope.Instance, "float", Required);

        internal static readonly FieldDependency Path = Declare.Field("body.path",
            "Discard path points from before the displacement.", Assemblies.Valheim, "BaseAI", "m_path", Scope.Instance, "System.Collections.Generic.List<UnityEngine.Vector3>", Required);

        internal static readonly MethodDependency Lookup = Declare.Method("body.lookup",
            "Resolve server data without loading a zone.", Assemblies.Valheim, "ZDOMan", "GetZDO", Scope.Instance, "ZDO", new[] { "ZDOID" }, new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.ServerRecords), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.BodyHolds) });

        internal static readonly MethodDependency Owner = Declare.Method("body.owner",
            "Resolve current authority for an object.", Assemblies.Valheim, "ZDO", "GetOwner", Scope.Instance, "long", new string[0], new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.BodyHolds) });

        internal static readonly MethodDependency Find = Declare.Method("body.find",
            "Find only the local incarnation.", Assemblies.Valheim, "ZNetScene", "FindInstance", Scope.Instance, "UnityEngine.GameObject", new[] { "ZDOID" }, LookupNeeds);

        internal static readonly MethodDependency Record = Declare.Method("body.record",
            "Read the complete owner record.", Assemblies.Valheim, "ZDO", "GetByteArray", Scope.Instance, "byte[]", new[] { "string", "byte[]" }, Records);

        internal static readonly MethodDependency Publish = Declare.Method("body.publish",
            "Write a complete record on the current owner.", Assemblies.Valheim, "ZDO", "Set", Scope.Instance, "void", new[] { "string", "byte[]" }, Records);

        internal static readonly MethodDependency Eye = Declare.Method("body.eye",
            "Measure nearest reachable contact from the caster.", Assemblies.Valheim, "Character", "GetEyePoint", Scope.Instance, "UnityEngine.Vector3", new string[0], new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.SurfaceFootprints) });

        internal static readonly MethodDependency Capsule = Declare.Method("body.capsule",
            "Find the nearest point on the creature.", Assemblies.Valheim, "Character", "GetCollider", Scope.Instance, "UnityEngine.CapsuleCollider", new string[0], new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.SurfaceFootprints) });

        internal static readonly MethodDependency ObjectId = Declare.Method("body.objectid",
            "Capture the object identity on selection.", Assemblies.Valheim, "Character", "GetZDOID", Scope.Instance, "ZDOID", new string[0], new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.BodyHolds) });

        internal static readonly MethodDependency PlayerId = Declare.Method("body.playerid",
            "Resolve the player identity on a remote character.", Assemblies.Valheim, "ZDO", "GetLong", Scope.Instance, "long", new[] { "string", "long" }, new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.ServerRecords), Need.Required(ServiceCatalog.BodyHolds) });

        internal static readonly PropertyDependency Scene = Declare.Property("body.scene",
            "Resolve the current world instance.", Assemblies.Valheim, "ZNetScene", "instance", Scope.Static, "ZNetScene", true, false, LookupNeeds);

        internal static readonly PropertyDependency Data = Declare.Property("body.data",
            "Resolve the current world instance.", Assemblies.Valheim, "ZDOMan", "instance", Scope.Static, "ZDOMan", true, false, new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.ServerRecords), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.BodyHolds) });

        internal static readonly MethodDependency CancelGravity = Declare.Method("body.cancel-gravity",
            "Cancel one solver step of engine gravity when a velocity command includes gravity.",
            Assemblies.UnityPhysics, "UnityEngine.Rigidbody", "AddForce", Scope.Instance, "void",
            new[] { "UnityEngine.Vector3", "UnityEngine.ForceMode" }, Both);


        internal static readonly FieldDependency SyncedOwner = Declare.Field("body.synced-owner",
            "Wait for the vanilla transform handoff before resuming control.", Assemblies.Valheim,
            "ZSyncTransform", "m_wasOwner", Scope.Instance, "bool", new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies) });

        internal static readonly FieldDependency SyncVelocity = Declare.Field("body.sync-velocity",
            "Detect a prefab that lacks velocity replication during transfer.", Assemblies.Valheim,
            "ZSyncTransform", "m_syncBodyVelocity", Scope.Instance, "bool", new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies) });

        internal static readonly MethodDependency Peer = Declare.Method("body.peer",
            "Resolve authenticated body endpoints from the current network session.", Assemblies.Valheim, "ZNet", "GetPeer",
            Scope.Instance, "ZNetPeer", new[] { "long" }, Network);

        internal static readonly MethodDependency Peers = Declare.Method("body.peers",
            "Resolve authenticated body endpoints from the current network session.", Assemblies.Valheim, "ZNet", "GetPeers",
            Scope.Instance, "System.Collections.Generic.List<ZNetPeer>", new string[0], new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly MethodDependency ServerPeer = Declare.Method("body.serverpeer",
            "Resolve authenticated body endpoints from the current network session.", Assemblies.Valheim, "ZNet", "GetServerPeer",
            Scope.Instance, "ZNetPeer", new string[0], new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.WorldClock), Need.Optional(ServiceCatalog.Diagnostics) });

        internal static readonly MethodDependency LocalPeer = Declare.Method("body.localpeer",
            "Resolve authenticated body endpoints from the current network session.", Assemblies.Valheim, "ZNet", "GetUID",
            Scope.Static, "long", new string[0], new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.ServerRecords) });

        internal static readonly FieldDependency PeerId = Declare.Field("body.peerid",
            "Match the transport connection to its authenticated peer and character.", Assemblies.Valheim,
            "ZNetPeer", "m_uid", Scope.Instance, "long", new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly FieldDependency Connection = Declare.Field("body.connection",
            "Match the transport connection to its authenticated peer and character.", Assemblies.Valheim,
            "ZNetPeer", "m_rpc", Scope.Instance, "ZRpc", new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly FieldDependency PeerCharacter = Declare.Field("body.peercharacter",
            "Match the transport connection to its authenticated peer and character.", Assemblies.Valheim,
            "ZNetPeer", "m_characterID", Scope.Instance, "ZDOID", Network);

        internal static readonly PropertyDependency LocalCharacter = Declare.Property("body.local-character",
            "Identify the host player on a local server connection.", Assemblies.Valheim, "ZNet", "LocalPlayerCharacterID",
            Scope.Instance, "ZDOID", true, false, new[] { Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.BodyHolds) });

        internal static readonly MethodDependency ViewData = Declare.Method("body.view-data",
            "Pin a claim to a particular incarnation of a network view.", Assemblies.Valheim, "ZNetView", "GetZDO",
            Scope.Instance, "ZDO", new string[0], new[] { Need.Required(ServiceCatalog.Growth), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.SurfaceFootprints), Need.Required(ServiceCatalog.OrientedPresentation), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.DamageCredit) });

        internal static readonly MethodDependency SavedFlag = Declare.Method("body.saved-flag",
            "Check player life on the server without requiring the character in its scene.", Assemblies.Valheim,
            "ZDO", "GetBool", Scope.Instance, "bool", new[] { "string", "bool" }, Both);

        internal static readonly MethodDependency Raycast = Declare.Method("body.raycast",
            "Resolve obstructions on the caster and body owner's scenes.", Assemblies.UnityPhysics,
            "UnityEngine.Physics", "RaycastAll", Scope.Static, "UnityEngine.RaycastHit[]",
            new[] { "UnityEngine.Vector3", "UnityEngine.Vector3", "float", "int", "UnityEngine.QueryTriggerInteraction" }, Both);

        internal static readonly MethodDependency Closest = Declare.Method("body.closest",
            "Measure touch from the eyes to a collider independent of current aim.", Assemblies.UnityPhysics,
            "UnityEngine.Collider", "ClosestPoint", Scope.Instance, "UnityEngine.Vector3", new[] { "UnityEngine.Vector3" }, Both);

    }
}
