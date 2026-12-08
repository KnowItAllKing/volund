namespace Volund.Registry.Dependencies
{
    internal static class TraversalDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.TraversalInput) };

        internal static readonly MethodDependency Interact = Declare.Method("surface.interact",
            "Gate use of a hovered world object.", Assemblies.Valheim, "Player", "Interact", Scope.Instance, "void", new[] { "UnityEngine.GameObject", "bool", "bool" }, Required);

        internal static readonly MethodDependency Build = Declare.Method("surface.build",
            "Gate building inputs while retaining placement maintenance.", Assemblies.Valheim, "Player", "UpdatePlacement", Scope.Instance, "void", new[] { "bool", "float" }, Required);

        internal static readonly MethodDependency Hover = Declare.Method("surface.hover",
            "Distinguish a use-on-target action from equipping the same hotbar item.", Assemblies.Valheim, "Player", "GetHoverObject", Scope.Instance, "UnityEngine.GameObject", System.Array.Empty<string>(), Required);

        internal static readonly MethodDependency UseOn = Declare.Method("surface.use-on",
            "Gate item use on an explicit world target.", Assemblies.Valheim, "Humanoid", "TryUseItemOnInteractable", Scope.Instance, "void", new[] { "ItemDrop+ItemData", "UnityEngine.GameObject", "bool" }, Required);

        internal static readonly MethodDependency Tool = Declare.Method("surface.item",
            "Gate held-item use including inventory input.", Assemblies.Valheim, "Humanoid", "UseItem", Scope.Instance, "void", new[] { "Inventory", "ItemDrop+ItemData", "bool" }, Required);

        internal static readonly MethodDependency Attack = Declare.Method("surface.attack",
            "Gate queued and immediate weapon attacks.", Assemblies.Valheim, "Humanoid", "StartAttack", Scope.Instance, "bool", new[] { "Character", "bool" }, Required);

        internal static readonly MethodDependency Push = Declare.Method("surface.push",
            "Observe the magnitude of a received impulse before locomotion dissipates it, and scale the local player's pushback by held knockback factors.",
            Assemblies.Valheim, "Character", "ApplyPushback", Scope.Instance, "void", new[] { "UnityEngine.Vector3", "float" },
            new[] { Need.Required(ServiceCatalog.TraversalInput), Need.Required(ServiceCatalog.PlayerKnockback) });

        internal static readonly FieldDependency PushVelocity = Declare.Field("surface.push-velocity", "Read received knockback in metres per second.", Assemblies.Valheim, "Character", "m_pushForce", Scope.Instance, "UnityEngine.Vector3", Required);
    }
}
