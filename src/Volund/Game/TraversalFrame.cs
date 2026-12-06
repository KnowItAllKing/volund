using System;
using System.Reflection;
using UnityEngine;
using Volund.Contracts;
using Volund.Control;
using Volund.Registry;
using Volund.Registry.Dependencies;
using D = Volund.Registry.Dependencies.TraversalDependencies;
using N = System.Numerics;

namespace Volund.Game
{
    /// <summary>Traversal input and presentation scoped to the local player's motion lease.</summary>
    public sealed partial class TraversalFrame : IDisposable, ITraversalInput, IOrientedPresentation
    {
        internal static readonly GameStaticField<Player> Local = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private static readonly GameField<Character, Vector3> PushSpeed = Bind.Field<Character, Vector3>(D.PushVelocity);
        private static readonly GameMethod<Func<Player, GameObject>> Hover = Bind.Method<Func<Player, GameObject>>(D.Hover);
        private static readonly Source CrouchSource = new Source(PluginIdentity.Guid, "traversal.crouch");
        private static TraversalFrame current;
        private readonly Player player;
        private readonly MotionLease lease;
        private readonly CrouchClaim crouch;
        private readonly bool useVisual;
        private readonly TraversalGate gate = new TraversalGate();

        private TraversalFrame(Player p, MotionLease l, CrouchClaim claim, bool visual)
        { player = p; lease = l; crouch = claim; useVisual = visual; }

        /// <summary>True until the frame ends or Volund begins shutting down. During an outage of a requested service, that
        /// effect stops while this stays true.</summary>
        public bool IsActive => !EndReason.HasValue && lease.IsActive && !Callbacks.Guard.ShutdownPending;
        /// <summary>The first reason the frame ended, or null until it ends. During shutdown, IsActive can turn false before
        /// this is set.</summary>
        public HoldEnd? EndReason { get; private set; }
        bool ITraversalInput.IsActive => IsActive && crouch != null;
        bool IOrientedPresentation.IsActive => IsActive && useVisual;
        private bool OwnsPlayer => player && player == Local.Get() && CreatureBodies.OwnsView(player);
        private static bool Applies(Character p) => current?.crouch?.IsActive == true && current.IsActive &&
            p == current.player && Api.IsUsable(ServiceNames.TraversalInput) && current.OwnsPlayer;
        private static bool Shows(Player p) => current != null && current.useVisual && current.IsActive &&
            p == current.player && Api.IsUsable(ServiceNames.OrientedPresentation) && current.OwnsPlayer;

        /// <summary>Open at most one frame, for player <paramref name="p"/> held by <paramref name="lease"/>. Returns null when
        /// a frame is already open, when called from inside a Volund callback, when neither input nor presentation is
        /// requested, when a requested service is unavailable, or when the lease is not active on <paramref name="p"/> as this
        /// machine's own local player. Input also claims the native sneak latch. A refused open leaves existing holds alone.</summary>
        public static TraversalFrame Open(Player p, MotionLease lease, bool input = true, bool presentation = true)
        {
            if (current != null || Callbacks.Guard.InCallback || Callbacks.Guard.ShutdownPending || (!input && !presentation) ||
                input && !Api.IsUsable(ServiceNames.TraversalInput) ||
                presentation && !Api.IsUsable(ServiceNames.OrientedPresentation) ||
                !p || lease?.IsActive != true || !ReferenceEquals(lease.Core.Subject, p)) return null;
            try
            {
                if (p != Local.Get() || !CreatureBodies.OwnsView(p)) return null;
                var claim = input ? PlayerHoldsDriver.TraversalCrouch(p, CrouchSource) : null;
                if (input && claim == null) return null;
                return current = new TraversalFrame(p, lease, claim, presentation);
            }
            catch (Exception e)
            {
                Fault(input ? ServiceNames.TraversalInput : ServiceNames.OrientedPresentation, nameof(Open), e);
                return null;
            }
        }

        /// <inheritdoc/>
        public TraversalActions Blocked { get => gate.Blocked; set => gate.Blocked = value; }
        /// <inheritdoc/>
        public N.Vector2 Move => IsActive ? gate.Move : default;
        /// <inheritdoc/>
        public bool TakeJump() => IsActive && gate.TakeJump();
        /// <inheritdoc/>
        public bool TakeRefusal() => IsActive && gate.TakeRefusal();
        /// <inheritdoc/>
        public float TakePushSpeed() => IsActive ? gate.TakePushSpeed() : 0;

