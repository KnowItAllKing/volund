namespace Volund.Registry.Dependencies
{
    internal static class PlayerDependencies
    {
        private const string Game = Assemblies.Valheim;
        private static readonly Need[] Speed = { Need.Required(ServiceCatalog.PlayerSpeed) };
        private static readonly Need[] Pose = { Need.Required(ServiceCatalog.PlayerPose) };
        private static readonly Need[] Reach = { Need.Required(ServiceCatalog.MeleeReach) };

        internal static readonly MethodDependency JogSpeedFactor = Declare.Method("player.jog-speed-factor",
            "Postfix point: held speed factors multiply the native jog speed.",
            Game, "Player", "GetJogSpeedFactor", Scope.Instance, "float", new string[0], Speed);

        internal static readonly MethodDependency RunSpeedFactor = Declare.Method("player.run-speed-factor",
            "Postfix point: held speed factors multiply the native sprint speed.",
            Game, "Player", "GetRunSpeedFactor", Scope.Instance, "float", new string[0], Speed);

        internal static readonly MethodDependency AttackStart = Declare.Method("attack.start",
            "Postfix point: held reach factors multiply the range of the swing's own attack clone, once, before anything reads it.",
            Game, "Attack", "Start", Scope.Instance, "bool",
            new[] { "Humanoid", "UnityEngine.Rigidbody", "ZSyncAnimation", "CharacterAnimEvent", "VisEquipment", "ItemDrop+ItemData", "Attack", "float", "float" }, Reach);

        internal static readonly FieldDependency AttackRange = Declare.Field("attack.range",
            "A swing's melee range on its own attack clone, multiplied by held reach factors.", Game, "Attack", "m_attackRange", Scope.Instance, "float", Reach);

        internal static readonly FieldDependency AttackType = Declare.Field("attack.type",
            "Only horizontal and vertical swings take reach factors.", Game, "Attack", "m_attackType", Scope.Instance, "Attack+AttackType", Reach);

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
