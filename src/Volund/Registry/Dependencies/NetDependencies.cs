namespace Volund.Registry.Dependencies
{
    internal static class NetDependencies
    {
        private static readonly Need[] Guard = { Need.Required(ServiceCatalog.AdminListGuard) };
        internal static readonly MethodDependency QueueSize = Declare.Method("net.socket-queue", "Leave room for world sync.",
            Assemblies.Valheim, "ISocket", "GetSendQueueSize", Scope.Instance, "int", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.PeerChannel) });
        internal static readonly MethodDependency SteamHost = Declare.Method("net.steam-host", "Read the socket-bound Steam ID.",
            Assemblies.Valheim, "ZSteamSocket", "GetHostName", Scope.Instance, "string", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.PeerChannel) });
        internal static readonly MethodDependency PlayFabHost = Declare.Method("net.playfab-host", "Track the reported crossplay list ID.",
            Assemblies.Valheim, "ZPlayFabSocket", "GetHostName", Scope.Instance, "string", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.PeerChannel) });
        internal static readonly FieldDependency SteamBackend = Declare.Constant("net.steam-backend", "Resolve the game's Steamworks discriminator.",
            Assemblies.Valheim, "OnlineBackendType", "Steamworks", "OnlineBackendType", new[] { Need.Required(ServiceCatalog.PeerChannel) });
        internal static readonly MethodDependency RpcRegister = Declare.Method("net.rpc-register",
            "Register the receiver on this connection.", Assemblies.Valheim, "ZRpc", "Register", Scope.Instance, "void", new[] { "string", "System.Action<ZRpc,T>" }, new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly MethodDependency Invoke = Declare.Method("net.rpc-invoke",
            "Send a frame on a direct connection.", Assemblies.Valheim, "ZRpc", "Invoke", Scope.Instance, "void", new[] { "string", "object[]" }, new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly MethodDependency RpcConnected = Declare.Method("net.rpc-connected",
            "Tell a closed connection the game still lists from an open one.", Assemblies.Valheim, "ZRpc", "IsConnected", Scope.Instance, "bool", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly MethodDependency ObjectSync = Declare.Method("net.object-sync",
            "Offer kept frames just before world sync fills a peer's queue.", Assemblies.Valheim, "ZDOMan", "SendZDOs", Scope.Instance, "bool", new[] { "ZDOMan+ZDOPeer", "bool" }, new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly FieldDependency SyncPeer = Declare.Field("net.object-sync-peer",
            "Name the connection world sync is about to fill.", Assemblies.Valheim, "ZDOMan+ZDOPeer", "m_peer", Scope.Instance, "ZNetPeer", new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly MethodDependency Ready = Declare.Method("net.peer-ready",
            "Wait for peer-info admission.", Assemblies.Valheim, "ZNetPeer", "IsReady", Scope.Instance, "bool", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly MethodDependency Host = Declare.Method("net.socket-host",
            "Read the identifier used by game lists.", Assemblies.Valheim, "ISocket", "GetHostName", Scope.Instance, "string", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly MethodDependency Admin = Declare.Method("net.is-admin",
            "Consult the live server list.", Assemblies.Valheim, "ZNet", "IsAdmin", Scope.Instance, "bool", new[] { "string" }, new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly MethodDependency AdminList = Declare.Method("net.admin-list-rpc",
            "Keep incoming list snapshots off the server.", Assemblies.Valheim, "ZNet", "RPC_AdminList", Scope.Instance, "void", new[] { "ZRpc", "ZPackage" }, Guard);

        internal static readonly MethodDependency Server = Declare.Method("net.is-server",
            "Determine this world's role.", Assemblies.Valheim, "ZNet", "IsServer", Scope.Instance, "bool", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.AdminListGuard), Need.Required(ServiceCatalog.WorldClock), Need.Required(ServiceCatalog.DamageCredit) });

        internal static readonly MethodDependency Package = Declare.Method("net.package-create",
            "Wrap an encoded frame.", Assemblies.Valheim, "ZPackage", ".ctor", Scope.Instance, "void", new[] { "byte[]" }, new[] { Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.ServerRecords) });

        internal static readonly MethodDependency Bytes = Declare.Method("net.package-bytes",
            "Copy an admitted frame.", Assemblies.Valheim, "ZPackage", "GetArray", Scope.Instance, "byte[]", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.ServerRecords) });

        internal static readonly MethodDependency Size = Declare.Method("net.package-size",
            "Check a frame before copying.", Assemblies.Valheim, "ZPackage", "Size", Scope.Instance, "int", System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly FieldDependency Socket = Declare.Field("net.peer-socket",
            "Read the connection socket.", Assemblies.Valheim, "ZNetPeer", "m_socket", Scope.Instance, "ISocket", new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly FieldDependency DropView = Declare.Field("net.drop-view",
            "Identify a dropped object.", Assemblies.Valheim, "ItemDrop", "m_nview", Scope.Instance, "ZNetView", new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly FieldDependency Backend = Declare.Field("net.backend",
            "Determine which ticket check the game used.", Assemblies.Valheim, "ZNet", "m_onlineBackend", Scope.Static, "OnlineBackendType", new[] { Need.Required(ServiceCatalog.PeerChannel) });

        internal static readonly PropertyDependency KeyUser = Declare.Property("net.key-user",
            "Expand the process-local user table index.", Assemblies.Valheim, "ZDOID", "UserID", Scope.Instance, "long", true, false, new[] { Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.ServerRecords) });

        internal static readonly PropertyDependency KeyId = Declare.Property("net.key-id",
            "Read the object counter.", Assemblies.Valheim, "ZDOID", "ID", Scope.Instance, "uint", true, false, new[] { Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.OwnerRequests), Need.Required(ServiceCatalog.DamageCredit), Need.Required(ServiceCatalog.ServerRecords) });
    }
}
