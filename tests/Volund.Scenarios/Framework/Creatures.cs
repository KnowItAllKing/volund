using System;
using System.Collections;
using Bench.Harness;
using UnityEngine;

namespace Volund.Scenarios.Framework
{
    public static class Creatures
    {
        public const string Boar = "Boar";

        public static IEnumerator Spawn(TestContext ctx, string prefab, Vector3 at, Action<Character> got, bool still = true)
        {
            if (!Registrar.IsDeclaredFixture(prefab))
            {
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

        public static Vector3 Beside(TestContext ctx, float distance = 6f, float degrees = 90f) => ctx.PointNearHome(distance, degrees);
    }
}
