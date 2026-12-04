using System;
using System.Collections;
using Bench.Harness;
using UnityEngine;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// Waits on conditions, never on a fixed time. Every time limit is in real seconds, like the harness's own: game time
    /// can stop (an empty dedicated server's clock does) or jump (a sleep skip).
    /// </summary>
    public static class Waits
    {
        /// <summary>
        /// Waits until <paramref name="condition"/> holds, then reports true. On the time limit, or when the condition throws,
        /// records a failure naming <paramref name="what"/> and reports false. The condition is evaluated once per frame.
        /// </summary>
        public static IEnumerator Until(TestContext ctx, Func<bool> condition, float timeoutSeconds, string what, Action<bool> held = null)
        {
            float end = Time.realtimeSinceStartup + timeoutSeconds;
            while (true)
            {
                bool done;
                try { done = condition(); }
                catch (Exception e)
                {
                    ctx.Fail($"{what}: the condition threw {e.GetType().Name}: {e.Message}");
                    held?.Invoke(false);
                    yield break;
                }
                if (done)
                {
                    held?.Invoke(true);
                    yield break;
                }
                if (Time.realtimeSinceStartup >= end)
                {
                    ctx.Fail($"{what}: not seen within {timeoutSeconds:0.##} s");
                    held?.Invoke(false);
                    yield break;
                }
                yield return null;
            }
        }

        /// <summary>
        /// Asserts that <paramref name="happened"/> stays false for <paramref name="seconds"/> real seconds, checking every
        /// frame. Use it for "nothing happens", after a positive control has shown that the thing can be seen.
        /// </summary>
        public static IEnumerator Never(TestContext ctx, Func<bool> happened, float seconds, string what)
        {
            float end = Time.realtimeSinceStartup + seconds;
            do
            {
                bool seen;
                try { seen = happened(); }
                catch (Exception e)
                {
                    ctx.Fail($"{what}: the condition threw {e.GetType().Name}: {e.Message}");
                    yield break;
                }
                if (seen)
                {
                    ctx.Fail($"{what}: happened after {seconds - (end - Time.realtimeSinceStartup):0.##} s");
                    yield break;
                }
                yield return null;
            } while (Time.realtimeSinceStartup < end);
            ctx.Assert(true, what);
        }

        /// <summary>Waits until world time (the game's own clock) has advanced <paramref name="worldSeconds"/> from now.</summary>
        public static IEnumerator WorldSeconds(TestContext ctx, double worldSeconds, float timeoutSeconds, Action<bool> held = null)
        {
            double? start = Observe.WorldTime;
            if (start == null)
            {
                ctx.Fail("no world time to wait on");
                held?.Invoke(false);
                yield break;
            }
            yield return Until(ctx, () => Observe.WorldTime is double now && now - start.Value >= worldSeconds, timeoutSeconds,
                $"world time advanced {worldSeconds:0.###} s", held);
        }

        /// <summary>Waits for <paramref name="steps"/> physics steps (game logic that runs in FixedUpdate).</summary>
        public static IEnumerator FixedSteps(int steps)
        {
            for (int i = 0; i < steps; i++) yield return new WaitForFixedUpdate();
        }
    }
}
