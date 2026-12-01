using static Volund.Registry.ServiceCatalog;

namespace Volund.Registry.Dependencies
{
    /// <summary>
    /// What scenario-driven movement input needs (it also uses <see cref="MotionDependencies.MoveDir"/> and
    /// <see cref="MotionDependencies.LocalPlayer"/>).
    /// </summary>
    internal static class TestInputDependencies
    {
        internal static readonly MethodDependency SetControls = Declare.Method("player.set-controls",
            "Postfix point where a scenario's movement direction replaces the player's physical input.",
            Assemblies.Valheim, "Player", "SetControls", Scope.Instance, "void",
            new[] { "UnityEngine.Vector3", "bool", "bool", "bool", "bool", "bool", "bool", "bool", "bool", "bool", "bool", "bool" },
            new[] { Need.Required(ServiceCatalog.TestInput), Need.Required(ServiceCatalog.PlayerPose), Need.Required(ServiceCatalog.TraversalInput) });
    }
}
