using System;

namespace Volund.Registry.Dependencies
{
    internal static class CreditDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.DamageCredit) };
        internal static readonly MethodDependency Level = Declare.Method("credit.victim-level", "Read the victim's level at death.", Assemblies.Valheim,
            "Character", "GetLevel", Scope.Instance, "int", Array.Empty<string>(), Required);
        internal static readonly MethodDependency Tamed = Declare.Method("credit.victim-tamed", "Read whether the victim was tamed at death.", Assemblies.Valheim,
            "Character", "IsTamed", Scope.Instance, "bool", Array.Empty<string>(), Required);
        internal static readonly MethodDependency PoisonDose = Declare.Method("credit.poison-dose","Watch the accepted poison dose and remainder rule.",Assemblies.Valheim,
            "SE_Poison","AddDamage",Scope.Instance,"void",new[] { "float" },Required).WatchOnly();
        internal static readonly MethodDependency FireDose = Declare.Method("credit.fire-dose","Watch the active and minimum fire tick rules.",Assemblies.Valheim,
            "SE_Burning","AddFireDamage",Scope.Instance,"bool",new[] { "float" },Required).WatchOnly();
        internal static readonly MethodDependency SpiritDose = Declare.Method("credit.spirit-dose","Watch the active and minimum spirit tick rules.",Assemblies.Valheim,
            "SE_Burning","AddSpiritDamage",Scope.Instance,"bool",new[] { "float" },Required).WatchOnly();
        internal static readonly MethodDependency KeyHash = Declare.Method("credit.key-hash","Identify the live summary field.", "assembly_utils",
            "StringExtensionMethods","GetStableHashCode",Scope.Static,"int",new[] { "string" },Required);
        internal static readonly MethodDependency Remove = Declare.Method("credit.remove-summary","Remove an expired summary.",Assemblies.Valheim,
            "ZDO","RemoveByteArray",Scope.Instance,"bool",new[] { "int" },Required);
        internal static readonly MethodDependency Changed = Declare.Method("credit.summary-removed","Publish removal from an owned record.",Assemblies.Valheim,
            "ZDO","IncreaseDataRevision",Scope.Instance,"void",Array.Empty<string>(),Required);
        internal static readonly MethodDependency SessionHash = Declare.Method("credit.session-hash","Exclude live summaries from world saves.",Assemblies.Valheim,
            "ZDOExtraData","AddSessionHash",Scope.Static,"void",new[] { "int" },Required);
        internal static readonly MethodDependency Init = Declare.Method("credit.world-data","Restore the summary's session-only hash at world initialization.",Assemblies.Valheim,
            "ZDOExtraData","Init",Scope.Static,"void",Array.Empty<string>(),Required);
        internal static readonly MethodDependency Receive = Declare.Method("credit.receive-record","Replace the summary on receipt of a whole object snapshot.",Assemblies.Valheim,
            "ZDO","Deserialize",Scope.Instance,"void",new[] { "ZPackage" },Required);
        internal static readonly MethodDependency EncodeHit = Declare.Method("credit.encode-hit", "Send the same fields as the damage RPC.", Assemblies.Valheim,
            "HitData", "Serialize", Scope.Instance, "void", new[] { "ref ZPackage" }, Required);
        internal static readonly MethodDependency DecodeHit = Declare.Method("credit.decode-hit", "Decode the validated native hit on its owner.", Assemblies.Valheim,
            "HitData", "Deserialize", Scope.Instance, "void", new[] { "ref ZPackage" }, Required);
        internal static readonly MethodDependency MakeHit = Declare.Method("credit.create-hit", "Create an isolated hit for each credit gate and native submission.", Assemblies.Valheim,
            "HitData", ".ctor", Scope.Instance, "void", new[] { "float" }, Required);
        // A requested hit's weak spot: Character.Damage resolves it from HitData.m_hitCollider, which a serialized hit lacks.
        // The requester resolves the index on its own instance and carries it in the serialized m_weakSpot; the owner puts
        // its own instance's collider for that index back before submission. m_weakSpots is a prefab field the game never
        // assigns, so an index means the same weak spot on every instance of a prefab.
        internal static readonly MethodDependency FindWeakSpot = Declare.Method("credit.find-weak-spot",
            "Resolve a requested hit's weak spot on the requester's instance as Character.Damage does.", Assemblies.Valheim,
            "Character", "FindWeakSpotIndex", Scope.Instance, "short", new[] { "UnityEngine.Collider" }, Required);
        internal static readonly FieldDependency WeakSpots = Declare.Field("credit.weak-spots",
            "Find the owner instance's weak spot at the carried index.", Assemblies.Valheim,
            "Character", "m_weakSpots", Scope.Instance, "WeakSpot[]", Required);
        internal static readonly FieldDependency WeakSpotCollider = Declare.Field("credit.weak-spot-collider",
            "Restore the collider the owner's Character.Damage resolves the weak spot from.", Assemblies.Valheim,
            "WeakSpot", "m_collider", Scope.Instance, "UnityEngine.Collider", Required);
        internal static readonly FieldDependency HitCollider = Declare.Field("credit.hit-collider",
            "Read and restore the collider a hit struck.", Assemblies.Valheim,
            "HitData", "m_hitCollider", Scope.Instance, "UnityEngine.Collider", Required);
        internal static readonly FieldDependency HitWeakSpot = Declare.Field("credit.hit-weak-spot",
            "Carry the resolved weak-spot index in the serialized hit.", Assemblies.Valheim,
            "HitData", "m_weakSpot", Scope.Instance, "short", Required);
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
