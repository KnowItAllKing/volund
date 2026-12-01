using System;

namespace Volund.Control
{
    /// <summary>What a step asked for, as the tick flow sees it.</summary>
    internal enum StepKind
    {
        Finish = 0,
        Walk,
        Drive,
    }

    /// <summary>The game side of one physics tick for the controlled player (implemented by the motion driver).</summary>
    internal interface ITickPort
    {
        /// <summary>
        /// Takes the frame's measurements. Each wind sample is a consumer callback run through its wrapper and followed
        /// by the decision (<see cref="MotionArbiter.Decision"/> on <paramref name="lease"/>); sampling stops at the first
        /// failed decision. False when a decision failed.
        /// </summary>
        bool Measure(LeaseCore lease);

        /// <summary>
        /// Runs the holder's step (consumer code) through its wrapper, followed by the decision, and records what it
        /// asked for in <see cref="LastStep"/>; allocation-free. Returns the decision; an exception is described in
        /// <paramref name="error"/> (formatted inside the guard).
        /// </summary>
        bool Step(LeaseCore lease, out string error);

        /// <summary>What the last <see cref="Step"/> asked for.</summary>
        StepKind LastStep { get; }

        /// <summary>Writes the Drive to the body.</summary>
        void ApplyDrive();

        /// <summary>Sets up the Walk drift (the game's branch then runs).</summary>
        void ApplyWalk();

        /// <summary>
        /// True when the player may still be handed to the game's own branch: Volund open (no shutdown pending), the
        /// player alive, this machine's, controllable.
        /// </summary>
        bool GameMayRun();

        /// <summary>Records that this tick is refused: the game's branch and the rest of UpdateMotion are skipped.</summary>
        void Refuse();
    }

    /// <summary>
    /// The decisions of one physics tick, in one place, game-free so they are tested off-game. Every consumer callback
    /// (gates, wind samples, the step, an end notification) runs through its wrapper and is followed by the one decision,
    /// <see cref="MotionArbiter.Verify"/> (or, once the lease has ended, <see cref="ITickPort.GameMayRun"/>); a failure
    /// takes the one exit, <see cref="ITickPort.Refuse"/>, which writes nothing and skips the game's branch and the rest
    /// of UpdateMotion. Return values are Harmony prefix results: false skips the game's method.
    /// </summary>
    internal static class TickFlow
    {
        /// <summary>The UpdateMotion prefix: the check, then the gates, each followed by the check.</summary>
        internal static bool BeforeMotion(MotionArbiter arbiter, LeaseCore lease, ITickPort port)
        {
            if (!arbiter.Verify(lease)) return Refuse(port);
            if (arbiter.Gates.Count == 0) return true;
            // A gate's refusal ends the lease normally (the game may walk this tick if the player is still ours); a
            // failed decision after a gate has ended it for a reason that also stops the game.
            return arbiter.CheckGates(lease) || AfterEnd(port);
        }

        /// <summary>The walking or swimming prefix: the check, measure, step, apply; each callback followed by the decision.</summary>
        internal static bool Branch(MotionArbiter arbiter, LeaseCore lease, ITickPort port)
        {
            if (!arbiter.Verify(lease)) return Refuse(port);
            if (!port.Measure(lease)) return AfterEnd(port);
            bool go = port.Step(lease, out string error);
            if (error != null)
            {
                arbiter.StepFaulted(lease, error);
                return AfterEnd(port);
            }
            if (!go) return AfterEnd(port);
            switch (port.LastStep)
            {
                case StepKind.Drive:
                    port.ApplyDrive();
                    return false;
                case StepKind.Walk:
                    port.ApplyWalk();
                    return true;
                default:
                    arbiter.End(lease, MotionEnd.Released); // its end notification is consumer code too
                    return AfterEnd(port);
            }
        }

        /// <summary>After a callback ended the lease (or a decision failed): the game may run only for a player still alive, ours and controllable, with Volund open.</summary>
        internal static bool AfterEnd(ITickPort port) => port.GameMayRun() || Refuse(port);

        private static bool Refuse(ITickPort port)
        {
            port.Refuse();
            return false;
        }
    }
}
