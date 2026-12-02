using System;

namespace Volund.Registry.Dependencies
{
    internal static class ClockDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.WorldClock) };
        private const string Game = Assemblies.Valheim;

        internal static readonly FieldDependency Day = Declare.Field("envman.day-length",
            "Read the active environment's configured day length.", Game, "EnvMan", "m_dayLengthSec", Scope.Instance, "long", Required);
        internal static readonly MethodDependency Morning = Declare.Method("envman.skip-to-morning",
            "Apply registered limits after the game sets its target.", Game, "EnvMan", "SkipToMorning", Scope.Instance, "void", Array.Empty<string>(), Required);
        internal static readonly MethodDependency Skipping = Declare.Method("envman.skipping",
            "Read whether the server is walking a skip.", Game, "EnvMan", "IsTimeSkipping", Scope.Instance, "bool", Array.Empty<string>(), new[] { Need.Optional(ServiceCatalog.WorldClock) });
        internal static readonly FieldDependency Target = Declare.Field("envman.skip-target",
            "Shorten the current skip.", Game, "EnvMan", "m_skipToTime", Scope.Instance, "double", Required);
        internal static readonly FieldDependency World = Declare.Field("znet.world",
            "Read the world for the admitted connection.", Game, "ZNet", "m_world", Scope.Static, "World", Required);
        internal static readonly FieldDependency Seed = Declare.Field("world.seed",
            "Read the schedule seed.", Game, "World", "m_seed", Scope.Instance, "int", Required);
        internal static readonly FieldDependency Uid = Declare.Field("world.uid",
            "Distinguish worlds with the same seed.", Game, "World", "m_uid", Scope.Instance, "long", Required);
        internal static readonly MethodDependency ReceivedTime = Declare.Method("znet.receive-time",
            "Observe each network correction.", Game, "ZNet", "RPC_NetTime", Scope.Instance, "void", new[] { "ZRpc", "double" }, Required);
        internal static readonly MethodDependency SetTime = Declare.Method("znet.set-time",
            "Observe each local clock write.", Game, "ZNet", "SetNetTime", Scope.Instance, "void", new[] { "double" }, Required);
        internal static readonly MethodDependency Load = Declare.Method("znet.load-clock",
            "Wait for the server to finish reading saved time.", Game, "ZNet", "ServerLoadWorld", Scope.Instance, "void", Array.Empty<string>(), Required);
        internal static readonly FieldDependency LoadError = Declare.Field("znet.load-error",
            "Withhold time if the server failed to load.", Game, "ZNet", "m_loadError", Scope.Static, "bool", Required);
        internal static readonly PropertyDependency Stopped = Declare.Property("znet.stopped",
            "Invalidate the session during shutdown.", Game, "ZNet", "HaveStopped", Scope.Instance, "bool", true, false, Required);
    }
}
