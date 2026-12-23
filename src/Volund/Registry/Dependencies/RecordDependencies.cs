namespace Volund.Registry.Dependencies
{
    internal static class RecordDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.ServerRecords) };
        internal static readonly PropertyDependency World = Declare.Property("records.world", "Wait for the world identity before reading its UID.",
            Assemblies.Valheim, "ZNet", "World", Scope.Static, "World", true, false, Required);
        internal static readonly MethodDependency Invalidate = Declare.Method("records.invalidate", "Keep record vehicles in the saved sector.",
            Assemblies.Valheim, "ZDO", "InvalidateSector", Scope.Instance, "void", new string[0], Required);
        internal static readonly MethodDependency NetworkFields = Declare.Method("records.network-fields", "Omit a private target from an ordinary object's serialized connection.",
            Assemblies.Valheim, "ZDOExtraData", "GetData", Scope.Static, "void", new[] { "ZDOID",
                "out FastIterableKeyValues<int,float>", "out FastIterableKeyValues<int,UnityEngine.Vector3>",
                "out FastIterableKeyValues<int,UnityEngine.Quaternion>", "out FastIterableKeyValues<int,int>",
                "out FastIterableKeyValues<int,long>", "out FastIterableKeyValues<int,string>",
                "out FastIterableKeyValues<int,byte[]>", "out ZDOConnection" }, Required);
        internal static readonly FieldDependency LinkedId = Declare.Field("records.linked-id", "Check the object ID of a serialized link.",
            Assemblies.Valheim, "ZDOConnection", "m_target", Scope.Instance, "ZDOID", Required);
        internal static readonly MethodDependency Deserialize = Declare.Method("records.read-network-data", "Keep incoming object data off record vehicles.",
            Assemblies.Valheim, "ZDO", "Deserialize", Scope.Instance, "void", new[] { "ZPackage" }, Required);
        internal static readonly PropertyDependency Outside = Declare.Property("records.outside", "Repair an invalidated sector even if the position matches.",
            Assemblies.Valheim, "ZDO", "OutsideZones", Scope.Instance, "bool", true, false, Required);
        internal static readonly MethodDependency SceneAwake = Declare.Method("records.scene-awake", "Register the vehicle before the world loads.",
            Assemblies.Valheim, "ZNetScene", "Awake", Scope.Instance, "void", System.Array.Empty<string>(), Required);
        internal static readonly FieldDependency Prefabs = Declare.Field("records.prefabs", "Add the empty prefab to the lookup table.",
            Assemblies.Valheim, "ZNetScene", "m_namedPrefabs", Scope.Instance, "System.Collections.Generic.Dictionary<int,UnityEngine.GameObject>", Required);
        internal static readonly MethodDependency Loaded = Declare.Method("records.world-load", "Index vehicles after loading the world.",
            Assemblies.Valheim, "ZNet", "ServerLoadWorld", Scope.Instance, "void", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency WorldUid = Declare.Method("records.world-uid", "Tag mirrors with their world.",
            Assemblies.Valheim, "ZNet", "GetWorldUID", Scope.Instance, "long", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency LocalUser = Declare.Method("records.local-user", "Identify the host player locally.",
            Assemblies.Valheim, "UserInfo", "GetLocalUser", Scope.Static, "UserInfo", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency FormatUser = Declare.Method("records.format-user", "Read the local account in the platform's canonical spelling.",
            "Splatform", "Splatform.PlatformUserID", "ToString", Scope.Instance, "string", new string[0], Required);
        internal static readonly FieldDependency UserId = Declare.Field("records.user-id", "Read the platform ID of the local account.",
            Assemblies.Valheim, "UserInfo", "UserId", Scope.Instance, "Splatform.PlatformUserID", Required);
        internal static readonly MethodDependency LocalPlayerId = Declare.Method("records.local-player-id", "Find the host character.",
            Assemblies.Valheim, "Player", "GetPlayerID", Scope.Instance, "long", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency StableHash = Declare.Method("records.stable-hash", "Use the game prefab hash.",
            "assembly_utils", "StringExtensionMethods", "GetStableHashCode", Scope.Static, "int", new[] { "string" }, Required);
        internal static readonly FieldDependency SaveStart = Declare.Field("records.save-start", "Repair vehicles before the snapshot.",
            Assemblies.Valheim, "ZNet", "WorldSaveStarted", Scope.Static, "System.Action", Required);
        internal static readonly FieldDependency Sectors = Declare.Field("records.sectors", "Scan the reserved sector after a load.",
            Assemblies.Valheim, "ZDOMan", "m_objectsBySector", Scope.Instance, "System.Collections.Generic.List<ZDO>[]", Required);
        internal static readonly FieldDependency Objects = Declare.Field("records.objects", "Inspect every live object before a save.",
            Assemblies.Valheim, "ZDOMan", "m_objectsByID", Scope.Instance, "System.Collections.Generic.Dictionary<ZDOID,ZDO>", Required);
        internal static readonly MethodDependency GetPosition = Declare.Method("records.get-position", "Classify by the position a load will use.",
            Assemblies.Valheim, "ZDO", "GetPosition", Scope.Instance, "UnityEngine.Vector3", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency Portals = Declare.Method("records.portals", "Unlink quarantined objects from the portal chunk.",
            Assemblies.Valheim, "ZDOMan", "GetPortals", Scope.Instance, "System.Collections.Generic.Dictionary<ZoneSystem+SectorIndex,System.Collections.Generic.List<ZDO>>", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency DirtyPortals = Declare.Method("records.dirty-portals", "Persist removal from the portal chunk.",
            Assemblies.Valheim, "ZDOMan", "SetDirtyPortals", Scope.Instance, "void", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency DirtyChunk = Declare.Method("records.dirty-chunk", "Persist removal from the actual indexed chunk.",
            Assemblies.Valheim, "ZDOMan", "SetDirtyChunks", Scope.Instance, "void", new[] { "ZoneSystem+SectorIndex" }, Required);
        internal static readonly MethodDependency SectorIndex = Declare.Method("records.sector-index", "Select the chunk whose list changed.",
            Assemblies.Valheim, "ZoneSystem+SectorIndex", ".ctor", Scope.Instance, "void", new[] { "uint" }, Required);
        internal static readonly MethodDependency Create = Declare.Method("records.create", "Create a persistent record vehicle.",
            Assemblies.Valheim, "ZDOMan", "CreateNewZDO", Scope.Instance, "ZDO", new[] { "UnityEngine.Vector3", "int" }, Required);
        internal static readonly MethodDependency Prefab = Declare.Method("records.prefab", "Identify the record vehicle.",
            Assemblies.Valheim, "ZDO", "GetPrefab", Scope.Instance, "int", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency ClearFields = Declare.Method("records.clear-fields", "Remove foreign extra fields before writing canonical record data.",
            Assemblies.Valheim, "ZDOExtraData", "Release", Scope.Static, "void", new[] { "ZDO", "ZDOID" }, Required);
        internal static readonly MethodDependency Rotation = Declare.Method("records.rotation", "Restore the stored vehicle's identity rotation.",
            Assemblies.Valheim, "ZDO", "SetRotation", Scope.Instance, "void", new[] { "UnityEngine.Quaternion" }, Required);
        internal static readonly MethodDependency ObjectType = Declare.Method("records.object-type", "Restore the default object category.",
            Assemblies.Valheim, "ZDO", "SetType", Scope.Instance, "void", new[] { "ZDO+ObjectType" }, Required);
        internal static readonly MethodDependency Distant = Declare.Method("records.distant", "Restore ordinary visibility flags on the backing object.",
            Assemblies.Valheim, "ZDO", "SetDistant", Scope.Instance, "void", new[] { "bool" }, Required);
        internal static readonly MethodDependency SetPrefab = Declare.Method("records.set-prefab", "Restore the canonical prefab.",
            Assemblies.Valheim, "ZDO", "SetPrefab", Scope.Instance, "void", new[] { "int" }, Required);
        internal static readonly MethodDependency Position = Declare.Method("records.set-position", "Restore the canonical position.",
            Assemblies.Valheim, "ZDO", "SetPosition", Scope.Instance, "void", new[] { "UnityEngine.Vector3" }, Required);
        internal static readonly MethodDependency Reown = Declare.Method("records.reown", "Re-own a server-created record vehicle.",
            Assemblies.Valheim, "ZDO", "SetOwner", Scope.Instance, "void", new[] { "long" }, Required);
        internal static readonly MethodDependency GetText = Declare.Method("records.get-text", "Read durable scope and latch keys.",
            Assemblies.Valheim, "ZDO", "GetString", Scope.Instance, "string", new[] { "string", "string" }, Required);
        internal static readonly MethodDependency SetText = Declare.Method("records.set-text", "Write durable scope and latch keys.",
            Assemblies.Valheim, "ZDO", "Set", Scope.Instance, "void", new[] { "string", "string" }, Required);
        internal static readonly MethodDependency SetLong = Declare.Method("records.set-long", "Write the player ID.",
            Assemblies.Valheim, "ZDO", "Set", Scope.Instance, "void", new[] { "string", "long" }, Required);
        internal static readonly PropertyDependency Persistent = Declare.Property("records.persistent", "Include vehicles in world saves.",
            Assemblies.Valheim, "ZDO", "Persistent", Scope.Instance, "bool", true, true, Required);
        internal static readonly PropertyDependency DataRevision = Declare.Property("records.data-revision", "Skip a save rewrite only while nothing changed the vehicle.",
            Assemblies.Valheim, "ZDO", "DataRevision", Scope.Instance, "uint", true, false, Required);
        internal static readonly PropertyDependency OwnerRevision = Declare.Property("records.owner-revision", "Take a vehicle back after an ownership change.",
            Assemblies.Valheim, "ZDO", "OwnerRevision", Scope.Instance, "ushort", true, false, Required);
        internal static readonly MethodDependency Dirty = Declare.Method("records.dirty", "Include the repaired sector in the next snapshot.",
            Assemblies.Valheim, "ZDOMan", "SetDirtySector", Scope.Instance, "void", new[] { "ZDO" }, Required);
        internal static readonly MethodDependency Send = Declare.Method("records.send", "Abort an individual packet when filtering its candidates fails.",
            Assemblies.Valheim, "ZDOMan", "SendZDOs", Scope.Instance, "bool", new[] { "ZDOMan+ZDOPeer", "bool" }, Required);
        internal static readonly MethodDependency Sync = Declare.Method("records.sync", "Filter all candidates after forced sends are added.",
            Assemblies.Valheim, "ZDOMan", "CreateSyncList", Scope.Instance, "void", new[] { "ZDOMan+ZDOPeer", "System.Collections.Generic.List<ZDO>" }, Required);
        internal static readonly FieldDependency Invalid = Declare.Field("records.invalid", "Filter outgoing sector invalidations.",
            Assemblies.Valheim, "ZDOMan+ZDOPeer", "m_invalidSector", Scope.Instance, "System.Collections.Generic.HashSet<ZDOID>", Required);
        internal static readonly FieldDependency Forced = Declare.Field("records.forced", "Retire forced requests for record vehicles.",
            Assemblies.Valheim, "ZDOMan+ZDOPeer", "m_forceSend", Scope.Instance, "System.Collections.Generic.HashSet<ZDOID>", Required);
        internal static readonly MethodDependency SendDestroyed = Declare.Method("records.send-destroyed", "Suppress queued destroy notices for private vehicles.",
            Assemblies.Valheim, "ZDOMan", "SendDestroyed", Scope.Instance, "void", System.Array.Empty<string>(), Required);
        internal static readonly FieldDependency DestroyQueue = Declare.Field("records.destroy-queue", "Separate private destruction from ordinary notices.",
            Assemblies.Valheim, "ZDOMan", "m_destroySendList", Scope.Instance, "System.Collections.Generic.List<ZDOID>", Required);
        internal static readonly MethodDependency Remove = Declare.Method("records.remove", "Remove a vehicle locally without a broadcast.",
            Assemblies.Valheim, "ZDOMan", "HandleDestroyedZDO", Scope.Instance, "void", new[] { "ZDOID" }, Required);
        internal static readonly MethodDependency Route = Declare.Method("records.route", "Filter record references before forwarding object replication notices.",
            Assemblies.Valheim, "ZRoutedRpc", "RouteRPC", Scope.Instance, "void", new[] { "ZRoutedRpc+RoutedRPCData" }, Required);
        internal static readonly FieldDependency Target = Declare.Field("records.route-target", "Identify routed object targets.",
            Assemblies.Valheim, "ZRoutedRpc+RoutedRPCData", "m_targetZDO", Scope.Instance, "ZDOID", Required);
        internal static readonly FieldDependency Hash = Declare.Field("records.route-method", "Recognize destroy notices.",
            Assemblies.Valheim, "ZRoutedRpc+RoutedRPCData", "m_methodHash", Scope.Instance, "int", Required);
        internal static readonly FieldDependency Args = Declare.Field("records.route-args", "Inspect the ID list before forwarding.",
            Assemblies.Valheim, "ZRoutedRpc+RoutedRPCData", "m_parameters", Scope.Instance, "ZPackage", Required);
        internal static readonly MethodDependency ReceiveRoute = Declare.Method("records.incoming-route", "Distinguish incoming world key changes from local ones.",
            Assemblies.Valheim, "ZRoutedRpc", "RPC_RoutedRPC", Scope.Instance, "void", new[] { "ZRpc", "ZPackage" }, Required);
        internal static readonly MethodDependency LocalRoute = Declare.Method("records.local-route", "Recognize server-originated changes during nested routed calls.",
            Assemblies.Valheim, "ZRoutedRpc", "InvokeRoutedRPC", Scope.Instance, "void", new[] { "long", "ZDOID", "string", "object[]" }, Required);
        internal static readonly MethodDependency KeyValue = Declare.Method("records.key-value", "Read a world key as one of the game's modifiers.",
            Assemblies.Valheim, "ZoneSystem", "GetKeyValue", Scope.Static, "string", new[] { "string", "out string", "out GlobalKeys" }, Required);
        internal static readonly MethodDependency SetKey = Declare.Method("records.set-key", "Guard incoming sets.",
            Assemblies.Valheim, "ZoneSystem", "RPC_SetGlobalKey", Scope.Instance, "void", new[] { "long", "string" }, Required);
        internal static readonly MethodDependency RemoveKey = Declare.Method("records.remove-key", "Guard incoming removes.",
            Assemblies.Valheim, "ZoneSystem", "RPC_RemoveGlobalKey", Scope.Instance, "void", new[] { "long", "string" }, Required);
    }
}
