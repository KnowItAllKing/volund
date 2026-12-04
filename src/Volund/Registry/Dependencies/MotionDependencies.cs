using static Volund.Registry.ServiceCatalog;

namespace Volund.Registry.Dependencies
{
    /// <summary>
    /// What owned-player motion needs from the game: the movement branches it hooks, the body and locomotion state it
    /// reads and writes, the animator parameters it drives, and the timing it relies on. Entries that wind or test
    /// input also need list those services too, so one failure disables exactly the services that use it.
    /// </summary>
    internal static class MotionDependencies
    {
        private const string Game = Assemblies.Valheim;
        private const string Physics = Assemblies.UnityPhysics;

        private static readonly Need[] MotionOnly = { Need.Required(ServiceCatalog.Motion) };
        private static readonly Need[] MotionAndWind = { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Wind) };
        private static readonly Need[] MotionOptional = { Need.Optional(ServiceCatalog.Motion) };

        // ------------------------------------------------------------------ hooked movement branches

        internal static readonly MethodDependency CustomFixedUpdate = Declare.Method("character.custom-fixed-update",
            "Per-tick entry for every character; watched because it decides who reaches UpdateMotion (owner only).",
            Game, "Character", "CustomFixedUpdate", Scope.Instance, "void", new[] { "float" }, MotionOnly);

        internal static readonly MethodDependency UpdateMotion = Declare.Method("character.update-motion",
            "Prefix point once per physics tick, before the game picks walking, swimming or flying: expiry and ownership checks.",
            Game, "Character", "UpdateMotion", Scope.Instance, "void", new[] { "float" }, MotionOnly);

