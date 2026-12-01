using System.Numerics;
using Volund.Contracts;
using Volund.Control;

namespace Volund.Tests
{
    public class TraversalGateTests
    {
        [Theory]
        [InlineData(TraversalActions.Attack)]
        [InlineData(TraversalActions.Block)]
        [InlineData(TraversalActions.Dodge)]
        [InlineData(TraversalActions.Tool)]
        [InlineData(TraversalActions.Build)]
        [InlineData(TraversalActions.Interact)]
        public void OnlyAttemptedBlockedActionsLatchARefusal(TraversalActions action)
        {
            var gate = new TraversalGate();
            Assert.False(gate.Deny(action));
            gate.Blocked = action;
            Assert.False(gate.TakeRefusal());
            Assert.True(gate.Deny(action));
            Assert.False(gate.Deny(TraversalActions.None));
            Assert.True(gate.TakeRefusal());
            Assert.False(gate.TakeRefusal());
        }

        [Fact]
        public void TraversalConsumesJumpAndCrouchBeforeThePoseClaims()
        {
            var gate = new TraversalGate { Blocked = TraversalActions.Attack | TraversalActions.Dodge };
            var b = new TraversalButtons { AttackHold = true, Secondary = true, BlockHold = true,
                Dodge = true, Jump = true, Run = true, Crouch = true, AutoRun = true };
            gate.Controls(Vector2.UnitX, ref b);
            Assert.False(b.Crouch || b.Jump || b.Run || b.AutoRun || b.Dodge || b.AttackHold || b.Secondary);
            Assert.True(b.BlockHold);
            Assert.Equal(Vector2.UnitX, gate.Move);
            Assert.True(gate.TakeRefusal());
            gate.Controls(Vector2.Zero, ref b);
            Assert.True(gate.TakeJump());
            Assert.False(gate.TakeJump());
            Assert.False(gate.TakeRefusal());
        }
    }
}
