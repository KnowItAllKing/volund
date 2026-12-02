namespace Volund.Registry.Dependencies
{
    internal static class CreditDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.DamageCredit) };
        internal static readonly MethodDependency EncodeHit = Declare.Method("credit.encode-hit", "Send the same fields as the damage RPC.", Assemblies.Valheim,
            "HitData", "Serialize", Scope.Instance, "void", new[] { "ref ZPackage" }, Required);
        internal static readonly MethodDependency DecodeHit = Declare.Method("credit.decode-hit", "Decode the validated native hit on its owner.", Assemblies.Valheim,
            "HitData", "Deserialize", Scope.Instance, "void", new[] { "ref ZPackage" }, Required);
        internal static readonly MethodDependency MakeHit = Declare.Method("credit.create-hit", "Create an isolated hit for each credit gate and native submission.", Assemblies.Valheim,
            "HitData", ".ctor", Scope.Instance, "void", new[] { "float" }, Required);
        internal static readonly FieldDependency Skill = Declare.Field("health.hit-skill", "Read the hit skill.", Assemblies.Valheim,
            "HitData", "m_skill", Scope.Instance, "Skills+SkillType", Required);
        internal static readonly MethodDependency Prefab = Declare.Method("credit.prefab", "Freeze the victim prefab.", Assemblies.Valheim,
            "ZDO", "GetPrefab", Scope.Instance, "int", System.Array.Empty<string>(), Required);
        internal static readonly PropertyDependency Revision = Declare.Property("credit.owner-revision", "Discard a former owner's pending snapshot.", Assemblies.Valheim,
            "ZDO", "OwnerRevision", Scope.Instance, "ushort", true, false, Required);
        internal static readonly MethodDependency Hash = Declare.Method("status.name-hash", "Identify the ticking effect instance.", Assemblies.Valheim,
            "StatusEffect", "NameHash", Scope.Instance, "int", System.Array.Empty<string>(), Required);
        internal static readonly MethodDependency Add = Declare.Method("credit.add-effect", "Observe an explicit hit effect accepted by the manager.", Assemblies.Valheim,
            "SEMan", "AddStatusEffect", Scope.Instance, "StatusEffect", new[] { "int", "bool", "int", "float", "short" }, Required);
        internal static readonly MethodDependency NewEffect = Declare.Method("credit.new-effect", "Forget expired credit when the manager creates a fresh effect.", Assemblies.Valheim,
            "SEMan", "AddStatusEffect", Scope.Instance, "StatusEffect", new[] { "StatusEffect", "bool", "int", "float", "short" }, Required);
        internal static readonly MethodDependency Reset = Declare.Method("credit.reset-time", "Observe a hit refreshing an existing effect.", Assemblies.Valheim,
            "StatusEffect", "ResetTime", Scope.Instance, "void", System.Array.Empty<string>(), Required);
        internal static readonly FieldDependency Subject = Declare.Field("credit.effect-subject", "Read the subject of a newly installed effect.", Assemblies.Valheim,
            "StatusEffect", "m_character", Scope.Instance, "Character", Required);
        internal static readonly FieldDependency Manager = Declare.Field("credit.manager", "Find the accepted split effect.", Assemblies.Valheim,
            "Character", "m_seman", Scope.Instance, "SEMan", Required);
        internal static readonly MethodDependency Lookup = Declare.Method("credit.find-effect", "Read the active effect after split damage.", Assemblies.Valheim,
            "SEMan", "GetStatusEffect", Scope.Instance, "StatusEffect", new[] { "int" }, Required);
        internal static readonly FieldDependency Remaining = Declare.Field("credit.poison-left", "Check whether incoming poison refreshed the effect.", Assemblies.Valheim,
            "SE_Poison", "m_damageLeft", Scope.Instance, "float", Required);
        internal static readonly FieldDependency FireHash = Declare.Field("seman.hash-burning", "Identify the fire effect.", Assemblies.Valheim,
            "SEMan", "s_statusEffectBurning", Scope.Static, "int", Required);
        internal static readonly MethodDependency Fire = Declare.Method("credit.split-fire", "Observe the game's fire application.", Assemblies.Valheim,
            "Character", "AddFireDamage", Scope.Instance, "void", new[] { "float", "short" }, Required);
        internal static readonly FieldDependency SpiritHash = Declare.Field("seman.hash-spirit", "Identify the spirit effect.", Assemblies.Valheim,
            "SEMan", "s_statusEffectSpirit", Scope.Static, "int", Required);
        internal static readonly MethodDependency Spirit = Declare.Method("credit.split-spirit", "Observe the game's spirit application.", Assemblies.Valheim,
            "Character", "AddSpiritDamage", Scope.Instance, "void", new[] { "float", "short" }, Required);
        internal static readonly FieldDependency PoisonHash = Declare.Field("seman.hash-poison", "Identify the poison effect.", Assemblies.Valheim,
            "SEMan", "s_statusEffectPoison", Scope.Static, "int", Required);
        internal static readonly MethodDependency Poison = Declare.Method("credit.split-poison", "Observe the game's poison application.", Assemblies.Valheim,
            "Character", "AddPoisonDamage", Scope.Instance, "void", new[] { "float", "short" }, Required);
    }
}