        internal static readonly MethodDependency UpdateWalking = Declare.Method("character.update-walking",
            "Prefix point where a controller replaces the walking branch for one player, and where walking wind is sampled and decided before the game's walking starts.",
            Game, "Character", "UpdateWalking", Scope.Instance, "void", new[] { "float" }, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Wind), Need.Required(ServiceCatalog.Bodies) });

        internal static readonly MethodDependency UpdateSwimming = Declare.Method("character.update-swimming",
            "Prefix point where a controller replaces the swimming branch, including the grace period after leaving water.",
            Game, "Character", "UpdateSwimming", Scope.Instance, "void", new[] { "float" }, MotionOnly);

        internal static readonly MethodDependency UpdateSinkingPlatform = Declare.Method("character.update-sinking-platform",
            "Prefix point: skipped with the game's branch when a tick is refused after a consumer callback (it is the one later part of UpdateMotion that moves the local player).",
            Game, "Character", "UpdateSinkingPlatform", Scope.Instance, "void", new[] { "float" }, MotionOnly);

        internal static readonly MethodDependency ApplyGroundForce = Declare.Method("character.apply-ground-force",
            "Postfix point where drift is added to the walking target velocity, once per tick (shared by motion and wind; wind applies only what its UpdateWalking prefix cached).",
            Game, "Character", "ApplyGroundForce", Scope.Instance, "void", new[] { "ref UnityEngine.Vector3", "UnityEngine.Vector3" }, MotionAndWind);

        internal static readonly MethodDependency UpdateGroundContact = Declare.Method("character.update-ground-contact",
            "Prefix: remove incoming held momentum into ground when the game judges the fall, before any landing or damage callback can release the hold.",
            Game, "Character", "UpdateGroundContact", Scope.Instance, "void", new[] { "float" }, MotionOptional);

        // ------------------------------------------------------------------ control hand-over (end a controller cleanly)

        internal static readonly MethodDependency PlayerOnDeath = Declare.Method("player.on-death",
            "Prefix point that ends an active controller before the game runs its death handling.",
            Game, "Player", "OnDeath", Scope.Instance, "void", new string[0], MotionOnly);

        internal static readonly MethodDependency PlayerTeleportTo = Declare.Method("player.teleport-to",
            "Postfix point that ends an active controller after a successful teleport.",
            Game, "Player", "TeleportTo", Scope.Instance, "bool", new[] { "UnityEngine.Vector3", "UnityEngine.Quaternion", "bool" }, MotionOnly);

        internal static readonly MethodDependency PlayerAttachStart = Declare.Method("player.attach-start",
            "Prefix point that ends an active controller when the player attaches to a chair, bed, ship or similar.",
            Game, "Player", "AttachStart", Scope.Instance, "void",
            new[] { "UnityEngine.Transform", "UnityEngine.GameObject", "bool", "bool", "bool", "string", "UnityEngine.Vector3", "UnityEngine.Transform" },
            MotionOnly);

        internal static readonly MethodDependency PlayerSetSleeping = Declare.Method("player.set-sleeping",
            "Prefix point that ends an active controller when the player falls asleep.",
            Game, "Player", "SetSleeping", Scope.Instance, "void", new[] { "bool" }, MotionOnly);

        internal static readonly MethodDependency PlayerOnDestroy = Declare.Method("player.on-destroy",
            "Prefix point that forgets a controlled player whose object is destroyed (logout, unload).",
            Game, "Player", "OnDestroy", Scope.Instance, "void", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.OrientedPresentation) });

        // ------------------------------------------------------------------ state queries a controller uses to decide

        internal static readonly MethodDependency IsOnGround = Declare.Method("character.is-on-ground",
            "Ground contact: chooses between walking with drift and driving the body, and between ground and air wind.",
            Game, "Character", "IsOnGround", Scope.Instance, "bool", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Wind), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.PlayerPose), Need.Required(ServiceCatalog.SurfaceFootprints), Need.Required(ServiceCatalog.TraversalInput) });

        internal static readonly MethodDependency WaterContact = Declare.Method("character.in-water",
            "Water contact at any positive depth, including wading.",
            Game, "Character", "InWater", Scope.Instance, "bool", new string[0], MotionOptional);

        internal static readonly MethodDependency InLiquidSwimDepth = Declare.Method("character.in-liquid-swim-depth",
            "Swim depth test: a controller treats deep water differently and ends coasting on entering it.",
            Game, "Character", "InLiquidSwimDepth", Scope.Instance, "bool", new string[0], MotionOnly);

        internal static readonly MethodDependency IsSwimming = Declare.Method("character.is-swimming",
            "Swimming state, reported in controller frames and traces.",
            Game, "Character", "IsSwimming", Scope.Instance, "bool", new string[0], MotionOnly);

        internal static readonly MethodDependency GetCenterPoint = Declare.Method("character.get-center-point",
            "Body centre: the point forces are measured from and wind is sampled at.",
            Game, "Character", "GetCenterPoint", Scope.Instance, "UnityEngine.Vector3", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Wind), Need.Required(ServiceCatalog.Bodies) });

        internal static readonly MethodDependency IsDead = Declare.Method("character.is-dead",
            "A dead player cannot be controlled.",
            Game, "Character", "IsDead", Scope.Instance, "bool", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Health), Need.Required(ServiceCatalog.Bodies) });

        internal static readonly MethodDependency IsTeleporting = Declare.Method("character.is-teleporting",
            "A teleporting player is neither controlled nor pushed by wind.",
            Game, "Character", "IsTeleporting", Scope.Instance, "bool", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Wind), Need.Required(ServiceCatalog.Health) });

        internal static readonly MethodDependency IsDebugFlying = Declare.Method("character.is-debug-flying",
            "Debug flight owns the body; a controller stays out of its way.",
            Game, "Character", "IsDebugFlying", Scope.Instance, "bool", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Health) });

        internal static readonly MethodDependency IsAttached = Declare.Method("character.is-attached",
            "An attached player (chair, ship, bed) is neither controlled nor pushed by wind.",
            Game, "Character", "IsAttached", Scope.Instance, "bool", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Wind), Need.Required(ServiceCatalog.Bodies) });

        internal static readonly MethodDependency IsRiding = Declare.Method("character.is-riding",
            "A riding player is not controlled.",
            Game, "Character", "IsRiding", Scope.Instance, "bool", new string[0], MotionOnly);

        internal static readonly MethodDependency IsSitting = Declare.Method("character.is-sitting",
            "A sitting player is not controlled.",
            Game, "Character", "IsSitting", Scope.Instance, "bool", new string[0], MotionOnly);

        internal static readonly MethodDependency IsEncumbered = Declare.Method("character.is-encumbered",
            "An encumbered player is not controlled.",
            Game, "Character", "IsEncumbered", Scope.Instance, "bool", new string[0], MotionOnly);

        internal static readonly MethodDependency InCutscene = Declare.Method("character.in-cutscene",
            "A player in a cutscene is not controlled.",
            Game, "Character", "InCutscene", Scope.Instance, "bool", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Health) });

        internal static readonly MethodDependency InBed = Declare.Method("character.in-bed",
            "A player in bed is not controlled.",
            Game, "Character", "InBed", Scope.Instance, "bool", new string[0], MotionOnly);

        internal static readonly MethodDependency PlayerIsSleeping = Declare.Method("player.is-sleeping",
            "A sleeping player is not controlled.",
            Game, "Player", "IsSleeping", Scope.Instance, "bool", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Optional(ServiceCatalog.WorldClock) });

        internal static readonly MethodDependency PlayerGetDoodadController = Declare.Method("player.get-doodad-controller",
            "A player steering something (ship, cart) is not controlled.",
            Game, "Player", "GetDoodadController", Scope.Instance, "IDoodadController", new string[0], MotionOnly);

        internal static readonly MethodDependency AlwaysRotateCamera = Declare.Method("character.always-rotate-camera",
            "Whether a driven player turns to face the camera even without movement input.",
            Game, "Character", "AlwaysRotateCamera", Scope.Instance, "bool", new string[0], MotionOnly);

        internal static readonly MethodDependency UpdateRotation = Declare.Method("character.update-rotation",
            "Turns a driven player toward the movement or camera direction, as vanilla walking would.",
            Game, "Character", "UpdateRotation", Scope.Instance, "float", new[] { "float", "float", "bool" }, MotionOnly);

        internal static readonly MethodDependency UpdateEyeRotation = Declare.Method("character.update-eye-rotation",
            "Keeps the look direction current while a controller replaces the movement branch that normally updates it.",
            Game, "Character", "UpdateEyeRotation", Scope.Instance, "void", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.OrientedPresentation) });

        internal static readonly MethodDependency ZNetViewIsValid = Declare.Method("znetview.is-valid",
            "Ownership check: never write to a player whose network view is gone.",
            Game, "ZNetView", "IsValid", Scope.Instance, "bool", new string[0], new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Health), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PlayerContacts), Need.Required(ServiceCatalog.PlayerPose), Need.Required(ServiceCatalog.SurfaceFootprints), Need.Required(ServiceCatalog.OrientedPresentation), Need.Required(ServiceCatalog.TraversalInput), Need.Required(ServiceCatalog.BodyHolds), Need.Required(ServiceCatalog.TestInput) });

        internal static readonly MethodDependency ZNetViewIsOwner = Declare.Method("znetview.is-owner",
            "Ownership check: only the owning machine may move a player.",
            Game, "ZNetView", "IsOwner", Scope.Instance, "bool", new string[0], new[] { Need.Required(ServiceCatalog.Growth), Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Health), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PlayerContacts), Need.Required(ServiceCatalog.PlayerPose), Need.Required(ServiceCatalog.SurfaceFootprints), Need.Required(ServiceCatalog.OrientedPresentation), Need.Required(ServiceCatalog.TraversalInput), Need.Required(ServiceCatalog.BodyHolds), Need.Required(ServiceCatalog.TestInput) });

        // ------------------------------------------------------------------ fields read and written

        internal static readonly FieldDependency LocalPlayer = Declare.Field("player.local-player",
            "The local player: the only character this machine may control, push or feed test input to.",
            Game, "Player", "m_localPlayer", Scope.Static, "Player",
            new[] { Need.Optional(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.ServerRecords), Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Wind), Need.Required(ServiceCatalog.TestInput), Need.Optional(Diagnostics), Need.Required(ServiceCatalog.Items), Need.Required(ServiceCatalog.PlayerContacts),
                Need.Required(ServiceCatalog.PlayerSpeed), Need.Required(ServiceCatalog.PlayerPose), Need.Required(ServiceCatalog.SurfaceFootprints), Need.Required(ServiceCatalog.OrientedPresentation), Need.Required(ServiceCatalog.TraversalInput), Need.Optional(ServiceCatalog.WorldClock), Need.Required(ServiceCatalog.DamageCredit) });

        internal static readonly FieldDependency Body = Declare.Field("character.body",
            "The player's rigidbody: velocity, gravity and collision mode are written through it.",
            Game, "Character", "m_body", Scope.Instance, "UnityEngine.Rigidbody", new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Wind), Need.Required(ServiceCatalog.Bodies) });

        internal static readonly FieldDependency Collider = Declare.Field("character.collider",
            "The player's capsule: its friction material is zeroed while a controller drives the body.",
            Game, "Character", "m_collider", Scope.Instance, "UnityEngine.CapsuleCollider", MotionOnly);

        internal static readonly FieldDependency NView = Declare.Field("character.nview",
            "The player's network view, for the ownership check.",
            Game, "Character", "m_nview", Scope.Instance, "ZNetView", new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Health), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Required(ServiceCatalog.PlayerContacts), Need.Required(ServiceCatalog.PlayerPose), Need.Required(ServiceCatalog.SurfaceFootprints), Need.Required(ServiceCatalog.OrientedPresentation), Need.Required(ServiceCatalog.TraversalInput), Need.Required(ServiceCatalog.PeerChannel), Need.Required(ServiceCatalog.TestInput) });

        internal static readonly FieldDependency ZAnim = Declare.Field("character.zanim",
            "The synchronised animator: a driven player's pose is written here so other players see it.",
            Game, "Character", "m_zanim", Scope.Instance, "ZSyncAnimation", new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.PlayerPose) });

        internal static readonly FieldDependency MoveDir = Declare.Field("character.move-dir",
            "World-space movement input: read as steering by a controller, overwritten by test input.",
            Game, "Character", "m_moveDir", Scope.Instance, "UnityEngine.Vector3",
            new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.TestInput), Need.Required(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.BodyHolds) });

        internal static readonly FieldDependency LastGroundNormal = Declare.Field("character.last-ground-normal",
            "Surface normal under the player, for projecting forces onto the ground.",
            Game, "Character", "m_lastGroundNormal", Scope.Instance, "UnityEngine.Vector3", new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.SurfaceFootprints) });

        internal static readonly FieldDependency HasGroundContact = Declare.Field("character.has-ground-contact",
            "The contact flag UpdateGroundContact tests before judging and consuming a fall.",
            Game, "Character", "m_groundContact", Scope.Instance, "bool", MotionOptional);

        internal static readonly FieldDependency GroundContactNormal = Declare.Field("character.ground-contact-normal",
            "The normal selected by the native solver for the upcoming landing.",
            Game, "Character", "m_groundContactNormal", Scope.Instance, "UnityEngine.Vector3", MotionOptional);

        internal static readonly FieldDependency CurrentGroundCollider = Declare.Field("character.current-ground-collider",
            "Ground collider in the latest solve. Cleared after consumption, so a current-contact query excludes ground grace.",
            Game, "Character", "m_lowestContactCollider", Scope.Instance, "UnityEngine.Collider", MotionOptional);

        internal static readonly FieldDependency LastGroundBody = Declare.Field("character.last-ground-body",
            "The moving body the player last stood on (a ship, a cart), whose velocity a controller's frame reports as the support velocity.",
            Game, "Character", "m_lastGroundBody", Scope.Instance, "UnityEngine.Rigidbody", new[] { Need.Optional(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies) });

        internal static readonly FieldDependency LastGroundTouch = Declare.Field("character.last-ground-touch",
            "Seconds since the last ground contact (the game's own ground test adds a 0.2 s grace on top); reported in frames.",
            Game, "Character", "m_lastGroundTouch", Scope.Instance, "float", new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.SurfaceFootprints) });

        internal static readonly FieldDependency LastAttachBody = Declare.Field("character.last-attach-body",
            "The ship the game anchors a standing player to (ship-local position kept in ApplyGroundForce, which a Drive skips); cleared while driven so the game takes a fresh anchor at release.",
            Game, "Character", "m_lastAttachBody", Scope.Instance, "UnityEngine.Rigidbody", MotionOptional);

        internal static readonly FieldDependency MaxAirAltitude = Declare.Field("character.max-air-altitude",
            "Highest point since leaving the ground: reset while driven so landing damage counts only from release.",
            Game, "Character", "m_maxAirAltitude", Scope.Instance, "float", MotionOnly);

        internal static readonly FieldDependency SwimTimer = Declare.Field("character.swim-timer",
            "Seconds since leaving swim depth: held at the exit threshold so a driven player is not stuck in swim state.",
            Game, "Character", "m_swimTimer", Scope.Instance, "float", MotionOnly);

        internal static readonly FieldDependency CurrentVel = Declare.Field("character.current-vel",
            "Vanilla's smoothed walking velocity: zeroed while driven, seeded from the real velocity on release.",
            Game, "Character", "m_currentVel", Scope.Instance, "UnityEngine.Vector3", new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.BodyHolds) });

        internal static readonly FieldDependency CurrentTurnVel = Declare.Field("character.current-turn-vel",
            "Smoothed turning speed, written while driven so the turn animation stays continuous.",
            Game, "Character", "m_currentTurnVel", Scope.Instance, "float", MotionOnly);

        internal static readonly FieldDependency CurrentTurnVelChange = Declare.Field("character.current-turn-vel-change",
            "Smoothing state that goes with m_currentTurnVel.",
            Game, "Character", "m_currentTurnVelChange", Scope.Instance, "float", MotionOnly);

        internal static readonly FieldDependency LastPos = Declare.Field("character.last-pos",
            "Last position, updated while driven as the replaced branch would.",
            Game, "Character", "m_lastPos", Scope.Instance, "UnityEngine.Vector3", MotionOnly);

        internal static readonly FieldDependency RunSpeed = Declare.Field("character.run-speed",
            "Native run speed: the speed below which a released player is handed back to vanilla walking.",
            Game, "Character", "m_runSpeed", Scope.Instance, "float", MotionOnly);

        internal static readonly FieldDependency TurnSpeed = Declare.Field("character.turn-speed",
            "Native turn speed, used when turning a driven player.",
            Game, "Character", "m_turnSpeed", Scope.Instance, "float", MotionOnly);

        // ------------------------------------------------------------------ pose sync

        internal static readonly MethodDependency AnimatorGetHash = Declare.Method("zsyncanimation.get-hash",
            "Turns an animator parameter name into the id the synchronised animator takes.",
            Game, "ZSyncAnimation", "GetHash", Scope.Static, "int", new[] { "string" }, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.PlayerPose) });

        internal static readonly MethodDependency AnimatorSetFloat = Declare.Method("zsyncanimation.set-float",
            "Writes a float pose parameter for a driven player.",
            Game, "ZSyncAnimation", "SetFloat", Scope.Instance, "void", new[] { "int", "float" }, MotionOnly);

        internal static readonly MethodDependency AnimatorSetBool = Declare.Method("zsyncanimation.set-bool",
            "Writes a bool pose parameter for a driven player.",
            Game, "ZSyncAnimation", "SetBool", Scope.Instance, "void", new[] { "int", "bool" }, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.PlayerPose) });

        // A missing parameter only spoils the look of a driven player, so these are optional. turn_speed, flying, skating and
        // skategliding are written by the game on every Character but exist only on creature controllers: the player's has
        // never had them (writing one does nothing), so their absence on the local player is normal (CreatureAnimatorParameter).
        internal static readonly NamedKeyDependency ForwardSpeed = Declare.AnimatorParameter("animator.forward-speed",
            "Zeroed while driven so the legs do not run in mid-air.", "forward_speed", AnimatorParameterType.Float, Game, "Character", MotionOptional);
        internal static readonly NamedKeyDependency SidewaySpeed = Declare.AnimatorParameter("animator.sideway-speed",
            "Zeroed while driven.", "sideway_speed", AnimatorParameterType.Float, Game, "Character", MotionOptional);
        internal static readonly NamedKeyDependency TurnSpeedParam = Declare.CreatureAnimatorParameter("animator.turn-speed",
            "Carries the driven player's turning speed.", "turn_speed", AnimatorParameterType.Float, Game, "Character", MotionOptional);
        internal static readonly NamedKeyDependency InWater = Declare.AnimatorParameter("animator.in-water",
            "Swim pose for a driven player in deep water.", "inWater", AnimatorParameterType.Bool, Game, "Character", MotionOptional);
        internal static readonly NamedKeyDependency Falling = Declare.AnimatorParameter("animator.falling",
            "Clear the falling animation while a controller supports the feet.", "falling", AnimatorParameterType.Bool, Game, "Character", MotionOptional);
        internal static readonly NamedKeyDependency OnGround = Declare.AnimatorParameter("animator.on-ground",
            "Ground or airborne pose for a driven player.", "onGround", AnimatorParameterType.Bool, Game, "Character", MotionOptional);
        internal static readonly NamedKeyDependency Encumbered = Declare.AnimatorParameter("animator.encumbered",
            "Cleared while driven.", "encumbered", AnimatorParameterType.Bool, Game, "Character", MotionOptional);
        internal static readonly NamedKeyDependency Flying = Declare.CreatureAnimatorParameter("animator.flying",
            "Cleared while driven.", "flying", AnimatorParameterType.Bool, Game, "Character", MotionOptional);
        internal static readonly NamedKeyDependency Slipping = Declare.AnimatorParameter("animator.slipping",
            "Cleared while driven; a sliding pose may set it.", "slipping", AnimatorParameterType.Bool, Game, "Character", MotionOptional);
        internal static readonly NamedKeyDependency Skating = Declare.CreatureAnimatorParameter("animator.skating",
            "Cleared while driven; a sliding pose may set it.", "skating", AnimatorParameterType.Bool, Game, "Character", MotionOptional);
        internal static readonly NamedKeyDependency SkateGliding = Declare.CreatureAnimatorParameter("animator.skate-gliding",
            "Cleared while driven.", "skategliding", AnimatorParameterType.Bool, Game, "Character", MotionOptional);

        // ------------------------------------------------------------------ engine physics members written while driving

        internal static readonly PropertyDependency LinearVelocity = Declare.Property("rigidbody.linear-velocity",
            "Read and written every driven tick (renamed from 'velocity' in Unity 6, the kind of change this guards).",
            Physics, "UnityEngine.Rigidbody", "linearVelocity", Scope.Instance, "UnityEngine.Vector3", get: true, set: true, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Wind), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies), Need.Optional(ServiceCatalog.BodyHolds) });

        internal static readonly PropertyDependency AngularVelocity = Declare.Property("rigidbody.angular-velocity",
            "Zeroed while driven so the capsule does not tumble.",
            Physics, "UnityEngine.Rigidbody", "angularVelocity", Scope.Instance, "UnityEngine.Vector3", get: true, set: true,
            new[] { Need.Required(ServiceCatalog.Motion), Need.Optional(ServiceCatalog.LooseBodies) });

        internal static readonly PropertyDependency UseGravity = Declare.Property("rigidbody.use-gravity",
            "Engine gravity is switched off while a controller integrates gravity itself, and restored after.",
            Physics, "UnityEngine.Rigidbody", "useGravity", Scope.Instance, "bool", get: true, set: true, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies) });

        internal static readonly PropertyDependency CollisionDetectionMode = Declare.Property("rigidbody.collision-detection-mode",
            "Continuous collision detection while driven at speed, restored on release.",
            Physics, "UnityEngine.Rigidbody", "collisionDetectionMode", Scope.Instance, "UnityEngine.CollisionDetectionMode", get: true, set: true, MotionOnly);

        internal static readonly PropertyDependency IsKinematic = Declare.Property("rigidbody.is-kinematic",
            "A kinematic body is never driven.",
            Physics, "UnityEngine.Rigidbody", "isKinematic", Scope.Instance, "bool", get: true, set: false, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies) });

        internal static readonly PropertyDependency ColliderMaterial = Declare.Property("collider.material",
            "The capsule's friction material, zeroed while driven.",
            Physics, "UnityEngine.Collider", "material", Scope.Instance, "UnityEngine.PhysicsMaterial", get: true, set: false, MotionOnly);

        internal static readonly PropertyDependency StaticFriction = Declare.Property("physics-material.static-friction",
            "Zeroed while driven.", Physics, "UnityEngine.PhysicsMaterial", "staticFriction", Scope.Instance, "float", get: true, set: true, MotionOnly);

        internal static readonly PropertyDependency DynamicFriction = Declare.Property("physics-material.dynamic-friction",
            "Zeroed while driven.", Physics, "UnityEngine.PhysicsMaterial", "dynamicFriction", Scope.Instance, "float", get: true, set: true, MotionOnly);

        internal static readonly PropertyDependency FrictionCombine = Declare.Property("physics-material.friction-combine",
            "Set to minimum while driven so the ground cannot grip a driven player.",
            Physics, "UnityEngine.PhysicsMaterial", "frictionCombine", Scope.Instance, "UnityEngine.PhysicsMaterialCombine", get: true, set: true, MotionOnly);

        internal static readonly PropertyDependency Gravity = Declare.Property("physics.gravity",
            "World gravity vector handed to controllers that integrate gravity themselves.",
            Physics, "UnityEngine.Physics", "gravity", Scope.Static, "UnityEngine.Vector3", get: true, set: false, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies) });

        // ------------------------------------------------------------------ physics read for controller contacts

        internal static readonly MethodDependency OnCollisionStay = Declare.Method("character.on-collision-stay",
            "Watched: the game's own ground-contact rule, which the contact probe copies to mark ground contacts.",
            Game, "Character", "OnCollisionStay", Scope.Instance, "void", new[] { "UnityEngine.Collision" }, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies) });

        internal static readonly MethodDependency CollisionGetContacts = Declare.Method("collision.get-contacts",
            "Reads a collision's contact points into a reused buffer (no allocation).",
            Physics, "UnityEngine.Collision", "GetContacts", Scope.Instance, "int", new[] { "UnityEngine.ContactPoint[]" }, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies) });

        private static readonly Need[] ContactNeeds = { Need.Required(ServiceCatalog.PlayerContacts) };
        internal static readonly MethodDependency ContactMatrix = Declare.Method("contacts.layer-matrix",
            "Identify character layers which require overlap entry detection.", Physics, "UnityEngine.Physics",
            "GetIgnoreLayerCollision", Scope.Static, "bool", new[] { "int", "int" }, ContactNeeds);
        internal static readonly MethodDependency ContactSpeed = Declare.Method("contacts.character-velocity",
            "Read simulated or replicated body velocity at overlap entry.", Game, "Character", "GetVelocity",
            Scope.Instance, "UnityEngine.Vector3", new string[0], ContactNeeds);

        internal static readonly PropertyDependency RelativeVelocity = Declare.Property("collision.relative-velocity",
            "Measure impact speed on entry before sustained contact.",
            Physics, "UnityEngine.Collision", "relativeVelocity", Scope.Instance, "UnityEngine.Vector3", true, false, new[] { Need.Required(ServiceCatalog.PlayerContacts) });

        internal static readonly PropertyDependency CollisionRigidbody = Declare.Property("collision.rigidbody",
            "The other body in a contact, for its velocity and mass.",
            Physics, "UnityEngine.Collision", "rigidbody", Scope.Instance, "UnityEngine.Rigidbody", get: true, set: false, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.PlayerContacts) });

        internal static readonly PropertyDependency ContactNormal = Declare.Property("contact-point.normal",
            "A contact's normal.", Physics, "UnityEngine.ContactPoint", "normal", Scope.Instance, "UnityEngine.Vector3", get: true, set: false, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies) });

        internal static readonly PropertyDependency ContactPointPosition = Declare.Property("contact-point.point",
            "A contact's position.", Physics, "UnityEngine.ContactPoint", "point", Scope.Instance, "UnityEngine.Vector3", get: true, set: false, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies) });

        internal static readonly MethodDependency GetPointVelocity = Declare.Method("rigidbody.get-point-velocity",
            "A surface's own velocity at a contact, and the support velocity under the player's feet.",
            Physics, "UnityEngine.Rigidbody", "GetPointVelocity", Scope.Instance, "UnityEngine.Vector3", new[] { "UnityEngine.Vector3" }, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies) });

        internal static readonly PropertyDependency Mass = Declare.Property("rigidbody.mass",
            "Mass ratio of the player to a dynamic surface it hits.",
            Physics, "UnityEngine.Rigidbody", "mass", Scope.Instance, "float", get: true, set: false, new[] { Need.Required(ServiceCatalog.Motion), Need.Required(ServiceCatalog.Bodies), Need.Required(ServiceCatalog.LooseBodies) });

        internal static readonly PropertyDependency CapsuleRadius = Declare.Property("capsule-collider.radius",
            "The player's capsule radius, in the copied ground-contact rule.",
            Physics, "UnityEngine.CapsuleCollider", "radius", Scope.Instance, "float", get: true, set: false, MotionOnly);

        internal static readonly PropertyDependency CapsuleCenter = Declare.Property("capsule-collider.center",
            "The player's capsule centre, in the copied ground-contact rule.",
            Physics, "UnityEngine.CapsuleCollider", "center", Scope.Instance, "UnityEngine.Vector3", get: true, set: false, MotionOnly);

        // ------------------------------------------------------------------ assumptions only a running game can verify

        internal static readonly AssumptionDependency OwnerOnlyReachesMotion = Declare.Assumption("motion.assume.owner-only",
            "Lets the motion hooks skip remote players with a cheap check instead of re-deriving ownership.",
            "CustomFixedUpdate calls UpdateMotion only for characters this machine owns; remote players never enter the walking or swimming branches here.",
            "volund.motion.remote-player-untouched", new Dependency[] { CustomFixedUpdate, UpdateMotion }, MotionOnly);

        internal static readonly AssumptionDependency FrictionResetEachTick = Declare.Assumption("motion.assume.friction-reset",
            "A controller zeroes friction each tick and relies on the game to restore it after release.",
            "UpdateMotion resets the collider's friction material every tick before dispatching to walking or swimming, so a zero-friction write lasts one tick.",
            "volund.motion.friction-restored-on-release", new Dependency[] { UpdateMotion }, MotionOnly);

        internal static readonly AssumptionDependency SwimExitGrace = Declare.Assumption("motion.assume.swim-exit-grace",
            "Why the swimming branch must be hooked too, and why m_swimTimer is held at 0.5 while driven.",
            "UpdateMotion keeps choosing UpdateSwimming while m_swimTimer is below 0.5 seconds after leaving swim depth.",
            "volund.motion.swim-exit", new Dependency[] { UpdateMotion, UpdateSwimming }, MotionOnly);

        internal static readonly AssumptionDependency GroundForceInsideWalking = Declare.Assumption("motion.assume.ground-force-once",
            "Drift added at ApplyGroundForce applies exactly once, and replacing walking also removes it.",
            "UpdateWalking calls ApplyGroundForce exactly once per tick, and nothing else calls it for a walking player.",
            "volund.motion.walk-drift-once", new Dependency[] { UpdateWalking, ApplyGroundForce }, MotionAndWind);

        internal static readonly AssumptionDependency CutsceneTag = Declare.Assumption("motion.assume.cutscene-tag",
            "Admission refuses a player whose animator is in, or transitioning into, a state tagged \"cutscene\", which the game treats as a cutscene a tick later.",
            "Player.InCutscene is true while the animator's current state is tagged \"cutscene\" (read through a per-frame cache).",
            "volund.motion.no-claim-in-cutscene", new Dependency[] { InCutscene }, MotionOnly);

        internal static readonly AssumptionDependency GroundContactRule = Declare.Assumption("motion.assume.ground-contact-rule",
            "Contacts are marked as ground with the game's own test, so a controller judges the same contacts the game's landing damage covers.",
            "Character.OnCollisionStay counts a contact as ground when |normal.y| > 0.1, it is less than the capsule radius above the feet and below the capsule centre.",
            "volund.motion.landing-damage-credit", new Dependency[] { OnCollisionStay }, MotionOnly);

        internal static readonly AssumptionDependency LandingDamageFromMaxAltitude = Declare.Assumption("motion.assume.landing-damage",
            "Writing m_maxAirAltitude is how a controller sets the landing damage after release.",
            "Landing damage is computed in UpdateGroundContact from m_maxAirAltitude minus the landing height.",
            "volund.motion.landing-damage-credit", new Dependency[] { UpdateGroundContact }, MotionOptional);
    }
}
