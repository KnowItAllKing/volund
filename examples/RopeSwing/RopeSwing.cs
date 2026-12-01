using System;
using BepInEx;
using UnityEngine;
using Volund;

namespace RopeSwingExample
{
    /// <summary>
    /// A rope swing on Volund's owned-player motion, as another mod would write it: while the rope is slack the game's
    /// own walking (and falling) runs (Walk); while it is taut the player swings on it (Drive); then Finish. Only the
    /// public API is used: no game internals, no rigidbody.
    ///
    /// Lifetime: <see cref="PlayerMotion.TryStart"/> either refuses (nothing charged, no callback) or returns a lease
    /// whose end callback will run exactly once. Check <see cref="MotionLease.IsActive"/> after a successful TryStart:
    /// it was paid for, but may already have ended during admission (then this mod's callback has already run).
    ///
    /// Claiming again: never from inside a Volund callback. Every callback (a step, a gate, a payment, a wind sample, an
    /// end notification, whatever its end reason) runs inside Volund's guard, and a TryStart made there returns false
    /// and charges nothing; so does any TryStart while another is being admitted, and every one once Volund is
    /// unloading. A mod that wants the player back after its lease ended claims once its end callback has returned
    /// (the next frame, for example).
    ///
    /// What a callback must not do: synchronously hand the player to another machine, destroy the player, or unload
    /// Volund. Volund then writes nothing more itself and refuses the movement branch it controls, but the game's own
    /// update already running further up the stack may still move the player once that physics step; Volund does not
    /// make that tick clean.
    ///
    /// Unloading: this plugin lets go in OnDestroy, so Volund does not keep calling a step from an unloaded plugin. A
    /// mod that also registered a wind source or a gate disposes those there too.
    ///
    /// Pre-emption: a higher-ranked mod (priority, then plugin GUID and name) can take the player at any time; this
    /// mod is told once (Preempted) and must not try to resume. A gate on the player can end it too (Blocked, with
    /// the gate's reason in <see cref="MotionLease.EndDetail"/>).
    ///
    /// Swimming: in the game's swimming branch, Walk lets the game swim (no drift applies there) and Drive replaces
    /// swimming entirely, including its noise, animation and buoyancy; this rope simply lets go in deep water.
    /// The pose only chooses what other players see; it does not change physics.
    /// </summary>
    [BepInPlugin(Guid, "Rope swing example", "0.1.0")]
    [BepInDependency(Api.PluginGuid)]
    public sealed class RopeSwingPlugin : BaseUnityPlugin
    {
        public const string Guid = "example.ropeswing";

        private static readonly Source RopeSource = new Source(Guid, "rope");
        private static readonly MotionStep StepFn = Step;
        private static MotionLease s_lease;
        private static Vector3 s_anchor;
        private static float s_length;

        /// <summary>Hooks the player to a rope from <paramref name="anchor"/> of <paramref name="length"/> metres.</summary>
        public static bool Attach(Player player, Vector3 anchor, float length)
        {
            if (s_lease != null && s_lease.IsActive) return false;
            s_anchor = anchor;
            s_length = Mathf.Max(1f, length);
            if (!PlayerMotion.TryStart(player, RopeSource, StepFn, OnEnded, out MotionLease lease)) return false;
            if (!lease.IsActive) return false; // ended during admission (see the class comment)
            s_lease = lease;
            return true;
        }

        /// <summary>Lets go; the game keeps the player's momentum.</summary>
        public static void Detach() => s_lease?.Dispose();

        /// <summary>Unloading this plugin lets go, so Volund does not keep calling a step from an unloaded plugin.</summary>
        private void OnDestroy() => Detach();

        private static void OnEnded(MotionEnd reason)
        {
            // Called once. Do not reach for the body here; Volund has already handed it back (or left it alone if this
            // machine no longer owns the player).
            s_lease = null;
        }

        private static MotionCommand Step(in MotionFrame f)
        {
            if (f.InSwimDepth) return MotionCommand.Finish();
            Vector3 fromAnchor = f.Center - s_anchor;
            float distance = fromAnchor.magnitude;
            if (distance < s_length || distance < 1e-3f)
                return MotionCommand.Walk(Vector3.zero); // slack: walking, jumping and falling are the game's
            // Taut: remove the outward part of the velocity (the rope cannot stretch) and let engine gravity swing it.
            Vector3 radial = fromAnchor / distance;
            Vector3 v = f.Velocity;
            float outward = Vector3.Dot(v, radial);
            if (outward > 0f) v -= radial * outward;
            // Pull back what the last step overshot, gently.
            v -= radial * ((distance - s_length) / f.Dt * 0.5f);
            v += new Vector3(f.Wind.x, 0f, f.Wind.z) * f.Dt; // the wind once, as the game's walking would not run
            return MotionCommand.Drive(v, BodyMode.EngineGravity, MotionCommand.GameFriction, FallMode.Vanilla, MotionPose.Airborne);
        }
    }
}