        internal static bool HasInput => current?.crouch != null;
        internal static bool ReadControls(Player p, Vector3 move, ref TraversalButtons buttons, out bool consumed)
        {
            consumed = false;
            try
            {
                if (Applies(p))
                {
                    PlayerHoldsDriver.ClearTraversalLatch(p);
                    current.gate.Controls(new N.Vector2(move.x, move.z), ref buttons);
                    consumed = true;
                }
                return true;
            }
            catch (Exception e) { Fault(ServiceNames.TraversalInput, nameof(ReadControls), e); return false; }
        }

        private static bool Allow(Character p, TraversalActions action)
        {
            try { return !Applies(p) || !current.gate.Deny(action); }
            catch (Exception e) { Fault(ServiceNames.TraversalInput, action.ToString(), e); return true; }
        }

        private static bool Attack(Humanoid __instance) => Allow(__instance, TraversalActions.Attack);
        private static bool UseOn(Humanoid __instance) => Allow(__instance, TraversalActions.Tool);
        private static bool Interact(Player __instance) => Allow(__instance, TraversalActions.Interact);
        private static bool Item(Humanoid __instance, bool fromInventoryGui)
        {
            try
            {
                if (fromInventoryGui || !Applies(__instance)) return true;
                var hovered = Hover.Call(current.player);
                return !hovered || hovered.GetComponentInParent<Interactable>() == null || !current.gate.Deny(TraversalActions.Tool);
            }
            catch (Exception e) { Fault(ServiceNames.TraversalInput, nameof(Item), e); return true; }
        }

        private static void Build(Player __instance, ref bool takeInput)
        {
            try
            {
                if (Applies(__instance) && (current.Blocked & TraversalActions.Build) != 0) takeInput = false;
            }
            catch (Exception e) { Fault(ServiceNames.TraversalInput, nameof(Build), e); }
        }
        private static void Push(Character __instance)
        {
            try { if (Applies(__instance)) current.gate.Push(PushSpeed.Get(__instance).magnitude); }
            catch (Exception e) { Fault(ServiceNames.TraversalInput, nameof(Push), e); }
        }

        private static void Hook(Service service, MethodDependency dep, string name, bool post = false)
        {
            var method = typeof(TraversalFrame).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
            var result = post ? Hooks.Postfix(service, dep, method) : Hooks.Prefix(service, dep, method);
            if (result == null) throw new InvalidOperationException(dep.Id);
        }
        internal static void InstallInput()
        {
            if (!PlayerHoldsDriver.EnsureTraversalControls())
                throw new InvalidOperationException("Could not install the shared player controls.");
            var service = ServiceCatalog.TraversalInput;
            Hook(service, D.Attack, nameof(Attack));
            Hook(service, D.Interact, nameof(Interact));
            Hook(service, D.Tool, nameof(Item));
            Hook(service, D.UseOn, nameof(UseOn));
            Hook(service, D.Build, nameof(Build));
            Hook(service, D.Push, nameof(Push), true);
        }

        private static void Fault(string service, string operation, Exception e)
        {
            if (Api.IsUsable(service)) ServiceStates.Fault(service, operation, e);
            if (service == ServiceNames.TraversalInput ? HasInput : current?.useVisual == true)
                current.End(HoldEnd.ServiceFault);
            RestoreAll();
        }

        internal static void InputFault(string operation, Exception e) => Fault(ServiceNames.TraversalInput, operation, e);

        internal static void LeaseEnded(LeaseCore core, MotionEnd reason)
        {
            if (current == null || !ReferenceEquals(core, current.lease.Core)) return;
            HoldEnd end = reason switch
            {
                MotionEnd.OwnershipLost or MotionEnd.WorldLeft => HoldEnd.PlayerChanged,
                MotionEnd.Faulted => HoldEnd.ServiceFault,
                _ => HoldEnd.Released
            };
            current.End(Callbacks.Guard.ShutdownPending ? HoldEnd.Shutdown : end);
        }
        private static void Depart(Player __instance)
        {
            try
            {
                if (current != null && ReferenceEquals(current.player, __instance)) current.End(HoldEnd.PlayerChanged);
                else Restore(__instance);
            }
            catch (Exception e) { Fault(ServiceNames.OrientedPresentation, nameof(Depart), e); }
        }

        private void End(HoldEnd reason, bool cancel = false)
        {
            if (EndReason.HasValue) return;
            EndReason = reason;
            current = null;
            if (cancel) crouch?.Cancel(); else crouch?.Dispose();
            if (useVisual) ClearSafely();
        }
        /// <summary>Release both capabilities and leave the sneak latch off.</summary>
        public void Dispose() => End(HoldEnd.Released);
        /// <summary>Roll back a cancelled activation, restoring its prior sneak latch when the pose claim permits it.</summary>
        public void Cancel() => End(HoldEnd.Released, true);
        internal static void Shutdown() { current?.End(HoldEnd.Shutdown); RestoreAll(); }
    }
}
