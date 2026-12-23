namespace Volund.Registry.Dependencies
{
    internal static class HoldDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.BodyHolds) };
        internal static readonly MethodDependency Hash = Declare.Method("holds.note-hash",
            "Resolve the compact observer field once.", "assembly_utils", "StringExtensionMethods", "GetStableHashCode",
            Scope.Static, "int", new[] { "string" }, Required);
        internal static readonly MethodDependency Read = Declare.Method("holds.note-read",
            "Inspect the observer field during object replication, and a chest's stored contents before a write.", Assemblies.Valheim, "ZDO", "GetByteArray",
            Scope.Instance, "byte[]", new[] { "int", "byte[]" }, new[] { Need.Required(ServiceCatalog.BodyHolds), Need.Optional(ServiceCatalog.Items) });
        internal static readonly MethodDependency Remove = Declare.Method("holds.note-remove",
            "Delete the observer field without altering unrelated state.", Assemblies.Valheim, "ZDO", "RemoveByteArray",
            Scope.Instance, "bool", new[] { "int" }, Required);
        internal static readonly MethodDependency Dirty = Declare.Method("holds.note-dirty",
            "Replicate deletion when this machine owns the record.", Assemblies.Valheim, "ZDO", "IncreaseDataRevision",
            Scope.Instance, "void", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency Incoming = Declare.Method("holds.note-receive",
            "Replace the local note when a complete object update arrives.", Assemblies.Valheim, "ZDO", "Deserialize",
            Scope.Instance, "void", new[] { "ZPackage" }, Required);
        internal static readonly MethodDependency Outgoing = Declare.Method("holds.note-send",
            "Discard an obsolete note before the next object transmission.", Assemblies.Valheim, "ZDO", "Serialize",
            Scope.Instance, "void", new[] { "ZPackage" }, Required);
        internal static readonly MethodDependency Loaded = Declare.Method("holds.world-loaded",
            "Clean saved notes once after either world loader finishes.", Assemblies.Valheim, "ZNet", "OnWorldSaveLoaded",
            Scope.Instance, "void", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency Sweep = Declare.Method("holds.note-sweep",
            "Remove the note key from loaded byte-array records.", Assemblies.Valheim, "ZDOExtraData", "RemoveByteArrays",
            Scope.Static, "int", new[] { "System.Collections.Generic.List<int>" }, Required);
        internal static readonly MethodDependency WorldUid = Declare.Method("holds.world-uid",
            "Reject hold records from another world.", Assemblies.Valheim, "ZNet", "GetWorldUID",
            Scope.Instance, "long", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.BodyHolds) });
    }
}
