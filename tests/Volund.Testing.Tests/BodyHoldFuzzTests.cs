using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;
using Xunit.Abstractions;

namespace Volund.Tests;

// Randomised schedules with link delay, jitter, duplication, reordering, loss, held links, handoffs written on either
// side, rebuilds, relogs and clock offsets, against the kit's one-driver, deadline and payment monitors.
public class BodyHoldFuzzTests
{
    private readonly ITestOutputHelper output;
    public BodyHoldFuzzTests(ITestOutputHelper output) => this.output = output;

    private static readonly Source A = new("example", "hold");
    private static readonly Source B = new("example", "other");

    private sealed class Ledger
    {
        public readonly Dictionary<Guid, int> Steps = new();
        public readonly List<string> Overruns = new();
        public Func<double> ServerTime;
        public double Confirm = 2;
        public bool Stationary;
    }

    private sealed class Rules : BodyHoldRules
    {
        private readonly Ledger ledger;
        public Rules(Ledger ledger) => this.ledger = ledger;
        public override string ServerAdmit(HoldRequest r) => null;
        public override HoldPrepare OwnerPrepare(HoldRequest r, object body) => HoldPrepare.Ready(new byte[1]);
        public override bool OwnerRestore(HoldSnapshot hold, object body) => true;
        public override Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds)
        {
            var h = Assert.Single(holds);
            ledger.Steps[h.HoldId] = ledger.Steps.TryGetValue(h.HoldId, out var n) ? n + 1 : 1;
            if (ledger.ServerTime() > h.Deadline + ledger.Confirm + .1)
                ledger.Overruns.Add($"{h.HoldId} server={ledger.ServerTime():F3} deadline={h.Deadline:F3}");
            return ledger.Stationary ? Vector3.Zero : Vector3.UnitX;
        }
    }

    private sealed class Ticket
    {
        public HoldTicket T;
        public int Debits, Refunds;
        public readonly List<HoldOutcomeKind> Outcomes = new();
    }

    public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 50).Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(Seeds))]
    public void OneDriverOnePaymentAndNoOverrunUnderLatency(int seed)
    {
        var rng = new Random(seed);
        var kit = new NetKit(3, seed);
        var ledger = new Ledger { ServerTime = () => kit.WorldTime, Stationary = seed % 2 == 0 };
        var scopes = new Dictionary<(KitMachine, Source), BodyHoldScope>();
        foreach (var m in kit.Clients.Append(kit.Server))
            foreach (var s in new[] { A, B })
                scopes[(m, s)] = m.Holds.Register(s, new Rules(ledger));
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 3 && kit.Clients.All(c => c.Ready.Count > 0), 2));
        kit.OwnerSyncDelay = rng.NextDouble() < .5 ? rng.NextDouble() * 1.5 : .1;
        foreach (var c in kit.Clients)
        {
            c.ClockOffset = (rng.NextDouble() - .5) * .6;
            foreach (var l in new[] { kit.Link(kit.Server, c), kit.Link(c, kit.Server) })
            {
                l.Delay = rng.NextDouble() * .08;
                l.Jitter = rng.NextDouble() * .03;
                l.Duplicate = rng.NextDouble() < .3 ? rng.NextDouble() * .3 : 0;
                l.Reorder = rng.NextDouble() < .3 ? rng.NextDouble() * .05 : 0;
                l.Loss = rng.NextDouble() < .3 ? rng.NextDouble() * .05 : 0;
            }
        }
        var bodies = new List<KitObject>();
        for (int i = 0; i < 3; i++)
        {
            var b = kit.Spawn("body", default, kit.Clients[rng.Next(2)]);
            foreach (var c in kit.Clients) kit.Load(c, b);
            bodies.Add(b);
        }
        var tickets = new List<Ticket>();
        var log = new List<string>();
        var held = new List<(KitLink Link, double Until)>();
        double next = 0;
        try
        {
            while (kit.WorldTime < 30)
            {
                kit.Step();
                foreach (var h in held.Where(h => kit.WorldTime >= h.Until).ToArray()) { h.Link.Release(); held.Remove(h); }
                if (kit.WorldTime < next) continue;
                next = kit.WorldTime + .05 + rng.NextDouble() * .4;
                var connected = kit.Clients.Where(c => c.Connected).ToArray();
                if (connected.Length == 0) continue;
                int roll = rng.Next(100);
                var body = bodies[rng.Next(bodies.Count)];
                if (roll < 30)
                {
                    var payer = connected[rng.Next(connected.Length)];
                    var scope = scopes[(payer, rng.Next(2) == 0 ? A : B)];
                    var t = new Ticket();
                    t.T = scope.Request(body.Key, new byte[] { 1 }, .5 + rng.NextDouble() * 5,
                        () => { t.Debits++; return true; }, _ => t.Refunds++, o => t.Outcomes.Add(o.Kind));
                    tickets.Add(t);
                    log.Add($"{kit.WorldTime:F2} request {payer.Peer} {body.Key.Id} {t.T.Id}");
                }
                else if (roll < 40 && tickets.Count > 0)
                {
                    var t = tickets[rng.Next(tickets.Count)];
                    foreach (var pair in scopes.Where(p => p.Key.Item1.Connected)) pair.Value.Release(t.T.Id);
                    log.Add($"{kit.WorldTime:F2} release {t.T.Id}");
                }
                else if (roll < 65)
                {
                    var to = connected[rng.Next(connected.Length)];
                    var writer = rng.Next(3) == 0 ? kit.Server : to;
                    if (body.PositionSeenBy(writer) == null) continue;
                    kit.Handoff(body, to, writer);
                    log.Add($"{kit.WorldTime:F2} handoff {body.Key.Id} -> {to.Peer} by {writer.Peer}");
                }
                else if (roll < 78)
                {
                    var on = connected[rng.Next(connected.Length)];
                    kit.Unload(on, body);
                    kit.Load(on, body);
                    log.Add($"{kit.WorldTime:F2} rebuild {body.Key.Id} on {on.Peer}");
                }
                else if (roll < 88)
                {
                    var c = connected[rng.Next(connected.Length)];
                    var link = rng.Next(2) == 0 ? kit.Link(kit.Server, c) : kit.Link(c, kit.Server);
                    link.Hold();
                    held.Add((link, kit.WorldTime + rng.NextDouble() * 3));
                }
                else if (roll < 91)
                {
                    var c = connected[rng.Next(connected.Length)];
                    kit.Relog(c);
                    foreach (var b in bodies) kit.Load(c, b);
                    log.Add($"{kit.WorldTime:F2} relog -> {c.Peer}");
                }
                else if (roll < 94)
                    kit.Clients[rng.Next(3)].ClockOffset = (rng.NextDouble() - .5) * .6;
                else if (roll < 97)
                {
                    var c = connected[rng.Next(connected.Length)];
                    if (body.PositionSeenBy(c) == null) continue;
                    kit.Handoff(body, null, c);
                    log.Add($"{kit.WorldTime:F2} relinquish {body.Key.Id} by {c.Peer}");
                }
            }
            foreach (var h in held) h.Link.Release();
            foreach (var c in kit.Clients)
                foreach (var l in new[] { kit.Link(kit.Server, c), kit.Link(c, kit.Server) })
                { l.Loss = 0; l.Duplicate = 0; l.Reorder = 0; }
            // A paid ticket's local cutoff is its duration plus three setup phases, a confirmation and 60 seconds.
            kit.RunUntil(() => tickets.All(t => !t.T.Pending), 75);
        }
        catch (InvalidOperationException e)
        {
            output.WriteLine(string.Join("\n", log.TakeLast(40)));
            throw new Xunit.Sdk.XunitException($"seed {seed}: {e.Message}");
        }
        output.WriteLine($"seed {seed}: tickets {tickets.Count}, committed {tickets.Count(t => t.Outcomes.Contains(HoldOutcomeKind.Committed))}, " +
            $"driven {ledger.Steps.Count}, handoffs {log.Count(l => l.Contains(" handoff "))}");
        Assert.Empty(ledger.Overruns);
        foreach (var t in tickets)
        {
            var decided = t.Outcomes.Where(o => o != HoldOutcomeKind.Ended).ToArray();
            Assert.True(decided.Length == 1, $"seed {seed}: ticket {t.T.Id} outcomes {string.Join(",", t.Outcomes)} pending={t.T.Pending}");
            Assert.True(t.Debits <= 1);
            Assert.True(t.Refunds == (decided[0] == HoldOutcomeKind.Aborted && t.Debits == 1 ? 1 : 0),
                $"seed {seed}: ticket {t.T.Id} {decided[0]} debits={t.Debits} refunds={t.Refunds}");
        }
    }
}
