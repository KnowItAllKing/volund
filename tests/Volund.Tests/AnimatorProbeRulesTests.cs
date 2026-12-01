using Volund.Checking;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund.Tests
{
    /// <summary>
    /// The player controller lacks four creature-only parameters. Writes to absent parameters have no effect,
    /// so their absence on the player should leave motion available.
    /// </summary>
    public class AnimatorProbeRulesTests
    {
        private static NamedKeyDependency Player(string key) =>
            Declare.AnimatorParameter("test." + key, "test", key, AnimatorParameterType.Bool, "assembly_valheim", "Character", new Need[0]);

        private static NamedKeyDependency Creature(string key) =>
            Declare.CreatureAnimatorParameter("test." + key, "test", key, AnimatorParameterType.Bool, "assembly_valheim", "Character", new Need[0]);

        [Fact]
        public void ACreatureOnlyParameterAbsentOnThePlayerIsOk()
        {
            var r = AnimatorProbeRules.Judge(Creature("flying"), null, 150);
            Assert.Equal(EntryOutcome.Ok, r.Outcome);
            Assert.Contains("creature", r.Detail);
        }

        [Fact]
        public void APlayerParameterAbsentIsStillMissing()
        {
            var r = AnimatorProbeRules.Judge(Player("onGround"), null, 150);
            Assert.Equal(EntryOutcome.Missing, r.Outcome);
        }

        [Fact]
        public void AWrongTypeIsChangedEvenForACreatureOnlyParameter()
        {
            Assert.Equal(EntryOutcome.Changed, AnimatorProbeRules.Judge(Creature("flying"), "Float", 150).Outcome);
            Assert.Equal(EntryOutcome.Changed, AnimatorProbeRules.Judge(Player("onGround"), "Int", 150).Outcome);
        }

        [Fact]
        public void APresentParameterOfTheRightTypeIsOk()
        {
            Assert.Equal(EntryOutcome.Ok, AnimatorProbeRules.Judge(Player("onGround"), "Bool", 150).Outcome);
            Assert.Equal(EntryOutcome.Ok, AnimatorProbeRules.Judge(Creature("skating"), "Bool", 150).Outcome);
        }

        [Fact]
        public void ExactlyTheFourCreatureParametersAreDeclaredCreatureOnly()
        {
            var creatureOnly = new[] { MotionDependencies.TurnSpeedParam, MotionDependencies.Flying, MotionDependencies.Skating, MotionDependencies.SkateGliding };
            Assert.All(creatureOnly, d => Assert.True(d.CreatureOnly, d.Id));
            var onThePlayer = new[] { MotionDependencies.ForwardSpeed, MotionDependencies.SidewaySpeed, MotionDependencies.InWater,
                MotionDependencies.OnGround, MotionDependencies.Encumbered, MotionDependencies.Slipping };
            Assert.All(onThePlayer, d => Assert.False(d.CreatureOnly, d.Id));
        }
    }
}
