using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Volund.Control;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Game
{
    /// <summary>
    /// The owner adapter behind <see cref="PlayerMotion"/>: the only code that writes the local player's body for a
    /// controller. Hooks (client only): UpdateMotion prefix (authority and gates before the game picks a branch),
    /// UpdateWalking and UpdateSwimming prefixes (one step per tick, in the branch actually taken), ApplyGroundForce
    /// postfix (Walk drift, once), UpdateSinkingPlatform prefix (suppressed with the rest of a refused tick), and the
    /// hand-over points (death, teleport, attach, sleep, destroy). A per-frame watchdog catches what physics no longer
    /// reaches.
    ///
    /// Consumer callbacks (gates, payment, steps, wind samples, end notifications) are held in wrapper types and run only
    /// through <see cref="Callbacks.Guard"/>: nothing re-enters, and releases, registration changes and unloading they
    /// request are applied when they return. After every callback one decision (<see cref="MotionArbiter.Verify"/> with
    /// <see cref="AuthorityFor"/>, and no pending shutdown) decides whether to go on; if not, one exit
    /// (<c>ITickPort.Refuse</c>) writes nothing to the player and suppresses the game's branch and the rest of
    /// UpdateMotion for that tick (the game passed its own ownership check before calling it).
    /// </summary>
    internal static class MotionDriver
    {
        // ------------------------------------------------------------------ bindings (resolved lazily from the registry)

        private static readonly GameStaticField<Player> s_localPlayer = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private static readonly GameField<Character, Rigidbody> s_body = Bind.Field<Character, Rigidbody>(MotionDependencies.Body);
        private static readonly GameField<Character, CapsuleCollider> s_collider = Bind.Field<Character, CapsuleCollider>(MotionDependencies.Collider);
        private static readonly GameField<Character, ZNetView> s_nview = Bind.Field<Character, ZNetView>(MotionDependencies.NView);
        private static readonly GameField<Character, ZSyncAnimation> s_zanim = Bind.Field<Character, ZSyncAnimation>(MotionDependencies.ZAnim);
        private static readonly GameField<Character, Vector3> s_moveDir = Bind.Field<Character, Vector3>(MotionDependencies.MoveDir);
        private static readonly GameField<Character, Vector3> s_lastGroundNormal = Bind.Field<Character, Vector3>(MotionDependencies.LastGroundNormal);
        private static readonly GameField<Character, bool> s_hasGroundContact = Bind.Field<Character, bool>(MotionDependencies.HasGroundContact);
        private static readonly GameField<Character, Vector3> s_groundContactNormal = Bind.Field<Character, Vector3>(MotionDependencies.GroundContactNormal);
        private static readonly GameField<Character, Collider> s_groundContact = Bind.Field<Character, Collider>(MotionDependencies.CurrentGroundCollider);
        private static readonly GameField<Character, Rigidbody> s_lastGroundBody = Bind.Field<Character, Rigidbody>(MotionDependencies.LastGroundBody);
        private static readonly GameField<Character, float> s_lastGroundTouch = Bind.Field<Character, float>(MotionDependencies.LastGroundTouch);
        private static readonly GameField<Character, float> s_maxAirAltitude = Bind.Field<Character, float>(MotionDependencies.MaxAirAltitude);
        private static readonly GameField<Character, float> s_swimTimer = Bind.Field<Character, float>(MotionDependencies.SwimTimer);
        private static readonly GameField<Character, Vector3> s_currentVel = Bind.Field<Character, Vector3>(MotionDependencies.CurrentVel);
        private static readonly GameField<Character, float> s_currentTurnVel = Bind.Field<Character, float>(MotionDependencies.CurrentTurnVel);
        private static readonly GameField<Character, float> s_currentTurnVelChange = Bind.Field<Character, float>(MotionDependencies.CurrentTurnVelChange);
        private static readonly GameField<Character, Vector3> s_lastPos = Bind.Field<Character, Vector3>(MotionDependencies.LastPos);
        private static readonly GameField<Character, float> s_runSpeed = Bind.Field<Character, float>(MotionDependencies.RunSpeed);
        private static readonly GameField<Character, float> s_turnSpeed = Bind.Field<Character, float>(MotionDependencies.TurnSpeed);

        private static readonly GameMethod<Func<Character, bool>> s_isOnGround = Bind.Method<Func<Character, bool>>(MotionDependencies.IsOnGround);
        private static readonly GameMethod<Func<Character, bool>> s_inWater = Bind.Method<Func<Character, bool>>(MotionDependencies.WaterContact);
        private static readonly GameMethod<Func<Character, bool>> s_inSwimDepth = Bind.Method<Func<Character, bool>>(MotionDependencies.InLiquidSwimDepth);
        private static readonly GameMethod<Func<Character, bool>> s_isSwimming = Bind.Method<Func<Character, bool>>(MotionDependencies.IsSwimming);
        private static readonly GameMethod<Func<Character, Vector3>> s_centerPoint = Bind.Method<Func<Character, Vector3>>(MotionDependencies.GetCenterPoint);
        private static readonly GameMethod<Func<Character, bool>> s_isDead = Bind.Method<Func<Character, bool>>(MotionDependencies.IsDead);
        private static readonly GameMethod<Func<Character, bool>> s_isTeleporting = Bind.Method<Func<Character, bool>>(MotionDependencies.IsTeleporting);
        private static readonly GameMethod<Func<Character, bool>> s_isDebugFlying = Bind.Method<Func<Character, bool>>(MotionDependencies.IsDebugFlying);
        private static readonly GameMethod<Func<Character, bool>> s_isAttached = Bind.Method<Func<Character, bool>>(MotionDependencies.IsAttached);
        private static readonly GameMethod<Func<Character, bool>> s_isRiding = Bind.Method<Func<Character, bool>>(MotionDependencies.IsRiding);
        private static readonly GameMethod<Func<Character, bool>> s_isSitting = Bind.Method<Func<Character, bool>>(MotionDependencies.IsSitting);
        private static readonly GameMethod<Func<Character, bool>> s_isEncumbered = Bind.Method<Func<Character, bool>>(MotionDependencies.IsEncumbered);
        private static readonly GameMethod<Func<Character, bool>> s_inBed = Bind.Method<Func<Character, bool>>(MotionDependencies.InBed);
        private static readonly GameMethod<Func<Character, bool>> s_inCutscene = Bind.Method<Func<Character, bool>>(MotionDependencies.InCutscene);
        private static readonly GameMethod<Func<Character, bool>> s_inIntro = Bind.Method<Func<Character, bool>>(WindDependencies.InIntro);
        private static readonly GameMethod<Func<Character, bool>> s_isCrouching = Bind.Method<Func<Character, bool>>(WindDependencies.IsCrouching);
        private static readonly GameMethod<Func<Player, bool>> s_isSleeping = Bind.Method<Func<Player, bool>>(MotionDependencies.PlayerIsSleeping);
        private static readonly GameMethod<Func<Player, IDoodadController>> s_doodad = Bind.Method<Func<Player, IDoodadController>>(MotionDependencies.PlayerGetDoodadController);
        private static readonly GameMethod<Func<Character, bool>> s_alwaysRotateCamera = Bind.Method<Func<Character, bool>>(MotionDependencies.AlwaysRotateCamera);
        private static readonly GameMethod<Func<Character, float, float, bool, float>> s_updateRotation = Bind.Method<Func<Character, float, float, bool, float>>(MotionDependencies.UpdateRotation);
        private static readonly GameMethod<Action<Character>> s_updateEyeRotation = Bind.Method<Action<Character>>(MotionDependencies.UpdateEyeRotation);
        private static readonly GameMethod<Func<ZNetView, bool>> s_viewValid = Bind.Method<Func<ZNetView, bool>>(MotionDependencies.ZNetViewIsValid);
        private static readonly GameMethod<Func<ZNetView, bool>> s_viewOwner = Bind.Method<Func<ZNetView, bool>>(MotionDependencies.ZNetViewIsOwner);
        private static readonly GameMethod<Func<string, int>> s_getHash = Bind.Method<Func<string, int>>(MotionDependencies.AnimatorGetHash);
        private static readonly GameMethod<Action<ZSyncAnimation, int, float>> s_setFloat = Bind.Method<Action<ZSyncAnimation, int, float>>(MotionDependencies.AnimatorSetFloat);
        private static readonly GameMethod<Action<ZSyncAnimation, int, bool>> s_setBool = Bind.Method<Action<ZSyncAnimation, int, bool>>(MotionDependencies.AnimatorSetBool);

        private static readonly GameAccessor<Rigidbody, Vector3> s_linearVelocity = Bind.Accessor<Rigidbody, Vector3>(MotionDependencies.LinearVelocity);
        private static readonly GameAccessor<Rigidbody, Vector3> s_angularVelocity = Bind.Accessor<Rigidbody, Vector3>(MotionDependencies.AngularVelocity);
        private static readonly GameAccessor<Rigidbody, bool> s_useGravity = Bind.Accessor<Rigidbody, bool>(MotionDependencies.UseGravity);
        private static readonly GameAccessor<Rigidbody, CollisionDetectionMode> s_ccd = Bind.Accessor<Rigidbody, CollisionDetectionMode>(MotionDependencies.CollisionDetectionMode);
        private static readonly GameAccessor<Rigidbody, bool> s_isKinematic = Bind.Accessor<Rigidbody, bool>(MotionDependencies.IsKinematic);
        private static readonly GameAccessor<Collider, PhysicsMaterial> s_material = Bind.Accessor<Collider, PhysicsMaterial>(MotionDependencies.ColliderMaterial);
        private static readonly GameAccessor<PhysicsMaterial, float> s_staticFriction = Bind.Accessor<PhysicsMaterial, float>(MotionDependencies.StaticFriction);
        private static readonly GameAccessor<PhysicsMaterial, float> s_dynamicFriction = Bind.Accessor<PhysicsMaterial, float>(MotionDependencies.DynamicFriction);
        private static readonly GameAccessor<PhysicsMaterial, PhysicsMaterialCombine> s_frictionCombine = Bind.Accessor<PhysicsMaterial, PhysicsMaterialCombine>(MotionDependencies.FrictionCombine);
        private static readonly GameStaticGetter<Vector3> s_gravity = Bind.StaticGetter<Vector3>(MotionDependencies.Gravity);
        private static readonly GameField<Character, Animator> s_animator = Bind.Field<Character, Animator>(DiagnosticsDependencies.Animator);
        private static readonly GameField<Character, Rigidbody> s_lastAttachBody = Bind.Field<Character, Rigidbody>(MotionDependencies.LastAttachBody);

        /// <summary>The game leaves the swimming branch once m_swimTimer reaches this (motion.assume.swim-exit-grace).</summary>
        private const float SwimExitSeconds = 0.5f;

        private const int MaxContacts = 32;

        // ------------------------------------------------------------------ state (one controlled player at most)

        private static CallbackGuard Guard => Callbacks.Guard;

        private static readonly MotionArbiter s_arbiter = new MotionArbiter(Teardown, m => VolundPlugin.Warn(m), Callbacks.Guard)
        {
            Authority = AuthorityFor,
            AdmissionCheck = AdmissionBlocked,
        };
        private static readonly Action<LeaseCore> s_prepare = Prepare;
        private static readonly Action<LeaseCore> s_install = Install;

        private static bool s_installed;
        private static volatile bool s_usable;
        private static bool s_landingHookInstalled;
        internal static bool HoldAvailable => s_usable && s_landingHookInstalled;

        // The claim being admitted (read by Prepare and Install).
        private static Player s_admitPlayer;
        private static StepCallback s_admitStep;

        /// <summary>The player a lease holds (null when none). Compared by reference in every hook.</summary>
        private static Player s_player;
        private static Rigidbody s_playerBody;
        private static CapsuleCollider s_playerCollider;

        // ---- The body's hand-over state. Belongs to the body, not to a holder: survives pre-emption until the game
        // ---- takes the player back. Only what the game never rewrites by itself is restored at exit (gravity, which it
        // ---- sets only in its walking and swimming branches, and collision mode); friction and combine it sets again
        // ---- on every step, so Volund just stops writing them. The slipping pose the game sets only in walking: a
        // ---- sliding pose Volund left set is written back to its default (false) once when swimming takes over.
        private static bool s_gravityChanged, s_gravityBefore, s_gravityWritten;
        private static bool s_ccdChanged;
        private static CollisionDetectionMode s_ccdBefore;
        private const CollisionDetectionMode CcdOurs = CollisionDetectionMode.ContinuousDynamic;
        /// <summary>The last write was a Drive: the game's walking velocity must be seeded when it takes over.</summary>
        private static bool s_bodyDrove;
        /// <summary>The game's walking received a Walk drift its own velocity lacks: seed it at exit too.</summary>
        private static bool s_bodyDrifted;
        /// <summary>The last Drive held the fall reference: the descent so far must be credited when the game judges falls again.</summary>
        private static bool s_bodyHeldFall;
        /// <summary>Volund's last pose write set the slipping pose (a sliding Drive).</summary>
        private static bool s_slippingSet;

        // ---- The current lease's own history (reset for each new lease).
        private static bool s_lastWasDrive;
        /// <summary>The pose of the last Drive (meaningful while <see cref="s_lastWasDrive"/>).</summary>
        private static MotionPose s_lastPose;
        private static double s_lastDriveTime = -1;
        private static Vector3 s_lastCommand;
        private static HeldMomentum s_hold;
        internal static bool HoldingStill(Player player) => s_hold.Active && ReferenceEquals(player, s_player);

        private static System.Numerics.Vector3 Numerics(Vector3 v) => new System.Numerics.Vector3(v.x, v.y, v.z);

        private static Vector3 HoldVelocity(Vector3 solved, out bool displaced)
        {
            var v = s_hold.Resume(Numerics(s_playerBody.position), Numerics(solved), out displaced);
            return new Vector3(v.X, v.Y, v.Z);
        }

        private static void ReturnHeldVelocity(bool writable)
        {
            if (!s_hold.Active) return;
            if (writable) s_linearVelocity.Set(s_playerBody, HoldVelocity(s_linearVelocity.Get(s_playerBody), out _));
            s_hold = default;
        }
        private static BodyMode s_lastBody;

        // Walk drift for the current tick.
        private static Vector3 s_drift;
        private static double s_driftTime = -1;

        // Contacts of the step after the last Drive.
        private static readonly MotionContact[] s_contacts = new MotionContact[MaxContacts];
        private static int s_contactCount;
        private static bool s_recording;

        // A tick refused after a callback: the game's branch and the rest of UpdateMotion are skipped for this player.
        private static Character s_refused;
        private static double s_refusedTime = -1;

        // Frame and command of the step in progress.
        private static FrameData s_frame;
        private static MotionCommand s_command;
        private static bool s_velocityWritten;
        private static bool s_resolved;

        private static int s_hashForward, s_hashSideway, s_hashTurn, s_hashInWater, s_hashFalling, s_hashOnGround, s_hashEncumbered,
            s_hashFlying, s_hashSlipping, s_hashSkating, s_hashSkateGliding, s_cutsceneTag;
        // Animator parameters the in-game probe found missing are not written.
        private static bool s_wForward, s_wSideway, s_wTurn, s_wInWater, s_wFalling, s_wOnGround, s_wEncumbered, s_wFlying, s_wSlipping, s_wSkating, s_wSkateGliding;

        // ------------------------------------------------------------------ lifecycle

        /// <summary>
        /// Installs the required client hooks together, then the optional landing hook for Hold.
        /// Opens admission again when the plugin is recreated in the same session.
        /// </summary>
        internal static void Install(bool headless)
        {
            s_arbiter.Reopen();
            ServiceStates.Changed -= OnStatusChanged;
            ServiceStates.Changed += OnStatusChanged;
            s_usable = Api.IsUsable(ServiceNames.Motion);
            if (headless)
            {
                VolundPlugin.LogInfo("Volund motion: dedicated server (no local player); player motion hooks not installed.");
                return;
            }
            if (!s_usable) return;
            var hooks = new List<Hook>();
            bool ok =
                Add(hooks, Hooks.Prefix(ServiceCatalog.Motion, MotionDependencies.UpdateMotion, Patch(nameof(UpdateMotionPrefix)))) &&
                Add(hooks, Hooks.Prefix(ServiceCatalog.Motion, MotionDependencies.UpdateWalking, Patch(nameof(UpdateWalkingPrefix)))) &&
                Add(hooks, Hooks.Prefix(ServiceCatalog.Motion, MotionDependencies.UpdateSwimming, Patch(nameof(UpdateSwimmingPrefix)))) &&
                Add(hooks, Hooks.Prefix(ServiceCatalog.Motion, MotionDependencies.UpdateSinkingPlatform, Patch(nameof(UpdateSinkingPlatformPrefix)))) &&
                Add(hooks, Hooks.Postfix(ServiceCatalog.Motion, MotionDependencies.ApplyGroundForce, Patch(nameof(ApplyGroundForcePostfix)))) &&
                Add(hooks, Hooks.Prefix(ServiceCatalog.Motion, MotionDependencies.PlayerOnDeath, Patch(nameof(OnDeathPrefix)))) &&
                Add(hooks, Hooks.Postfix(ServiceCatalog.Motion, MotionDependencies.PlayerTeleportTo, Patch(nameof(TeleportToPostfix)))) &&
                Add(hooks, Hooks.Prefix(ServiceCatalog.Motion, MotionDependencies.PlayerAttachStart, Patch(nameof(AttachStartPrefix)))) &&
                Add(hooks, Hooks.Prefix(ServiceCatalog.Motion, MotionDependencies.PlayerSetSleeping, Patch(nameof(SetSleepingPrefix)))) &&
                Add(hooks, Hooks.Prefix(ServiceCatalog.Motion, MotionDependencies.PlayerOnDestroy, Patch(nameof(OnDestroyPrefix))));
            if (!ok)
            {
                foreach (Hook h in hooks) h.Dispose();
                if (Api.IsUsable(ServiceNames.Motion))
                    ServiceStates.Fault(ServiceNames.Motion, "installing the motion hooks", new InvalidOperationException("a hook could not be installed; see the warnings above"));
                return;
            }
            s_installed = true;
            s_landingHookInstalled = TryInstallLandingHook();
        }

        private static bool TryInstallLandingHook()
        {
            if (!HeldMomentum.CanObserveLanding(MotionDependencies.UpdateGroundContact.Resolved != null,
                MotionDependencies.HasGroundContact.Resolved != null, MotionDependencies.GroundContactNormal.Resolved != null))
                return false; // The self-check names each missing member.
            try
            {
                s_hasGroundContact.Resolve();
                s_groundContactNormal.Resolve();
            }
            catch (Exception e)
            {
                VolundPlugin.Warn($"Volund motion: Hold unavailable while binding the landing contact fields: {e.Message}");
                return false;
            }
            return Hooks.Prefix(ServiceCatalog.Motion, MotionDependencies.UpdateGroundContact,
                Patch(nameof(UpdateGroundContactPrefix)), Priority.Last) != null;
        }

        /// <summary>
        /// Volund is unloading (applied by the guard once no callback runs; <see cref="CallbackGuard.ShutdownPending"/>
        /// was already set, so every decision since has been false). Closes admission, ends any holder (its end callback
        /// cannot claim), unsubscribes and drops every gate. The plugin removes the hooks right after.
        /// </summary>
        internal static void ShutdownNow()
        {
            s_arbiter.Close();
            s_installed = false;
            s_landingHookInstalled = false;
            LeaseCore core = s_arbiter.Active;
            if (core != null) s_arbiter.End(core, MotionEnd.Faulted, "Volund is unloading");
            ServiceStates.Changed -= OnStatusChanged;
            s_arbiter.Gates.Clear();
            s_frame = default;
        }

        /// <summary>Drops gates whose player object no longer exists, lease or not. Called every frame by the plugin.</summary>
        internal static void SweepRegistrations()
        {
            if (s_arbiter.Gates.Count == 0 || Guard.InCallback) return;
            int removed = s_arbiter.Gates.RemoveWhere(Gone);
            if (removed > 0) VolundPlugin.LogInfo($"Volund motion: {removed} gate(s) dropped with their player.");
        }

        internal static bool Gone(object subject) => subject is UnityEngine.Object o && o == null;

        /// <summary>
        /// The one check after every callback: provider open (the arbiter adds that), the player object alive, this
        /// machine's own valid owned local player, not in a blocked state, its body present and not kinematic. Null
        /// when Volund may go on; otherwise the end reason.
        /// </summary>
        private static MotionEnd? AuthorityFor(object subject)
        {
            var p = subject as Player;
            if (p == null) return MotionEnd.WorldLeft;
            if (!Writable(p)) return MotionEnd.OwnershipLost;
            if (BlockedReason(p) != null) return MotionEnd.Blocked;
            Rigidbody body = s_body.Get(p);
            if (body == null || s_isKinematic.Get(body)) return MotionEnd.Blocked;
            if (s_playerBody != null && ReferenceEquals(p, s_player) && !ReferenceEquals(body, s_playerBody)) return MotionEnd.Blocked;
            return null;
        }

        private static bool Add(List<Hook> hooks, Hook h)
        {
            if (h == null) return false;
            hooks.Add(h);
            return true;
        }

        private static System.Reflection.MethodInfo Patch(string name) => AccessTools.Method(typeof(MotionDriver), name);

        private static void OnStatusChanged(ServiceStatus status)
        {
            if (status.Service != ServiceNames.Motion) return;
            s_usable = status.IsUsable;
            if (!s_usable && s_arbiter.Active != null) Guard.Defer(() => s_arbiter.End(s_arbiter.Active, MotionEnd.Faulted));
        }

        /// <summary>Disables the service after an exception in Volund's own motion code.</summary>
        internal static void Fault(string what, Exception e)
        {
            s_usable = false;
            try
            {
                ServiceStates.Fault(ServiceNames.Motion, what, e);
            }
            catch
            {
                // Reporting must not throw into the game.
            }
            if (s_arbiter.Active != null) s_arbiter.End(s_arbiter.Active, MotionEnd.Faulted);
        }

        // ------------------------------------------------------------------ public operations

        internal static bool TryStart(Player player, Source source, MotionStep step, Action<MotionEnd> ended, out MotionLease lease, Func<bool> tryPay)
        {
            var result = StartCore(player, source, step, null, ended, tryPay);
            lease = result.Lease;
            return result.State != Contracts.StartState.Refused;
        }

        /// <summary>Runs a compiled portable controller. Store the lease when State is Started.</summary>
        internal static Contracts.StartResult<MotionLease> Start(Player player, Source source, Contracts.Step step,
            Action<MotionEnd> ended, Func<bool> tryPay = null) =>
            StartCore(player, source, null, step, ended, tryPay);

        private static Contracts.StartResult<MotionLease> StartCore(Player player, Source source, MotionStep step, Contracts.Step portable,
            Action<MotionEnd> ended, Func<bool> tryPay)
        {
            LastRefusal = null;
            if (!s_usable || !s_installed)
                return Refused(s_arbiter.Closed ? Contracts.Refusal.Shutdown : Contracts.Refusal.ServiceUnusable);
            if (player == null) return Refused(Contracts.Refusal.NotOwner);
            if ((step == null && portable == null) || !source.IsValid) return Refused(Contracts.Refusal.InvalidClaim);
            if (Guard.InCallback)
            {
                LastRefusal = "claims cannot be made from inside a Volund callback";
                return Refused(s_arbiter.Closed ? Contracts.Refusal.Shutdown : Contracts.Refusal.InCallback, LastRefusal);
            }
            if (s_arbiter.Closed) return Refused(Contracts.Refusal.Shutdown);
            LeaseCore core;
            try
            {
                if (!Writable(player)) return Refused(Contracts.Refusal.NotOwner);
                s_admitPlayer = player;
                s_admitStep = portable == null ? new StepCallback(step) : new StepCallback(portable);
                Admission a = s_arbiter.TryStart(player, source, ended, tryPay, s_prepare, s_install, out core);
                if (a == Admission.Vetoed || a == Admission.Blocked)
                {
                    LastRefusal = s_arbiter.LastRefusal;
                    VolundPlugin.LogInfo($"Volund motion: claim of {source} refused: {LastRefusal}");
                }
                if (a != Admission.Admitted)
                {
                    var reason = a.Reason(s_arbiter.LastAuthority);
                    return Refused(reason, a == Admission.Vetoed || a == Admission.Blocked ? LastRefusal : null);
                }
            }
            catch (Exception e)
            {
                // Only Prepare (checks, before payment) or Volund's own checks can get here: nothing was charged.
                Fault("starting a motion lease", e);
                return Refused(Contracts.Refusal.ServiceUnusable);
            }
            finally
            {
                s_admitPlayer = null;
                s_admitStep = null;
            }
            // Admitted and paid; it may already have ended during admission (its end callback has then run).
            var lease = (MotionLease)core.Payload;
            if (core.IsActive) VolundPlugin.LogInfo($"Volund motion: {source} holds the local player.");
            return new Contracts.StartResult<MotionLease>(core.IsActive ? Contracts.StartState.Started :
                    Contracts.StartState.EndedImmediately, lease, Contracts.Refusal.None, core.EndDetail);
        }

        private static Contracts.StartResult<MotionLease> Refused(Contracts.Refusal reason, string detail = null) =>
            new Contracts.StartResult<MotionLease>(Contracts.StartState.Refused, null, reason, detail);

        /// <summary>
        /// Before payment: checks only. Builds the handle and resolves every binding without invoking any game member
        /// that could change something (the collider's material getter, for one, can create a material); changes nothing
        /// in the game.
        /// </summary>
        private static void Prepare(LeaseCore core)
        {
            core.Payload = new MotionLease(core, s_admitStep);
            if (s_body.Get(s_admitPlayer) == null || s_admitPlayer.gameObject == null) throw new InvalidOperationException("the player has no body to drive");
            ResolveBindings();
            if (s_hashForward == 0) HashParameters();
            RefreshParameterFlags();
        }

        /// <summary>
        /// After payment and the decision that follows it, with the lease active: takes the body (collision mode, contact
        /// probe) if no earlier lease holds it, resolving the body now (the payment may have changed it), and starts the
        /// new holder's history. A failure here ends the paid lease at once (Faulted).
        /// </summary>
        private static void Install(LeaseCore core)
        {
            if (!ReferenceEquals(s_player, s_admitPlayer))
            {
                Rigidbody body = s_body.Get(s_admitPlayer);
                if (body == null) throw new InvalidOperationException("the player has no body to drive");
                TakeBody(s_admitPlayer, body);
            }
            s_lastWasDrive = false;
            s_lastDriveTime = -1;
            s_recording = false;
            s_contactCount = 0;
        }

        /// <summary>Touches every binding once, so a missing member fails before payment and not halfway through a write.</summary>
        private static void ResolveBindings()
        {
            if (s_resolved) return;
            _ = s_localPlayer.Get();
            object[] touch =
            {
                s_isOnGround.Call, s_inSwimDepth.Call, s_isSwimming.Call, s_centerPoint.Call, s_isDead.Call, s_isTeleporting.Call,
                s_isDebugFlying.Call, s_isAttached.Call, s_isRiding.Call, s_isSitting.Call, s_isEncumbered.Call, s_inBed.Call,
                s_inCutscene.Call, s_inIntro.Call, s_isSleeping.Call, s_doodad.Call, s_alwaysRotateCamera.Call, s_updateRotation.Call,
                s_updateEyeRotation.Call, s_viewValid.Call, s_viewOwner.Call, s_getHash.Call, s_setFloat.Call, s_setBool.Call,
            };
            GC.KeepAlive(touch);
            Player p = s_admitPlayer;
            // Bound without being called: nothing here needs a value, and Unity's collider material getter can create
            // and assign a private material on first access, which is a change made before payment.
            s_linearVelocity.Resolve();
            s_angularVelocity.Resolve();
            s_useGravity.Resolve();
            s_ccd.Resolve();
            s_isKinematic.Resolve();
            s_material.Resolve();
            s_staticFriction.Resolve();
            s_dynamicFriction.Resolve();
            s_frictionCombine.Resolve();
            s_gravity.Get();
            s_collider.Get(p);
            s_zanim.Get(p);
            s_moveDir.Get(p);
            s_lastGroundNormal.Get(p);
            s_lastGroundTouch.Get(p);
            s_maxAirAltitude.Get(p);
            s_swimTimer.Get(p);
            s_currentVel.Get(p);
            s_currentTurnVel.Get(p);
            s_currentTurnVelChange.Get(p);
            s_lastPos.Get(p);
            s_runSpeed.Get(p);
            s_turnSpeed.Get(p);
            s_nview.Get(p);
            s_resolved = true;
        }

        internal static bool Controls(Player player) =>
            player != null && s_arbiter.Active != null && ReferenceEquals(s_arbiter.Active.Subject, player);

        internal static Source Holder(Player player) => Controls(player) ? s_arbiter.Active.Source : default;

        /// <summary>
        /// True while a lease holds <paramref name="player"/> and its last command was a Drive in the low-slide pose
        /// (the player-pose service reads this; it is false once the lease ends or a step is not a low-slide Drive).
        /// </summary>
        internal static bool LowSlideHeld(Player player) => Controls(player) && s_lastWasDrive && (s_lastPose == MotionPose.LowSlide || s_lastPose == MotionPose.SupportedSlide);

        /// <summary>The current controller supplies visual footing on a surface without a ground contact.</summary>
        internal static bool HasPoseSupport => s_lastWasDrive && s_lastPose == MotionPose.SupportedSlide;

        /// <summary>True while some lease's last command was a low-slide Drive (whoever it holds).</summary>
        internal static bool LowSlideActive => s_arbiter.Active != null && s_lastWasDrive && (s_lastPose == MotionPose.LowSlide || s_lastPose == MotionPose.SupportedSlide);

        internal static string LastRefusal { get; private set; }

        internal static MotionGate AddGate(Source owner, Player player, Func<Player, string> gate, Source[] appliesTo)
        {
            if (player == null) throw new ArgumentNullException(nameof(player));
            if (gate == null) throw new ArgumentNullException(nameof(gate));
            ClaimGates.Gate g = ClaimGates.Create(owner, player, appliesTo, ConsumerFunc<object, Source, string>.Narrowed(gate));
            Guard.DeferRegistration(() => s_arbiter.Gates.Insert(g), () => g.Removed = true);
            VolundPlugin.LogInfo($"Volund motion: gate added by {owner}.");
            return new MotionGate(g);
        }

        internal static void RemoveGate(MotionGate gate)
        {
            if (gate == null) return;
            gate.Gate.Removed = true; // never consulted again, even before the removal below applies
            Guard.Defer(() => s_arbiter.Gates.Remove(gate.Gate));
        }

        /// <summary>A holder's release; from inside a callback it applies when the callback returns.</summary>
        internal static void Release(MotionLease lease)
        {
            if (lease == null) return;
            Guard.Defer(() => s_arbiter.End(lease.Core, MotionEnd.Released));
        }

        /// <summary>
        /// Measurements outside the physics tick. Never from inside a callback (no re-entrant sampling). The lease is
        /// verified first and after every wind sample; a lease that may no longer hold the player is ended there.
        /// </summary>
        internal static bool TryMeasure(MotionLease lease, out MotionFrame frame)
        {
            frame = default;
            if (lease == null || !s_usable) return false;
            try
            {
                if (!s_arbiter.TryMeasure(lease.Core, s_measure)) return false;
                frame = new MotionFrame(in s_frame);
                return true;
            }
            catch (Exception e)
            {
                Fault("measuring for a holder", e);
                return false;
            }
        }

        /// <summary>The measurement for <see cref="MotionArbiter.TryMeasure"/>, after the lease was verified (a destroyed player ends it there).</summary>
        private static readonly Func<LeaseCore, bool> s_measure = core =>
        {
            Player p = s_player;
            if ((object)p == null || !ReferenceEquals(core.Subject, p)) return false;
            return Fill(p, s_isSwimming.Call(p) ? MotionBranch.Swimming : MotionBranch.Walking, Time.fixedDeltaTime, core);
        };

        /// <summary>Per-frame watchdog: the check, then the gates, each followed by the check (including the last).</summary>
        internal static void Watchdog()
        {
            LeaseCore core = s_arbiter.Active;
            if (core == null || !s_usable || Guard.InCallback) return;
            try
            {
                if (s_arbiter.Verify(core)) s_arbiter.CheckGates(core);
            }
            catch (Exception e)
            {
                Fault("the motion watchdog", e);
            }
        }

        /// <summary>This machine's own, valid, owned local player.</summary>
        internal static bool TryGroundVelocity(Player p, out Vector3 velocity)
        {
            velocity = Vector3.zero;
            if (!s_usable || !p || MotionDependencies.CurrentGroundCollider.Resolved == null) return false;
            try
            {
                if (!Writable(p)) return false;
                var collider = s_groundContact.Get(p);
                if (!collider) return false;
                var body = collider.attachedRigidbody;
                if (body) velocity = body.GetPointVelocity(p.transform.position);
                return true;
            }
            catch (Exception e) { Fault("reading current ground contact", e); return false; }
        }

        internal static bool Writable(Player p)
        {
            if (p == null || !ReferenceEquals(p, s_localPlayer.Get())) return false;
            ZNetView view = s_nview.Get(p);
            return view != null && s_viewValid.Call(view) && s_viewOwner.Call(view);
        }

        /// <summary>
        /// Admission's question: every state that would end a lease, plus a cutscene animation that is current or being
        /// transitioned into, read fresh from the animator (the game caches its own reading for a frame), so a claim the
        /// next tick would end is refused instead (motion.assume.cutscene-tag).
        /// </summary>
        private static string AdmissionBlocked(object subject)
        {
            var p = subject as Player;
            if (p == null) return "gone";
            string blocked = BlockedReason(p);
            if (blocked != null) return blocked;
            Rigidbody body = s_body.Get(p);
            if (body == null || s_isKinematic.Get(body)) return "has no body to drive";
            if (DiagnosticsDependencies.Animator.Resolved == null) return null;
            Animator animator = s_animator.Get(p);
            if (animator == null || !animator.isActiveAndEnabled) return null;
            if (s_cutsceneTag == 0) s_cutsceneTag = s_getHash.Call("cutscene");
            if (animator.GetCurrentAnimatorStateInfo(0).tagHash == s_cutsceneTag) return "in a cutscene";
            if (animator.IsInTransition(0) && animator.GetNextAnimatorStateInfo(0).tagHash == s_cutsceneTag) return "entering a cutscene";
            return null;
        }

        /// <summary>Why no controller may move <paramref name="p"/> now, or null.</summary>
        private static string BlockedReason(Player p)
        {
            if (s_isDead.Call(p)) return "dead";
            if (s_isTeleporting.Call(p)) return "teleporting";
            if (s_inIntro.Call(p) || s_inCutscene.Call(p)) return "in a cutscene";
            if (s_isDebugFlying.Call(p)) return "debug flying";
            if (s_isSleeping.Call(p) || s_inBed.Call(p)) return "asleep";
            if (s_isAttached.Call(p)) return "attached";
            if (s_isRiding.Call(p) || s_doodad.Call(p) != null) return "steering or riding";
            if (s_isSitting.Call(p)) return "sitting";
            if (s_isEncumbered.Call(p)) return "encumbered";
            return null;
        }

        // ------------------------------------------------------------------ taking and handing back the body

        private static void TakeBody(Player player, Rigidbody body)
        {
            s_player = player;
            s_playerBody = body;
            s_playerCollider = s_collider.Get(player);
            s_gravityChanged = false;
            s_bodyDrove = false;
            s_bodyDrifted = false;
            s_bodyHeldFall = false;
            s_slippingSet = false;
            s_ccdChanged = false;
            // At controller speeds the body can move half a metre per step; discrete detection can pass through thin
            // pieces. Continuous detection for as long as a controller holds the player.
            CollisionDetectionMode mode = s_ccd.Get(body);
            if (mode == CollisionDetectionMode.Discrete)
            {
                s_ccdBefore = mode;
                s_ccd.Set(body, CcdOurs);
                s_ccdChanged = true;
            }
            MotionContactProbe probe = player.gameObject.GetComponent<MotionContactProbe>() ?? player.gameObject.AddComponent<MotionContactProbe>();
            probe.Bind(player, body, s_playerCollider);
        }

        private static void HashParameters()
        {
            s_hashForward = s_getHash.Call(MotionDependencies.ForwardSpeed.Key);
            s_hashSideway = s_getHash.Call(MotionDependencies.SidewaySpeed.Key);
            s_hashTurn = s_getHash.Call(MotionDependencies.TurnSpeedParam.Key);
            s_hashInWater = s_getHash.Call(MotionDependencies.InWater.Key);
            s_hashFalling = s_getHash.Call(MotionDependencies.Falling.Key);
            s_hashOnGround = s_getHash.Call(MotionDependencies.OnGround.Key);
            s_hashEncumbered = s_getHash.Call(MotionDependencies.Encumbered.Key);
            s_hashFlying = s_getHash.Call(MotionDependencies.Flying.Key);
            s_hashSlipping = s_getHash.Call(MotionDependencies.Slipping.Key);
            s_hashSkating = s_getHash.Call(MotionDependencies.Skating.Key);
            s_hashSkateGliding = s_getHash.Call(MotionDependencies.SkateGliding.Key);
        }

        private static void RefreshParameterFlags()
        {
            s_wForward = Usable(MotionDependencies.ForwardSpeed);
            s_wSideway = Usable(MotionDependencies.SidewaySpeed);
            s_wTurn = Usable(MotionDependencies.TurnSpeedParam);
            s_wInWater = Usable(MotionDependencies.InWater);
            s_wFalling = Usable(MotionDependencies.Falling);
            s_wOnGround = Usable(MotionDependencies.OnGround);
            s_wEncumbered = Usable(MotionDependencies.Encumbered);
            s_wFlying = Usable(MotionDependencies.Flying);
            s_wSlipping = Usable(MotionDependencies.Slipping);
            s_wSkating = Usable(MotionDependencies.Skating);
            s_wSkateGliding = Usable(MotionDependencies.SkateGliding);
        }

        /// <summary>False only for an animator parameter the in-game probe looked for and did not find.</summary>
        private static bool Usable(NamedKeyDependency d)
        {
            Checking.EntryResult r = VolundPlugin.Check?.ResultFor(d);
            return r == null || (r.Outcome != Checking.EntryOutcome.Missing && r.Outcome != Checking.EntryOutcome.Changed);
        }

        /// <summary>
        /// The arbiter's teardown. Pre-empted by a lease on the same player: the body and its hand-over state carry over.
        /// Otherwise the game takes the player back: on a player this machine still owns, gravity and collision mode go
        /// back to their earlier values if they still hold Volund's write, the game's walking velocity is seeded from the
        /// body's after a Drive or an applied drift, and a fall the controller was judging is credited as height. On any
        /// other (ownership moved, object gone) nothing is written. Friction and combine are the game's again on its next
        /// step (it sets them every step); a sliding pose Volund set is written back to false once, since the game
        /// sets that pose only in walking and would otherwise keep it through swimming.
        /// </summary>
        private static void Teardown(LeaseCore core, MotionEnd reason, LeaseCore successor)
        {
            TraversalFrame.LeaseEnded(core, reason);
            Player p = (Player)core.Subject;
            if (successor != null && ReferenceEquals(successor.Subject, p))
            {
                if (s_hold.Active) ReturnHeldVelocity(s_playerBody != null && Writable(p));
                s_lastWasDrive = false;
                s_lastDriveTime = -1;
                return;
            }
            bool write = false;
            try
            {
                write = reason != MotionEnd.OwnershipLost && reason != MotionEnd.WorldLeft && s_playerBody != null && Writable(p);
                ReturnHeldVelocity(write);
                if (write)
                {
                    Rigidbody body = s_playerBody;
                    Vector3 v = s_linearVelocity.Get(body);
                    if (s_gravityChanged && s_useGravity.Get(body) == s_gravityWritten) s_useGravity.Set(body, s_gravityBefore);
                    if (s_bodyDrove || s_bodyDrifted) s_currentVel.Set(p, new Vector3(v.x, 0f, v.z));
                    HandFallBack(p, v);
                    ClearSlipping(p);
                    if (s_ccdChanged && s_ccd.Get(body) == CcdOurs) s_ccd.Set(body, s_ccdBefore);
                }
                VolundPlugin.LogInfo($"Volund motion: {core.Source} ended ({reason}{(core.EndDetail != null ? ": " + core.EndDetail : "")}){(write ? "" : "; the body was left alone")}.");
            }
            finally
            {
                s_player = null;
                s_playerBody = null;
                s_hold = default;
                s_playerCollider = null;
                s_gravityChanged = s_ccdChanged = s_bodyDrove = s_bodyDrifted = s_bodyHeldFall = s_slippingSet = false;
                s_lastWasDrive = false;
                s_lastDriveTime = -1;
                s_recording = false;
                s_contactCount = 0;
                s_driftTime = -1;
                s_frame.Player = null;
            }
        }

        /// <summary>
        /// The one default write for the slipping pose (false, what the game's walking writes when not slipping), only if
        /// Volund's last pose write set it; the game's swimming never writes it (ref Character.cs:1858 is its only write).
        /// </summary>
        private static void ClearSlipping(Player p)
        {
            if (!s_slippingSet) return;
            s_slippingSet = false;
            ZSyncAnimation zanim = s_zanim.Get(p);
            if (zanim != null && s_wSlipping) s_setBool.Call(zanim, s_hashSlipping, false);
        }

        /// <summary>When the game judges falls again: the descent so far becomes height (only after a Drive that held the reference).</summary>
        private static void HandFallBack(Player p, Vector3 v)
        {
            if (!s_bodyHeldFall) return;
            s_bodyHeldFall = false;
            float g = Mathf.Abs(s_gravity.Get().y);
            float credit = v.y < 0f && g > 1e-4f ? v.y * v.y / (2f * g) : 0f;
            s_maxAirAltitude.Set(p, p.transform.position.y + credit);
        }

        // ------------------------------------------------------------------ contacts

        internal static bool Recording(GameObject go) => s_recording && s_player != null && ReferenceEquals(s_player.gameObject, go);

        internal static void AddContact(in MotionContact c)
        {
            if (s_contactCount < MaxContacts) s_contacts[s_contactCount++] = c;
        }

        internal static Vector3 CenterOf(Player p) => s_centerPoint.Call(p);

        // ------------------------------------------------------------------ hooks and the one exit

        /// <summary>The game side of a tick for <see cref="TickFlow"/> (one instance; no per-tick allocation).</summary>
        private sealed class Port : ITickPort
        {
            internal Player Player;
            internal MotionBranch Branch;
            internal float Dt;
            private StepKind _last;

            public bool Step(LeaseCore core, out string error)
            {
                var frame = new MotionFrame(in s_frame);
                bool go = ((MotionLease)core.Payload).Step.Call(Guard, in frame, s_arbiter.Decision, core, out s_command, out error);
                if (s_command.HoldsMomentum && !HeldMomentum.CanHold(HoldAvailable, s_frame.HoldDisplaced))
                    s_command = MotionCommand.Finish();
                _last = s_command.Kind == MotionCommand.Kinds.Drive ? StepKind.Drive
                    : s_command.Kind == MotionCommand.Kinds.Walk ? StepKind.Walk : StepKind.Finish;
                return go;
            }

            public StepKind LastStep => _last;
            public bool Measure(LeaseCore core) => Fill(Player, Branch, Dt, core, inStep: true);
            public void ApplyDrive() => MotionDriver.ApplyDrive(Player, s_command, Branch, Dt);
            public void ApplyWalk() => MotionDriver.ApplyWalk(Player, s_command, Branch);
            public bool GameMayRun() => Player != null && !s_arbiter.Closed && AuthorityFor(Player) == null;

            /// <summary>The one exit after a failed check: the game's branch and the rest of UpdateMotion are skipped this tick.</summary>
            public void Refuse()
            {
                s_refused = Player;
                s_refusedTime = Time.fixedTimeAsDouble;
            }
        }

        private static readonly Port s_port = new Port();

        private static bool RefusedThisTick(Character c) => ReferenceEquals(c, s_refused) && s_refusedTime == Time.fixedTimeAsDouble;

        /// <summary>The game's walking does not run for <paramref name="c"/> this tick: the tick was refused, or a controller drove it.</summary>
        internal static bool WalkingSkipped(Character c) =>
            RefusedThisTick(c) || (ReferenceEquals(c, s_player) && s_lastWasDrive && s_lastDriveTime == Time.fixedTimeAsDouble);

        /// <summary>Refuses the rest of this tick for <paramref name="c"/> (the wind service's exit after a failed decision in walking).</summary>
        internal static void RefuseTick(Character c)
        {
            s_refused = c;
            s_refusedTime = Time.fixedTimeAsDouble;
        }

        private static void UpdateGroundContactPrefix(Character __instance, bool __runOriginal)
        {
            if (!s_hold.Active || !ReferenceEquals(__instance, s_player) || !s_usable || !__runOriginal) return;
            try
            {
                s_hold.GroundContact(s_hasGroundContact.Get(__instance),
                    s_maxAirAltitude.Get(__instance) - __instance.transform.position.y, Numerics(s_groundContactNormal.Get(__instance)));
            }
            catch (Exception e) { Fault("reading a landing during a motion hold", e); }
        }

        private static bool UpdateMotionPrefix(Character __instance)
        {
            if (s_player == null || !ReferenceEquals(__instance, s_player) || !s_usable) return true;
            LeaseCore core = s_arbiter.Active;
            if (core == null) return true;
            s_port.Player = s_player;
            try
            {
                return TickFlow.BeforeMotion(s_arbiter, core, s_port);
            }
            catch (Exception e)
            {
                Fault("checking the controlled player", e);
                return TickFlow.AfterEnd(s_port);
            }
        }

        private static bool UpdateWalkingPrefix(Character __instance, float dt) => Branch(__instance, MotionBranch.Walking, dt);

        private static bool UpdateSwimmingPrefix(Character __instance, float dt) => Branch(__instance, MotionBranch.Swimming, dt);

        private static bool UpdateSinkingPlatformPrefix(Character __instance) => !RefusedThisTick(__instance);

        /// <summary>One step in the branch the game took (see <see cref="TickFlow.Branch"/>).</summary>
        private static bool Branch(Character instance, MotionBranch branch, float dt)
        {
            if (RefusedThisTick(instance)) return false;
            if (s_player == null || !ReferenceEquals(instance, s_player) || !s_usable) return true;
            LeaseCore core = s_arbiter.Active;
            if (core == null) return true;
            s_port.Player = s_player;
            s_port.Branch = branch;
            s_port.Dt = dt;
            s_velocityWritten = false;
            s_command = default;
            try
            {
                return TickFlow.Branch(s_arbiter, core, s_port);
            }
            catch (Exception e)
            {
                Fault("running a motion step", e);
                // A Drive that failed after writing the velocity must not be followed by the game's own write this tick.
                return !s_velocityWritten && TickFlow.AfterEnd(s_port);
            }
        }

        private static void ApplyGroundForcePostfix(Character __instance, ref Vector3 vel)
        {
            if (s_player == null || !ReferenceEquals(__instance, s_player)) return;
            if (s_driftTime != Time.fixedTimeAsDouble) return;
            vel += s_drift;
            // Only a drift the game's walking actually received needs seeding at exit (swimming never calls this).
            if (s_drift.sqrMagnitude > 1e-8f) s_bodyDrifted = true;
        }

        private static void OnDeathPrefix(Player __instance) => EndFor(__instance, MotionEnd.Blocked, "died");

        private static void TeleportToPostfix(Player __instance, bool __result)
        {
            if (__result) EndFor(__instance, MotionEnd.Blocked, "teleported");
        }

        private static void AttachStartPrefix(Player __instance) => EndFor(__instance, MotionEnd.Blocked, "attached");

        private static void SetSleepingPrefix(Player __instance, bool sleep)
        {
            if (sleep) EndFor(__instance, MotionEnd.Blocked, "fell asleep");
        }

        private static void OnDestroyPrefix(Player __instance) => EndFor(__instance, MotionEnd.WorldLeft, "was destroyed");

        private static void EndFor(Player player, MotionEnd reason, string what)
        {
            LeaseCore core = s_arbiter.Active;
            if (core == null || !ReferenceEquals(core.Subject, player)) return;
            VolundPlugin.LogInfo($"Volund motion: {core.Source} ends: the player {what}.");
            // From inside a callback (a step that kills or teleports the player) this applies when the callback returns.
            Guard.Defer(() =>
            {
                try
                {
                    s_arbiter.End(core, reason);
                }
                catch (Exception e)
                {
                    Fault("handing the player back", e);
                }
            });
        }

        // ------------------------------------------------------------------ measuring and writing

        /// <summary>Takes the frame. Wind samples are consumer callbacks, each followed by the decision on <paramref name="core"/>; false when one failed.</summary>
        private static bool Fill(Player p, MotionBranch branch, float dt, LeaseCore core, bool inStep = false)
        {
            Rigidbody body = s_playerBody;
            ref FrameData d = ref s_frame;
            double now = Time.fixedTimeAsDouble;
            // Outside the physics loop the step after the last write has always run; inside it, only once the clock
            // has moved on from the write's tick.
            bool solved = s_lastDriveTime >= 0 && (!Time.inFixedTimeStep || now > s_lastDriveTime);
            d.Player = p;
            d.Dt = dt;
            d.Time = now;
            d.Position = p.transform.position;
            d.Center = s_centerPoint.Call(p);
            d.Velocity = s_linearVelocity.Get(body);
            d.HoldDisplaced = false;
            if (s_hold.Active)
            {
                var resumed = HoldVelocity(d.Velocity, out d.HoldDisplaced);
                if (inStep) d.Velocity = resumed;
            }
            d.HasPreviousCommand = s_lastWasDrive;
            d.PreviousStepPending = s_lastWasDrive && !solved;
            d.PreviousFresh = s_lastWasDrive && solved && now - s_lastDriveTime <= dt * 1.5 + 1e-4;
            d.PreviousCommand = s_lastWasDrive ? s_lastCommand : Vector3.zero;
            d.PreviousBody = s_lastBody;
            d.Gravity = s_gravity.Get();
            d.OnGround = s_isOnGround.Call(p);
            d.GroundNormal = s_lastGroundNormal.Get(p);
            d.GroundContactAge = s_lastGroundTouch.Get(p);
            d.SupportVelocity = Vector3.zero;
            if (d.OnGround && MotionDependencies.LastGroundBody.Resolved != null)
            {
                Rigidbody ground = s_lastGroundBody.Get(p);
                if (ground != null) d.SupportVelocity = ground.GetPointVelocity(d.Position);
            }
            d.Input = s_moveDir.Get(p);
            d.Facing = p.transform.forward;
            d.Crouching = WindDependencies.IsCrouching.Resolved != null && s_isCrouching.Call(p);
            d.RunSpeed = s_runSpeed.Get(p);
            d.Branch = branch;
            d.WaterContactKnown = ((MotionLease)core.Payload).Step.IsPortable && MotionDependencies.WaterContact.Resolved != null;
            d.InWater = d.WaterContactKnown && s_inWater.Call(p);
            d.InSwimDepth = s_inSwimDepth.Call(p);
            d.Swimming = s_isSwimming.Call(p);
            d.Contacts = s_contacts;
            d.ContactCount = d.PreviousFresh ? s_contactCount : 0;
            d.WindSources = WindDriver.Buffer;
            // The previous Drive's pose holds until this step's command: a low slide feels the crouched share of the wind.
            return WindDriver.Sample(p, d.Center, d.WindSources, s_arbiter.Decision, core, out d.Wind, out d.WindCount,
                lowProfile: PlayerHoldsDriver.PoseUsable && LowSlideHeld(p));
        }

        private static void ApplyWalk(Player p, in MotionCommand c, MotionBranch branch)
        {
            ReturnHeldVelocity(true);
            Vector3 v = s_linearVelocity.Get(s_playerBody);
            // Back on the game's walking after driving (this holder's or the previous one's): start its wanted velocity
            // from the real one so it eases in, and give a fall the controller judged back to the game.
            if (s_bodyDrove) s_currentVel.Set(p, new Vector3(v.x, 0f, v.z));
            HandFallBack(p, v);
            // Walking writes the slipping pose itself this tick; swimming does not.
            if (branch == MotionBranch.Swimming) ClearSlipping(p);
            else s_slippingSet = false;
            s_bodyDrove = false;
            s_bodyDrifted = false;
            // The game's own walking and swimming branches switch gravity back on themselves.
            s_gravityChanged = false;
            s_drift = c.Velocity;
            s_driftTime = Time.fixedTimeAsDouble;
            s_lastWasDrive = false;
            s_lastDriveTime = -1;
            s_recording = false;
            s_contactCount = 0;
        }

        private static void ApplyDrive(Player p, in MotionCommand c, MotionBranch branch, float dt)
        {
            Rigidbody body = s_playerBody;
            Vector3 position = p.transform.position;
            bool controllerGravity = c.Body == BodyMode.ControllerGravity;
            // Read everything the write needs first; the writes below cannot fail on a missing binding (all resolved
            // before payment).
            if (!c.HoldsMomentum) ReturnHeldVelocity(true);
            Vector3 before = s_linearVelocity.Get(body);
            bool gravityNow = s_useGravity.Get(body);
            PhysicsMaterial material = c.Friction >= 0f && s_playerCollider != null ? s_material.Get(s_playerCollider) : null;
            ZSyncAnimation zanim = s_zanim.Get(p);

            // Fall accounting first: leaving a held reference credits the descent so far.
            if (c.Fall == FallMode.Vanilla) HandFallBack(p, before);
            if (!s_gravityChanged)
            {
                s_gravityBefore = gravityNow;
                s_gravityChanged = true;
            }
            s_gravityWritten = !controllerGravity;
            s_useGravity.Set(body, s_gravityWritten);
            s_linearVelocity.Set(body, c.Velocity);
            if (c.HoldsMomentum) s_hold.Begin(Numerics(body.position), Numerics(before));
            s_velocityWritten = true;
            if (material != null)
            {
                // The game resets the material every step before its branch (motion.assume.friction-reset): this lasts
                // one step and is never restored.
                float f = Mathf.Clamp01(c.Friction);
                s_staticFriction.Set(material, f);
                s_dynamicFriction.Set(material, f);
                s_frictionCombine.Set(material, PhysicsMaterialCombine.Minimum);
            }
            s_angularVelocity.Set(body, Vector3.zero);
            if (c.Fall == FallMode.TrackControllerImpact)
            {
                // Held at the current height while the controller judges impacts (motion.assume.landing-damage).
                s_maxAirAltitude.Set(p, position.y);
                s_bodyHeldFall = true;
            }
            else if (branch == MotionBranch.Swimming)
            {
                // The swimming branch the Drive replaces resets the game's fall reference every step; keep doing that so
                // a peak from before the water is not carried into a later fall.
                s_maxAirAltitude.Set(p, position.y);
            }
            // The ship-local standing anchor is kept only by the game's walking (ApplyGroundForce), which a Drive skips;
            // drop it so the game takes a fresh one at release instead of pulling the player back to the old spot.
            if (MotionDependencies.LastAttachBody.Resolved != null) s_lastAttachBody.Set(p, null);
            bool carried = c.Pose == MotionPose.Coasting || c.Pose == MotionPose.Sliding || c.Pose == MotionPose.LowSlide || c.Pose == MotionPose.SupportedSlide;
            s_lastPose = c.Pose;
            s_currentVel.Set(p, carried ? new Vector3(c.Velocity.x, 0f, c.Velocity.z) : Vector3.zero);
            // Out of swim depth a driven player is not swimming, whatever the game's grace timer says
            // (motion.assume.swim-exit-grace).
            if (!s_frame.InSwimDepth)
            {
                ref float timer = ref s_swimTimer.Ref(p);
                if (timer < SwimExitSeconds) timer = SwimExitSeconds;
            }
            Animate(p, zanim, dt, c.Pose, position);

            s_bodyDrove = true;
            s_bodyDrifted = false;
            s_lastWasDrive = true;
            s_lastDriveTime = Time.fixedTimeAsDouble;
            s_lastCommand = c.Velocity;
            s_lastBody = c.Body;
            s_contactCount = 0;
            s_recording = true;
        }

        /// <summary>Facing and animator, as the skipped branch would leave them for a body with no walking speed.</summary>
        private static void Animate(Player p, ZSyncAnimation zanim, float dt, MotionPose pose, Vector3 position)
        {
            float turnTarget = 0f;
            if (s_moveDir.Get(p).magnitude > 0.1f || s_alwaysRotateCamera.Call(p))
                turnTarget = s_updateRotation.Call(p, s_turnSpeed.Get(p), dt, false);
            s_updateEyeRotation.Call(p);
            ref float turnVel = ref s_currentTurnVel.Ref(p);
            turnVel = Mathf.SmoothDamp(turnVel, turnTarget, ref s_currentTurnVelChange.Ref(p), 0.5f, 99f);
            if (zanim != null)
            {
                Action<ZSyncAnimation, int, float> setFloat = s_setFloat.Call;
                Action<ZSyncAnimation, int, bool> setBool = s_setBool.Call;
                if (s_wForward) setFloat(zanim, s_hashForward, 0f);
                if (s_wSideway) setFloat(zanim, s_hashSideway, 0f);
                if (s_wTurn) setFloat(zanim, s_hashTurn, turnVel);
                if (s_wInWater) setBool(zanim, s_hashInWater, pose == MotionPose.Swimming);
                if (s_wFalling && pose == MotionPose.SupportedSlide) setBool(zanim, s_hashFalling, false);
                if (s_wOnGround) setBool(zanim, s_hashOnGround, pose == MotionPose.SupportedSlide || s_isOnGround.Call(p));
                if (s_wEncumbered) setBool(zanim, s_hashEncumbered, false);
                if (s_wFlying) setBool(zanim, s_hashFlying, false);
                if (s_wSlipping)
                {
                    setBool(zanim, s_hashSlipping, pose == MotionPose.Sliding);
                    s_slippingSet = pose == MotionPose.Sliding;
                }
                if (s_wSkating) setBool(zanim, s_hashSkating, false);
                if (s_wSkateGliding) setBool(zanim, s_hashSkateGliding, false);
            }
            s_lastPos.Set(p, position);
        }
    }

    /// <summary>
    /// Records the controlled player's contacts during the physics step after each Drive (for the controller's next
    /// frame). Added when a lease first takes the body and left there; idle unless a Drive is recording. Uses the
    /// physics members declared in the registry (collision.*, contact-point.*, rigidbody.*, capsule-collider.*) and the
    /// game's own ground test (motion.assume.ground-contact-rule); any failure disables the motion service.
    /// </summary>
    internal sealed class MotionContactProbe : MonoBehaviour
    {
        private static readonly ContactPoint[] s_buffer = new ContactPoint[16];
        private Player _player;
        private Rigidbody _body;
        private CapsuleCollider _capsule;

        internal void Bind(Player player, Rigidbody body, CapsuleCollider capsule)
        {
            _player = player;
            _body = body;
            _capsule = capsule;
        }

        private void OnCollisionEnter(Collision collision) => Record(collision);

        private void OnCollisionStay(Collision collision) => Record(collision);

        private void Record(Collision collision)
        {
            if (_player == null || !MotionDriver.Recording(gameObject)) return;
            try
            {
                int n = collision.GetContacts(s_buffer);
                Rigidbody other = collision.rigidbody;
                Vector3 center = MotionDriver.CenterOf(_player);
                Vector3 feet = transform.position;
                float radius = _capsule != null ? _capsule.radius : 0.5f;
                float middle = _capsule != null ? _capsule.transform.position.y + _capsule.center.y : center.y;
                for (int i = 0; i < n && i < s_buffer.Length; i++)
                {
                    ContactPoint c = s_buffer[i];
                    Vector3 normal = c.normal;
                    if (normal.sqrMagnitude < 1e-6f) continue;
                    normal.Normalize();
                    if (Vector3.Dot(normal, center - c.point) < 0f) normal = -normal;
                    var contact = new MotionContact(
                        normal,
                        other != null ? other.GetPointVelocity(c.point) : Vector3.zero,
                        other != null && !other.isKinematic && other.mass > 0f && _body != null ? _body.mass / other.mass : 0f,
                        // The game's own ground test (Character.OnCollisionStay).
                        Mathf.Abs(normal.y) > 0.1f && c.point.y - feet.y < radius && c.point.y < middle);
                    MotionDriver.AddContact(in contact);
                }
            }
            catch (Exception e)
            {
                MotionDriver.Fault("recording contacts", e);
            }
        }
    }
}
