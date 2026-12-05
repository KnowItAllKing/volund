using System;
using System.Collections;
using Bench.Harness;

namespace Volund.Scenarios.Framework
{
    public static class VolundFreeServer
    {
        public const string Flavour = "peer";

        public static IEnumerator Require(TestContext ctx, string row, Action<bool> got)
        {
            string launch = $"game-test-server.sh {row} --flavour {Flavour}";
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
            got(true);
        }
    }
}
