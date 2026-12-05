using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Bench.Harness;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// Registrations a scenario asks the server to make (a sleep limit, a floor, a listener on the server), held on the
    /// server until released. A scenario releases its own at the end of its normal path; whatever is left (a failed
    /// assertion, the time limit, a lost connection) is released by the plugin's recovery step before the next scenario,
    /// which records it among the recovery's actions.
    /// </summary>
    /// <remarks>
    /// Server side: a group's query handler calls <see cref="Hold"/> and returns the ID in its answer. Client side:
    /// <c>yield return ServerFixtures.Release(ctx, id)</c>. In single player both sides are this process.
    /// </remarks>
    public static class ServerFixtures
    {
        private static readonly Dictionary<string, (string What, IDisposable Registration)> s_held =
            new Dictionary<string, (string, IDisposable)>(StringComparer.Ordinal);
        private static long s_next;

        private static ServerQuery s_query;

        /// <summary>On the server: holds <paramref name="registration"/> until released; returns its ID.</summary>
        public static string Hold(string what, IDisposable registration)
        {
            if (registration == null) throw new ArgumentNullException(nameof(registration));
            string id = "h" + Observe.Text(++s_next);
            s_held.Add(id, (what ?? "a registration", registration));
            return id;
        }

        /// <summary>On the server: what is held, by ID.</summary>
        public static IEnumerable<string> Held => s_held.Select(kv => kv.Key + " " + kv.Value.What);

        /// <summary>Asks the server to release a held registration; a failure is recorded when it is unknown or throws.</summary>
        public static IEnumerator Release(TestContext ctx, string id)
        {
            if (string.IsNullOrEmpty(id)) yield break;
            yield return s_query.Ask(ctx, new[] { "release", id }, _ => { });
        }

        // ---------------------------------------------------------------- the framework's query and recovery step

        internal static void Register(Registrar registrar)
        {
            s_query = registrar.Query("volund-fixtures", Answer);
            registrar.RecoverStep(Recover);
        }

        private static string Answer(long sender, string[] args, ServerAnswer answer)
        {
            string verb = args.Length > 0 ? args[0] : "";
            if (verb == "release" && args.Length == 2)
            {
                if (!s_held.TryGetValue(args[1], out var held)) return $"no held registration {args[1]}";
                s_held.Remove(args[1]);
                held.Registration.Dispose();
                answer.Put("released", held.What);
                return null;
            }
            if (verb == "clear" && args.Length == 1)
            {
                var errors = new List<string>();
                var released = new List<string>();
                foreach (var id in s_held.Keys.ToList())
                {
                    var held = s_held[id];
                    s_held.Remove(id);
                    released.Add(held.What);
                    try { held.Registration.Dispose(); }
                    catch (Exception e) { errors.Add($"{held.What}: {e.GetType().Name}: {e.Message}"); }
                }
                answer.Put("released", string.Join("; ", released));
                return errors.Count == 0 ? null : "releasing threw: " + string.Join("; ", errors);
            }
            return "usage: volund-fixtures release <id> | clear";
        }

        private static IEnumerator Recover(List<string> actions, Action<string> fatal)
        {
            foreach (string what in Scope.CloseAll())
                actions.Add($"volund: removed '{what}', left registered by an earlier scenario");
            if (VolundFreeServer.SkipServerCleanup(actions)) yield break;
            ServerReply reply = null;
            yield return s_query.Send(new[] { "clear" }, r => reply = r);
            if (reply.Error != null)
            {
                // Not fatal: a scenario that needs the server's registrations gone will fail on its own and say why.
                actions.Add($"volund: could not clear the server's held registrations ({reply.Error})");
                yield break;
            }
            string released = reply.Values.TryGetValue("released", out string r2) ? r2 : "";
            if (released.Length > 0) actions.Add($"volund: released on the server what an earlier scenario left held: {released}");
        }
    }
}
