namespace Volund.Registry.Dependencies
{
    /// <summary>
    /// What the player-speed and player-pose services need beyond the entries they share with motion (local player,
    /// network view and ownership, synchronised animator, ground test, the controls entry point; see
    /// <see cref="MotionDependencies"/> and <see cref="TestInputDependencies"/>).
    /// </summary>
    internal static class PlayerDependencies
    {
        private const string Game = Assemblies.Valheim;
        private static readonly Need[] Speed = { Need.Required(ServiceCatalog.PlayerSpeed) };
        private static readonly Need[] Pose = { Need.Required(ServiceCatalog.PlayerPose) };

        // ------------------------------------------------------------------ player-speed

        internal static readonly MethodDependency JogSpeedFactor = Declare.Method("player.jog-speed-factor",
            "Postfix point: held speed factors multiply the native jog speed.",
            Game, "Player", "GetJogSpeedFactor", Scope.Instance, "float", new string[0], Speed);

        internal static readonly MethodDependency RunSpeedFactor = Declare.Method("player.run-speed-factor",
            "Postfix point: held speed factors multiply the native sprint speed.",
            Game, "Player", "GetRunSpeedFactor", Scope.Instance, "float", new string[0], Speed);

        // ------------------------------------------------------------------ player-pose

        internal static readonly MethodDependency UpdateCrouch = Declare.Method("player.update-crouch",
            "Prefix point: in the low-slide pose the crouch animation follows the pose instead of the sneak latch.",
            Game, "Player", "UpdateCrouch", Scope.Instance, "void", new[] { "float" }, Pose);

        internal static readonly MethodDependency IsCrouching = Declare.Method("player.is-crouching",
            "Postfix point: a player in the low-slide pose is not sneaking, on its owner and on every replica.",
            Game, "Player", "IsCrouching", Scope.Instance, "bool", new string[0], Pose);

        internal static readonly FieldDependency CrouchToggled = Declare.Field("player.crouch-toggled",
            "The native sneak latch: read for consumers, cleared and held off while a consumer claims the crouch key.",
            Game, "Player", "m_crouchToggled", Scope.Instance, "bool", new[] { Need.Required(ServiceCatalog.PlayerPose), Need.Required(ServiceCatalog.TraversalInput) });

        internal static readonly NamedKeyDependency Crouching = Declare.AnimatorParameter("animator.crouching",
            "The grounded crouch animation shown in the low-slide pose.", "crouching", AnimatorParameterType.Bool,
            Game, "Player", Pose);

        internal static readonly MethodDependency InAttack = Declare.Method("character.in-attack",
            "No crouch animation during an attack (the game's own rule for the sneak pose).",
            Game, "Character", "InAttack", Scope.Instance, "bool", new string[0], Pose);

        internal static readonly MethodDependency IsDrawingBow = Declare.Method("character.is-drawing-bow",
            "No crouch animation while drawing a bow (the game's own rule for the sneak pose).",
            Game, "Character", "IsDrawingBow", Scope.Instance, "bool", new string[0], Pose);

        internal static readonly MethodDependency IsBlocking = Declare.Method("character.is-blocking",
            "No crouch animation while blocking.", Game, "Character", "IsBlocking", Scope.Instance, "bool", new string[0], new[] { Need.Required(ServiceCatalog.PlayerPose), Need.Required(ServiceCatalog.TraversalInput) });

        internal static readonly MethodDependency InDodge = Declare.Method("character.in-dodge",
            "No crouch animation during a dodge.", Game, "Character", "InDodge", Scope.Instance, "bool", new string[0], Pose);

        internal static readonly MethodDependency IsStaggering = Declare.Method("character.is-staggering",
            "No crouch animation while staggered.", Game, "Character", "IsStaggering", Scope.Instance, "bool", new string[0], Pose);

        internal static readonly MethodDependency Jump = Declare.Method("character.jump",
            "In the low-slide pose a jump press is one native jump, never the guard or crouch dodge.",
            Game, "Character", "Jump", Scope.Instance, "void", new[] { "bool" }, new[] { Need.Required(ServiceCatalog.PlayerPose), Need.Required(ServiceCatalog.TraversalInput) });

        internal static readonly MethodDependency ZdoGetInt = Declare.Method("zdo.get-int",
            "Read a replica's low-slide flag.", Game, "ZDO", "GetInt", Scope.Instance, "int", new[] { "int", "int" }, Pose);

        internal static readonly MethodDependency ZdoSetInt = Declare.Method("zdo.set-int",
            "Publish the local player's low-slide flag on its own network object.",
            Game, "ZDO", "Set", Scope.Instance, "void", new[] { "int", "int", "bool" }, Pose);

        internal static readonly MethodDependency ZdoSessionHash = Declare.Method("zdo.add-session-hash",
            "The low-slide flag is session data, like the game's own pose fields: not saved with the character.",
            Game, "ZDO", "AddSessionHash", Scope.Instance, "void", new[] { "int" }, Pose);
    }
}
