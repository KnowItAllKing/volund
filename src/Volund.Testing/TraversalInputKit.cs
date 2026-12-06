using System;
using System.Numerics;
using Volund.Contracts;
using Volund.Control;

namespace Volund.Testing
{
    /// <summary>Script movement, blocked actions, jump presses and pushback.</summary>
    public sealed class TraversalInputKit : ITraversalInput, IDisposable
    {
        private readonly TraversalGate gate = new TraversalGate();
        /// <inheritdoc/>
        public bool IsActive { get; private set; } = true;
        /// <inheritdoc/>
        public TraversalActions Blocked { get => gate.Blocked; set => gate.Blocked = value; }
        /// <inheritdoc/>
        public Vector2 Move { get => IsActive ? gate.Move : default; set => gate.Move = value; }
        /// <summary>Record a jump press for the next take.</summary>
        public void PressJump()
        {
            if (!IsActive) return;
            var buttons = new TraversalButtons { Jump = true };
            gate.Controls(Move, ref buttons);
        }
        /// <summary>Record a received pushback speed in metres per second.</summary>
        public void Push(float speed) { if (IsActive) gate.Push(speed); }
        /// <summary>Record an attempted action and return whether the active gate blocks it. A blocked
        /// <see cref="TraversalActions.Build"/> is not recorded as a refusal, as in a game.</summary>
        public bool Deny(TraversalActions action)
        {
            if (!IsActive) return false;
            bool refused = gate.Deny(action & ~TraversalActions.Build);
            return refused || (Blocked & action) != 0;
        }
        /// <inheritdoc/>
        public bool TakeJump() => IsActive && gate.TakeJump();
        /// <inheritdoc/>
        public bool TakeRefusal() => IsActive && gate.TakeRefusal();
        /// <inheritdoc/>
        public float TakePushSpeed() => IsActive ? gate.TakePushSpeed() : 0;
        /// <summary>Release this handle and stop applying its effect.</summary>
        public void Dispose() => IsActive = false;
    }
}
