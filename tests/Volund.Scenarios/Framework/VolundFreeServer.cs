using System;
using System.Collections;
using Bench.Harness;

namespace Volund.Scenarios.Framework
{
    /// <summary>
    /// For rows that join a dedicated server without Volund: bench.toml's server flavour <see cref="Flavour"/> (BepInEx, the
    /// bench's preloader and its harness, no plugin of this project), paired with this client's flavour. Such a server runs
    /// neither Volund nor this plugin, so these rows ask it only the harness's own queries.
    /// </summary>
    /// <remarks>
    /// Whether the server is one is read from the server itself: its harness's <c>info</c> query names the plugin under test
    /// it was started with, and the bench starts a flavour without a plugin of the project with none
    /// (harness-api.md, "A flavour with no plugin of the project"). Any other server, and single player, skip the row, so a
    /// broad selection on the usual servers stays green; the row passes only when run against that flavour.
    /// </remarks>
    public static class VolundFreeServer
    {
        /// <summary>The manifest's server flavour without Volund (bench.toml, [flavour.peer]).</summary>
        public const string Flavour = "peer";

        /// <summary>What the runner's server-side recoveries log, once per pass, when they skip on a server without the library.</summary>
        public const string NoServerCleanup = "server runs no plugin of this project: no server-side cleanup";

        // The game session in which Require found the server without a plugin of the project. Keyed on that finding only:
        // any other session, server or answer leaves the server-side recoveries as they are.
        private static ZNet s_freeSession;

        /// <summary>True only after <see cref="Require"/> found this session's server without a plugin of the project.</summary>
        public static bool KnownFree => s_freeSession != null && ReferenceEquals(s_freeSession, ZNet.instance);

        /// <summary>
        /// For a server-side recovery: true, logging <see cref="NoServerCleanup"/> once in <paramref name="actions"/>, when
        /// <see cref="KnownFree"/> holds and the recovery should send nothing; otherwise false.
        /// </summary>
        public static bool SkipServerCleanup(System.Collections.Generic.List<string> actions)
        {
            if (!KnownFree) return false;
            if (!actions.Contains(NoServerCleanup)) actions.Add(NoServerCleanup);
            return true;
        }

        /// <summary>
        /// Gives true when this client is joined to a server started without a plugin of the project; otherwise records a
        /// skip (or a failure when the server cannot be asked) and gives false.
        /// </summary>
        public static IEnumerator Require(TestContext ctx, string row, Action<bool> got)
        {
            string launch = $"game-test-server.sh {row} --flavour {Flavour}";
            s_freeSession = null;
            if (!HarnessMode.ClientOfServer || !ServerLink.Connected)
            {
                ctx.Skip($"needs a client of a dedicated server without Volund ({launch})");
                got(false);
                yield break;
            }
            ServerLink.Reply info = null;
            yield return ServerLink.Query("info", Array.Empty<string>(), r => info = r, 10f);
            if (info == null || !info.Ok)
            {
                ctx.Fail("the server's info query: " + (info?.Error ?? "no reply"));
                got(false);
                yield break;
            }
            string subject = info.Get("subject");
            if (subject != "none")
            {
                ctx.Skip($"runs only against a server without Volund; this server's plugin under test is {subject ?? "unnamed"} ({launch})");
                got(false);
                yield break;
            }
            ctx.Log($"the server runs no plugin of this project (info: subject none; declared server flavour {HarnessMode.ServerFlavour ?? "none"}); " +
                "it is not an unmodified game: BepInEx, the bench's preloader and its harness run there, and the harness patches the game's clock writers");
            s_freeSession = ZNet.instance;
            got(true);
        }
    }
}
