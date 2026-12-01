using System;
using System.Numerics;
using Volund.Contracts;

namespace Volund.Control
{
    // Work on a copy until all bound calls succeed, then hand the buttons to native SetControls.
    internal struct TraversalButtons
    {
        internal bool Attack, AttackHold, Secondary, SecondaryHold, Block, BlockHold;
        internal bool Jump, Crouch, Run, AutoRun, Dodge;
    }

    internal sealed class TraversalGate
    {
        internal TraversalActions Blocked;
        internal Vector2 Move;
        private bool jump, refused;
        private float push;

        internal bool Deny(TraversalActions action)
        {
            if ((Blocked & action) == 0) return false;
            refused = true;
            return true;
        }

        internal void Controls(Vector2 move, ref TraversalButtons b)
        {
            Move = move;
            jump |= b.Jump;
            b.Jump = b.Crouch = b.Run = b.AutoRun = false;
            if ((b.Attack || b.AttackHold || b.Secondary || b.SecondaryHold) && Deny(TraversalActions.Attack))
                b.Attack = b.AttackHold = b.Secondary = b.SecondaryHold = false;
            if ((b.Block || b.BlockHold) && Deny(TraversalActions.Block)) b.Block = b.BlockHold = false;
            if (b.Dodge && Deny(TraversalActions.Dodge)) b.Dodge = false;
        }

        internal void Push(float speed) => push = Math.Max(push, speed);
        internal bool TakeJump() { bool value = jump; jump = false; return value; }
        internal bool TakeRefusal() { bool value = refused; refused = false; return value; }
        internal float TakePushSpeed() { float value = push; push = 0; return value; }
    }
}
