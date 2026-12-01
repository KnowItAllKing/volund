using static Volund.Registry.ServiceCatalog;

namespace Volund.Registry.Dependencies
{
    /// <summary>
    /// What additive wind needs beyond the entries it shares with motion (ground force, body, ground contact, centre
    /// point, local player, attachment and teleport checks; see <see cref="MotionDependencies"/>).
    /// </summary>
    internal static class WindDependencies
    {
        private const string Game = Assemblies.Valheim;

        internal static readonly MethodDependency IsCrouching = Declare.Method("character.is-crouching",
            "Crouching reduces the push a player feels; a controller's frame reports the stance.",
            Game, "Character", "IsCrouching", Scope.Instance, "bool", new string[0],
            new[] { Need.Required(ServiceCatalog.Wind), Need.Optional(ServiceCatalog.Motion) });

        internal static readonly MethodDependency InIntro = Declare.Method("character.in-intro",
            "No push and no controller during the arrival intro.",
            Game, "Character", "InIntro", Scope.Instance, "bool", new string[0],
            new[] { Need.Required(ServiceCatalog.Wind), Need.Required(ServiceCatalog.Motion) });
    }
}
