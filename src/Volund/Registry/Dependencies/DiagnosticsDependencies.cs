using static Volund.Registry.ServiceCatalog;

namespace Volund.Registry.Dependencies
{
    /// <summary>
    /// What Volund's own diagnostics need: the game version for reports, and the live objects the in-game probes
    /// read to check animator parameters, prefabs and environments. If these fail, those probes report their entries
    /// as unverified; they never disable another service.
    /// </summary>
    internal static class DiagnosticsDependencies
    {
        private const string Game = Assemblies.Valheim;
        private static readonly Need[] DiagnosticsOnly = { Need.Required(Diagnostics) };

        internal static readonly MethodDependency GetVersionString = Declare.Method("version.get-version-string",
            "The game version written into every self-check report.",
            Game, "Version", "GetVersionString", Scope.Static, "string", new[] { "bool" }, DiagnosticsOnly);

        internal static readonly MethodDependency TimedBlock = Declare.Method("humanoid.block-attack",
            "Fingerprint the native timed-parry branch. After a change, rerun the consumer scenarios that exercise a timed parry, in single player and on a dedicated server.",
            Game, "Humanoid", "BlockAttack", Scope.Instance, "bool", new[] { "HitData", "Character" }, new[] { Need.Optional(Diagnostics) });

        internal static readonly FieldDependency Animator = Declare.Field("character.animator",
            "The local player's animator, whose parameter list the animator probe compares with the registry; motion reads the slipping pose before overriding it.",
            Game, "Character", "m_animator", Scope.Instance, "UnityEngine.Animator",
            new[] { Need.Required(ServiceCatalog.Diagnostics), Need.Optional(ServiceCatalog.Motion) });

        internal static readonly PropertyDependency AnimatorParameters = Declare.Property("animator.parameters",
            "The animator's parameter names and types.",
            Assemblies.UnityAnimation, "UnityEngine.Animator", "parameters", Scope.Instance, "UnityEngine.AnimatorControllerParameter[]",
            get: true, set: false, DiagnosticsOnly);

        internal static readonly PropertyDependency SceneInstance = Declare.Property("znetscene.instance",
            "The prefab registry, present once a world is loading; the prefab probe waits for it.",
            Game, "ZNetScene", "instance", Scope.Static, "ZNetScene", get: true, set: false, DiagnosticsOnly);

        internal static readonly MethodDependency GetPrefab = Declare.Method("znetscene.get-prefab",
            "Looks up a declared prefab by name.",
            Game, "ZNetScene", "GetPrefab", Scope.Instance, "UnityEngine.GameObject", new[] { "string" }, DiagnosticsOnly);

        internal static readonly PropertyDependency EnvInstance = Declare.Property("envman.instance",
            "The environment manager, present once a world is loading; the environment probe waits for it.",
            Game, "EnvMan", "instance", Scope.Static, "EnvMan", get: true, set: false, new[] { Need.Required(Diagnostics), Need.Required(ServiceCatalog.WorldClock) });

        internal static readonly FieldDependency Environments = Declare.Field("envman.environments",
            "The list of known environments.",
            Game, "EnvMan", "m_environments", Scope.Instance, "System.Collections.Generic.List<EnvSetup>", DiagnosticsOnly);

        internal static readonly FieldDependency EnvName = Declare.Field("envsetup.name",
            "An environment's name.",
            Game, "EnvSetup", "m_name", Scope.Instance, "string", DiagnosticsOnly);
    }
}
