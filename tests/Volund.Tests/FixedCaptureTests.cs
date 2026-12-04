using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Bodies;

namespace Volund.Tests
{
    public class FixedCaptureTests
    {
        private static FixedCapture.Hit Body(float distance) => new(distance, true, false);
        private static FixedCapture.Hit Own(float distance) => new(distance, true, true);
        private static FixedCapture.Hit Free(float distance) => new(distance, false, false);

        [Fact]
        public void RagdollHitsInFrontOfTerrainAreSkipped()
        {
            var hits = new[] { Body(.613f), Body(.672f), Free(.752f) };
            Assert.Equal(2, FixedCapture.First(hits));
        }

        [Fact]
        public void AFloorPieceWithoutARigidbodyStaysTheHitInFrontOfTerrain()
        {
            var hits = new[] { Free(.30f), Free(.50f) };
            Assert.Equal(0, FixedCapture.First(hits));
        }

        [Fact]
        public void TheSubjectsOwnBodyIsSkipped()
        {
            var hits = new[] { Own(0f), Free(.4f) };
            Assert.Equal(1, FixedCapture.First(hits));
        }

        [Fact]
        public void OnlyRigidbodyHitsGiveNoCandidate()
        {
            Assert.Equal(-1, FixedCapture.First(new[] { Own(0f), Body(.2f), Body(.3f) }));
            Assert.Equal(-1, FixedCapture.First(System.Array.Empty<FixedCapture.Hit>()));
        }

        // The game returns ray hits in no set order; the nearest hit without a rigidbody is taken either way, also when a
        // farther one comes first.
        [Fact]
        public void HitOrderDoesNotChangeTheCandidate()
        {
            Assert.Equal(0, FixedCapture.First(new[] { Free(.752f), Body(.613f), Free(.9f), Body(.672f) }));
            Assert.Equal(2, FixedCapture.First(new[] { Free(.9f), Body(.613f), Free(.752f), Body(.672f) }));
        }

        // A gap that is not a finite number never wins, not even the first one under an infinite limit.
        [Theory]
        [InlineData(float.PositiveInfinity, float.PositiveInfinity)]
        [InlineData(float.NaN, float.PositiveInfinity)]
        [InlineData(float.NaN, .5f)]
        public void ANonFiniteGapNeverWins(float candidate, float limit)
        {
            var choice = new FixedCapture();
            Assert.False(choice.Closer(candidate, limit));
            Assert.Equal(float.PositiveInfinity, choice.Gap);
            Assert.True(choice.Closer(.25f, limit));
            Assert.False(choice.Closer(candidate, limit));
            Assert.Equal(.25f, choice.Gap);
        }

        // Capture and Trace need the game's physics, so this reads the built Volund.dll. The picker looks past bodies on a
        // ray of any length, while Trace refuses a full hit buffer before it filters them; Capture must therefore run the
        // contact through TryError, which runs Trace, after building it and before the clearance check, and must branch
        // on the answer rather than discard it.
        [Fact]
        public void CaptureRunsTheFirstRecheckBeforeReturningAContact()
        {
            using var dll = CallbackDisciplineTests.Volund();
            var surface = dll.GetType("Volund.Game.FixedSurface");
            var capture = Assert.Single(surface.Methods, m => m.Name == "Capture" && m.IsPrivate);
            var code = capture.Body.Instructions.ToList();
            bool Calls(Instruction i, string name, int parameters) => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                i.Operand is MethodReference m && m.DeclaringType.FullName == surface.FullName && m.Name == name &&
                m.Parameters.Count == parameters;
            int built = Assert.Single(Enumerable.Range(0, code.Count), i => code[i].OpCode == OpCodes.Newobj &&
                code[i].Operand is MethodReference m && m.DeclaringType.FullName == surface.FullName);
            int recheck = code.FindIndex(i => Calls(i, "TryError", 1));
            int clear = code.FindIndex(i => Calls(i, "Clear", 2));
            Assert.True(recheck >= 0, "Capture never calls TryError, so it can return a contact that Trace refuses.");
            Assert.True(built < recheck && recheck < clear, $"Capture builds at {built}, rechecks at {recheck}, clears at {clear}.");
            Assert.True(code[recheck + 1].OpCode.FlowControl == FlowControl.Cond_Branch,
                $"Capture follows TryError with {code[recheck + 1]}, not a branch on its answer.");
        }

        // Per part the first hit without a rigidbody, across parts the smallest gap within the limit; a part whose hits
        // all have a rigidbody gives nothing, and a tie keeps the earlier part.
        [Theory]
        [InlineData(new[] { .4f, float.NaN, .25f, .3f }, .5f, 2)]
        [InlineData(new[] { .25f, .25f }, .5f, 0)]
        [InlineData(new[] { .6f, .45f }, .5f, 1)]
        [InlineData(new[] { .6f, float.NaN }, .5f, -1)]
        [InlineData(new[] { .5f }, .5f, 0)]
        public void AcrossPartsTheSmallestGapWithinTheLimitWins(float[] gaps, float limit, int expected)
        {
            var choice = new FixedCapture();
            Assert.Equal(float.PositiveInfinity, choice.Gap);
            int chosen = -1;
            for (int part = 0; part < gaps.Length; part++)
            {
                // NaN marks a part whose ray met only bodies: a ragdoll limb near the subject and nothing fixed.
                var hits = float.IsNaN(gaps[part]) ? new[] { Body(.05f) } : new[] { Body(.05f), Free(gaps[part]) };
                int index = FixedCapture.First(hits);
                if (index < 0) continue;
                if (choice.Closer(hits[index].Distance, limit)) chosen = part;
            }
            Assert.Equal(expected, chosen);
            if (expected >= 0) Assert.Equal(gaps[expected], choice.Gap);
        }
    }
}
