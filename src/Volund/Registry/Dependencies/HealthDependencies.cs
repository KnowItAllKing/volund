namespace Volund.Registry.Dependencies
{
    internal static class HealthDependencies
    {
        private static readonly Need[] Required = { Need.Required(ServiceCatalog.Health) };
        private static readonly Need[] FloorsOnly = { Need.Optional(ServiceCatalog.Health) };
        private static readonly Need[] SplitOnly = { Need.Optional(ServiceCatalog.Health) };
        private static readonly Need[] TickOnly = { Need.Optional(ServiceCatalog.Health) };
        private static readonly Need[] LastHealthOnly = { Need.Optional(ServiceCatalog.Health) };
        private static readonly Need[] TombOnly = { Need.Optional(ServiceCatalog.Health) };

        internal static readonly MethodDependency LoadedCharacters = Declare.Method("health.loaded-characters","Select floors for already loaded characters.",
            Assemblies.Valheim,"Character","GetAllCharacters",Scope.Static,"System.Collections.Generic.List<Character>",System.Array.Empty<string>(),FloorsOnly);
        internal static readonly MethodDependency CharacterAwake = Declare.Method("health.loaded-character","Select floors when a character finishes loading.",
            Assemblies.Valheim,"Character","Awake",Scope.Instance,"void",System.Array.Empty<string>(),FloorsOnly);

        internal static readonly FieldDependency GenericDamage = Declare.Field("health.fall-channel",
            "Preserve other channels while paying the generic fall amount.", Assemblies.Valheim, "HitData+DamageTypes",
            "m_damage", Scope.Instance, "float", Required);
        internal static readonly MethodDependency Cinematic = Declare.Method("health.cinematic",
            "Skip fall payment during cinematics.", Assemblies.Valheim, "CinematicsManager", "IsPlaying", Scope.Static,
            "bool", System.Array.Empty<string>(), Required);

        internal static readonly MethodDependency RpcDamage = Declare.Method("health.rpcdamage",
            "Run the early and status-damage rules on the receiving owner.", Assemblies.Valheim, "Character", "RPC_Damage", Scope.Instance, "void",
            new[] { "long", "HitData" }, new[] { Need.Required(ServiceCatalog.Health), Need.Required(ServiceCatalog.DamageCredit) });

        internal static readonly MethodDependency Damage = Declare.Method("health.damage",
            "Submit owner-local impact damage through the combat pipeline.", Assemblies.Valheim, "Character", "Damage", Scope.Instance, "void",
            new[] { "HitData" }, Required);

        internal static readonly MethodDependency Modifiers = Declare.Method("health.resistances",
            "Locate the pre-resistance stage after vanilla admission and blocking.", Assemblies.Valheim, "Character", "GetDamageModifiers",
            Scope.Instance, "HitData+DamageModifiers", new[] { "WeakSpot" }, Required);

        internal static readonly MethodDependency Stats = Declare.Method("health.tick.stats",
            "Identify status damage at its dispatch site.", Assemblies.Valheim, "SE_Stats", "UpdateStatusEffect",
            Scope.Instance, "void", new[] { "float" }, TickOnly);

        internal static readonly MethodDependency Wet = Declare.Method("health.tick.wet",
            "Identify status damage at its dispatch site.", Assemblies.Valheim, "SE_Wet", "UpdateStatusEffect",
            Scope.Instance, "void", new[] { "float" }, TickOnly);

        internal static readonly MethodDependency Poison = Declare.Method("health.tick.poison",
            "Identify status damage at its dispatch site.", Assemblies.Valheim, "SE_Poison", "UpdateStatusEffect",
            Scope.Instance, "void", new[] { "float" }, TickOnly);

        internal static readonly MethodDependency Burning = Declare.Method("health.tick.burning",
            "Identify status damage at its dispatch site.", Assemblies.Valheim, "SE_Burning", "UpdateStatusEffect",
            Scope.Instance, "void", new[] { "float" }, TickOnly);

        internal static readonly MethodDependency Smoke = Declare.Method("health.tick.smoke",
            "Identify status damage at its dispatch site.", Assemblies.Valheim, "SE_Smoke", "UpdateStatusEffect",
            Scope.Instance, "void", new[] { "float" }, TickOnly);

        internal static readonly MethodDependency Apply = Declare.Method("health.apply",
            "Final damage and direct environmental hits.", Assemblies.Valheim, "Character", "ApplyDamage", Scope.Instance, "void",
            new[] { "HitData", "bool", "bool", "HitData+DamageModifier" }, Required);

        internal static readonly MethodDependency Total = Declare.Method("health.total",
            "Locate the scaled damage operand.", Assemblies.Valheim, "HitData", "GetTotalDamage", Scope.Instance, "float",
            System.Array.Empty<string>(), Required);

        internal static readonly MethodDependency TypedTotal = Declare.Method("health.typedtotal",
            "Read typed damage before resistance.", Assemblies.Valheim, "HitData+DamageTypes", "GetTotalDamage", Scope.Instance, "float",
            System.Array.Empty<string>(), Required);

        internal static readonly MethodDependency Scale = Declare.Method("health.scale",
            "Scale every damage channel proportionately.", Assemblies.Valheim, "HitData+DamageTypes", "Modify", Scope.Instance, "void",
            new[] { "float" }, Required);

        internal static readonly MethodDependency Attacker = Declare.Method("health.attacker",
            "Resolve the attacker when still present.", Assemblies.Valheim, "HitData", "GetAttacker", Scope.Instance, "Character",
            System.Array.Empty<string>(), Required);

        internal static readonly MethodDependency HaveAttacker = Declare.Method("health.haveattacker",
            "Distinguish a missing attacker from an environmental hit.", Assemblies.Valheim, "HitData", "HaveAttacker", Scope.Instance, "bool",
            System.Array.Empty<string>(), Required);

        internal static readonly MethodDependency HealthValue = Declare.Method("health.healthvalue",
            "Measure the actual health change.", Assemblies.Valheim, "Character", "GetHealth", Scope.Instance, "float",
            System.Array.Empty<string>(), Required);

        internal static readonly MethodDependency SetHealth = Declare.Method("health.sethealth",
            "Identify the lethal write inside ApplyDamage.", Assemblies.Valheim, "Character", "SetHealth", Scope.Instance, "void",
            new[] { "float" }, Required);

        internal static readonly MethodDependency MaxHp = Declare.Method("health.maximum",
            "Cap paid healing at the current wound.", Assemblies.Valheim, "Character", "GetMaxHealth", Scope.Instance, "float",
            System.Array.Empty<string>(), Required);

        internal static readonly FieldDependency LastHealth = Declare.Field("health.last-health",
            "Let an admitted heal, or the first hit on a restored creature, be written when the game still remembers an older health.", Assemblies.Valheim, "Character",
            "m_lastHealth", Scope.Instance, "float", LastHealthOnly);

        internal static readonly MethodDependency Heal = Declare.Method("health.heal",
            "Expose healing to ordinary heal observers.", Assemblies.Valheim, "Character", "Heal", Scope.Instance, "void",
            new[] { "float", "bool" }, Required);

        internal static readonly MethodDependency RpcHeal = Declare.Method("health.rpcheal",
            "Restore the requested amount after prefix scaling.", Assemblies.Valheim, "Character", "RPC_Heal", Scope.Instance, "void",
            new[] { "long", "float", "bool" }, Required);

        internal static readonly MethodDependency GetZdo = Declare.Method("health.getzdo",
            "Read the replicated lethal record.", Assemblies.Valheim, "ZNetView", "GetZDO", Scope.Instance, "ZDO",
            System.Array.Empty<string>(), new[] { Need.Required(ServiceCatalog.Health), Need.Required(ServiceCatalog.PlayerPose) });

        internal static readonly MethodDependency Write = Declare.Method("health.write",
            "Store the lethal record as a single value.", Assemblies.Valheim, "ZDO", "Set", Scope.Instance, "void",
            new[] { "string", "string" }, Required);

        internal static readonly MethodDependency Read = Declare.Method("health.read",
            "Read attribution on another owner.", Assemblies.Valheim, "ZDO", "GetString", Scope.Instance, "string",
            new[] { "string", "string" }, Required);

        internal static readonly MethodDependency CharacterRagdoll = Declare.Method("health.characterragdoll",
            "Copy the record to creature corpses.", Assemblies.Valheim, "Character", "OnRagdollCreated", Scope.Instance, "void",
            new[] { "Ragdoll" }, Required);

        internal static readonly MethodDependency HumanoidRagdoll = Declare.Method("health.humanoidragdoll",
            "Copy the record on the humanoid override.", Assemblies.Valheim, "Humanoid", "OnRagdollCreated", Scope.Instance, "void",
            new[] { "Ragdoll" }, Required);

        internal static readonly MethodDependency Tomb = Declare.Method("health.tomb",
            "Pair the tombstone with its source player.", Assemblies.Valheim, "Player", "CreateTombStone", Scope.Instance, "void",
            System.Array.Empty<string>(), TombOnly);

        internal static readonly MethodDependency SetupTomb = Declare.Method("health.setuptomb",
            "Locate the owner-initialized tombstone.", Assemblies.Valheim, "TombStone", "Setup", Scope.Instance, "void",
            new[] { "string", "long" }, TombOnly);

        internal static readonly FieldDependency Kind = Declare.Field("health.kind",
            "Read the hit record.", Assemblies.Valheim, "HitData", "m_hitType", Scope.Instance, "HitData+HitType", Required);

        internal static readonly FieldDependency Tier = Declare.Field("health.tier",
            "Read the hit record.", Assemblies.Valheim, "HitData", "m_toolTier", Scope.Instance, "short", Required);

        internal static readonly FieldDependency Channels = Declare.Field("health.channels",
            "Read the hit record.", Assemblies.Valheim, "HitData", "m_damage", Scope.Instance, "HitData+DamageTypes", Required);

        internal static readonly FieldDependency SplitFire = Declare.Field("health.split-fire",
            "Read and lower the fire part of a routed hit.", Assemblies.Valheim, "HitData+DamageTypes", "m_fire", Scope.Instance, "float", SplitOnly);

        internal static readonly FieldDependency SplitSpirit = Declare.Field("health.split-spirit",
            "Read and lower the spirit part of a routed hit.", Assemblies.Valheim, "HitData+DamageTypes", "m_spirit", Scope.Instance, "float", SplitOnly);

        internal static readonly FieldDependency SplitPoison = Declare.Field("health.split-poison",
            "Read and lower the poison part of a routed hit; locate the split.", Assemblies.Valheim, "HitData+DamageTypes", "m_poison",
            Scope.Instance, "float", SplitOnly);

        internal static readonly FieldDependency TakenRate = Declare.Field("health.taken-rate",
            "Scale the split parts by a player victim's damage-taken rate.", Assemblies.Valheim, "Game", "m_localDamgeTakenRate",
            Scope.Static, "float", SplitOnly);

        internal static readonly FieldDependency PlayerDamageRate = Declare.Field("health.player-damage-rate",
            "Scale the split parts by a creature victim's player damage rate.", Assemblies.Valheim, "Game", "m_playerDamageRate",
            Scope.Static, "float", SplitOnly);

        internal static readonly PropertyDependency GameInstance = Declare.Property("health.game",
            "Find the game for the creature victim's difficulty scale.", Assemblies.Valheim, "Game", "instance", Scope.Static, "Game",
            true, false, SplitOnly);

        internal static readonly MethodDependency EnemyDifficulty = Declare.Method("health.enemy-difficulty",
            "Scale the split parts by a creature victim's difficulty.", Assemblies.Valheim, "Game", "GetDifficultyDamageScaleEnemy",
            Scope.Instance, "float", new[] { "UnityEngine.Vector3" }, SplitOnly);

        internal static readonly FieldDependency AttackerId = Declare.Field("health.attackerid",
            "Read the hit record.", Assemblies.Valheim, "HitData", "m_attacker", Scope.Instance, "ZDOID", Required);

        internal static readonly MethodDependency FormatId = Declare.Method("health.attacker-id-text",
            "Format the stable attacker ID for the replicated death record.", Assemblies.Valheim, "ZDOID", "ToString",
            Scope.Instance, "string", System.Array.Empty<string>(), Required);

        internal static readonly AssumptionDependency OwnerPipeline = Declare.Assumption("health.assume.delivery",
            "A decoded combat hit reaches the final HP subtraction once; periodic damage arrives on separate hits.",
            "Blocking precedes resistance, the scaled amount passes the threshold, and the owner subtracts that residual.",
            "volund.health.hit", new Dependency[] { RpcDamage, Apply, Stats, Wet, Burning, Smoke, Poison }, Required);

        internal static readonly AssumptionDependency Split = Declare.Assumption("health.assume.split",
            "The status-damage stage offers what the game splits off a routed hit, on the scale of its ticks.",
            "After armour, the routed hit's fire, spirit and poison are what the game passes to the three Add calls, and their ticks apply ApplyDamage's taken rate.",
            "volund.health.split.part", new Dependency[] { RpcDamage, Apply, Burning, Poison, CreditDependencies.FireDose,
                CreditDependencies.SpiritDose, CreditDependencies.PoisonDose }, Required);

        internal static readonly AssumptionDependency CorpseRecord = Declare.Assumption("health.assume.corpse",
            "Death creates a networked corpse while the source victim is still readable.",
            "The owner initializes each ragdoll or tombstone before discarding the victim.",
            "volund.health.corpse", new Dependency[] { CharacterRagdoll, HumanoidRagdoll, Tomb, SetupTomb }, Required);
    }
}
