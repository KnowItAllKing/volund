using System;
using System.Collections;
using Bench.Harness;
using UnityEngine;

namespace Volund.Scenarios.Framework
{
    public static class Waits
    {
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

        public static IEnumerator FixedSteps(int steps)
        {
            for (int i = 0; i < steps; i++) yield return new WaitForFixedUpdate();
        }
    }
}
