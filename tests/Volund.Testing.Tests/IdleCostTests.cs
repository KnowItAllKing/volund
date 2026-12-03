using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Testing;

namespace Volund.Tests;

/// <summary>
/// With every network service installed, one registration of each on every machine and nothing in use, an update
/// allocates (almost) nothing. Measured on the test runtime; docs/release-gates.md asks for the same in the game.
/// </summary>
public class IdleCostTests
{
    // Bytes allocated by 1,000 idle updates of one service on one machine (a frame runs each once): under one byte per
    // update on average, so nothing per frame. The measured value is zero; the margin absorbs a one-off runtime allocation.
    internal const int BoundPerThousandUpdates = 1000;

    private static readonly Source Source = new("example.idle", "idle");

    private sealed class Rules : BodyHoldRules
    {
        public override string ServerAdmit(HoldRequest r) => null;
        public override HoldPrepare OwnerPrepare(HoldRequest r, object body) => HoldPrepare.Ready();
        public override bool OwnerRestore(HoldSnapshot hold, object body) => true;
        public override Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) => Vector3.Zero;
    }

    private static NetKit Installed(int clients)
    {
        var kit = new NetKit(clients);
        foreach (var m in new[] { kit.Server }.Concat(kit.Clients))
        {
            m.Open(Source, 1024, _ => { });
            m.Requests.Handle(Source, _ => OwnerVerdict.Admit());
            m.Holds.Register(Source, new Rules());
            m.Records(Source);
            m.Kills.Reported += _ => { };
            m.Kills.Credited += _ => { };
        }
        // Past the handshake, identity publication and every first-time path.
        for (int i = 0; i < 500; i++) kit.Step();
        return kit;
    }

    private static long Measure(Action update)
    {
        for (int i = 0; i < 50; i++) update();
        // A collection can charge a whole allocation block to this thread. Sample three full windows.
        long best = long.MaxValue;
        for (int window = 0; window < 3; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) update();
            best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return best;
    }

    public static IEnumerable<object[]> Machines() => new[] { new object[] { "server" }, new object[] { "client" } };

    [Theory]
    [MemberData(nameof(Machines))]
    public void AnIdleUpdateAllocatesAtMostTheBound(string role)
    {
        var kit = Installed(3);
        KitMachine m = role == "server" ? kit.Server : kit.Clients[0];
        var cost = new Dictionary<string, long>
        {
            ["protocol"] = Measure(() => m.Protocol.Update()),
            ["owner requests"] = Measure(() => m.Requests.Router.Update()),
            ["body holds"] = Measure(() => m.Holds.Service.Update()),
            ["kill delivery"] = Measure(() => m.Kills.Delivery.Update()),
            ["records"] = Measure(() => m.TickRecords()),
            ["world clock"] = Measure(() => m.Clock.Update()),
        };
        string report = string.Join(", ", cost.Select(c => $"{c.Key} {c.Value} B"));
        Assert.True(cost.Values.All(v => v <= BoundPerThousandUpdates), $"{role}, bytes in the best of three 1,000-update windows: {report}");
    }
}
