using System;
using System.Collections;
using Bench.Harness;
using UnityEngine;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// Test creatures: spawned by the scenario, tracked as fixtures (the world's authority removes them after the
    /// scenario, whatever happened), owned by this client when spawned here.
    /// </summary>
    public static class Creatures
    {
        /// <summary>A creature prefab earlier in-game scenarios against this library spawned and hit.</summary>
        public const string Boar = "Boar";

        /// <summary>
        /// Spawns <paramref name="prefab"/> at <paramref name="at"/>, tracks it as a fixture and gives its
        /// <see cref="Character"/> once its network object is valid and owned here, or null after recording a failure.
        /// With <paramref name="still"/> its AI is switched off: it never moves or attacks on its own, so every hit in the
        /// scenario is one the scenario made. Switching BaseAI off removes it from the game's AI update list
        /// (BaseAI.OnEnable/OnDisable, BaseAI.cs:259-268).
        /// </summary>
        public static IEnumerator Spawn(TestContext ctx, string prefab, Vector3 at, Action<Character> got, bool still = true)
        {
            if (!Registrar.IsDeclaredFixture(prefab))
            {
                // Fail this row here rather than leave a fixture the harness refuses to remove, which aborts the whole batch.
                ctx.Fail($"fixture prefab '{prefab}' is not declared by its group (Registrar.FixturePrefab)");
                got(null);
                yield break;
            }
            GameObject go = ctx.SpawnPrefab(prefab, at);
            if (go == null)
            {
                got(null);
                yield break;
            }
            FixtureScenery.Track(ctx, go, prefab);
            var character = go.GetComponent<Character>();
            if (character == null)
            {
                ctx.Fail($"spawned {prefab} has no Character");
                got(null);
                yield break;
            }
            if (still)
            {
                var ai = go.GetComponent<BaseAI>();
                if (ai != null) ai.enabled = false;
            }
            var view = go.GetComponent<ZNetView>();
            bool ready = false;
            yield return Waits.Until(ctx, () => character && view && view.IsValid() && view.IsOwner(), 5f,
                $"spawned {prefab} is valid and owned here", ok => ready = ok);
            got(ready ? character : null);
        }

        /// <summary>A point beside home: on the ground, <paramref name="distance"/> metres out at <paramref name="degrees"/>.</summary>
        public static Vector3 Beside(TestContext ctx, float distance = 6f, float degrees = 90f) => ctx.PointNearHome(distance, degrees);
    }
}
