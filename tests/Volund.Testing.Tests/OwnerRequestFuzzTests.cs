using Volund.Contracts;
using Volund.Net;
using Volund.Testing;
using Xunit.Abstractions;

namespace Volund.Tests;

// Owner requests under link delay, jitter, duplication and reordering, with stale owner views written on either side,
// relogs, held links and rebuilds: one final answer per ticket, and a handler runs once, only on a machine that owns the
// loaded body.
public class OwnerRequestFuzzTests
{
    private readonly ITestOutputHelper output;
    public OwnerRequestFuzzTests(ITestOutputHelper output) => this.output = output;
    private static readonly Source Key = new("fixture", "fuzz");
    public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 50).Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(Seeds))]
    public void OneFinalAnswerAndOneHandlerRunUnderLatency(int seed)
    {
        var rng = new Random(seed);
        var kit = new NetKit(3, seed);
        for (int i = 0; i < 10; i++) kit.Step();
        kit.OwnerSyncDelay = rng.NextDouble() < .5 ? rng.NextDouble() * 1.2 : .1;
        foreach (var c in kit.Clients)
            foreach (var l in new[] { kit.Link(kit.Server, c), kit.Link(c, kit.Server) })
            {
                l.Delay = rng.NextDouble() * .12; l.Jitter = rng.NextDouble() * .04;
                l.Duplicate = rng.NextDouble() < .3 ? rng.NextDouble() * .3 : 0;
                l.Reorder = rng.NextDouble() < .3 ? rng.NextDouble() * .05 : 0;
            }
        var calls = new Dictionary<Guid, int>();
        var bad = new List<string>();
        var bodies = new List<KitObject>();
        for (int i = 0; i < 3; i++)
        {
            var b = kit.Spawn("body", default, kit.Clients[rng.Next(3)]);
            foreach (var c in kit.Clients) kit.Load(c, b);
            bodies.Add(b);
        }
        void Register(KitMachine m) => m.Requests.Handle(Key, r =>
        {
            calls[r.Id] = calls.TryGetValue(r.Id, out var n) ? n + 1 : 1;
            var rec = kit.Find(r.Target);
            if (rec == null || rec.OwnerSeenBy(m) != m.Peer || rec.Loaded(m) == null)
                bad.Add($"{kit.Elapsed:F2} handler on {m.Peer} without local ownership of {r.Target.Id}");
            return rng.Next(4) == 0 ? OwnerVerdict.Refuse("no") : OwnerVerdict.Admit();
        });
        foreach (var m in kit.Clients) Register(m);
        kit.ServerStarted += Register;
        var tickets = new List<(OwnerRequestTicket T, List<OwnerAnswer> A, double Sent, float Timeout)>();
        var held = new List<(KitLink L, double Until)>();
        var log = new List<string>();
        double next = 0;
        try
        {
            while (kit.Elapsed < 30)
            {
                kit.Step();
                foreach (var h in held.Where(h => kit.Elapsed >= h.Until).ToArray()) { h.L.Release(); held.Remove(h); }
                foreach (var t in tickets)
                    if (t.T.Pending && kit.Elapsed > t.Sent + t.Timeout + 1.5) bad.Add($"ticket {t.T.Id} pending {kit.Elapsed - t.Sent:F2}s after send, timeout {t.Timeout}");
                if (kit.Elapsed < next) continue;
                next = kit.Elapsed + .05 + rng.NextDouble() * .3;
                var on = kit.Clients.Where(c => c.Connected).ToArray();
                var body = bodies[rng.Next(bodies.Count)];
                int roll = rng.Next(100);
                if (roll < 45)
                {
                    var from = rng.Next(4) == 0 ? kit.Server : on[rng.Next(on.Length)];
                    var answers = new List<OwnerAnswer>();
                    float timeout = .5f + (float)rng.NextDouble() * 3.5f;
                    var t = from.Requests.Send(Key, body.Key, new byte[] { 1 }, timeout, answers.Add);
                    tickets.Add((t, answers, kit.Elapsed, timeout));
                    log.Add($"{kit.Elapsed:F2} send {from.Peer} -> {body.Key.Id} {t.Id}");
                }
                else if (roll < 70)
                {
                    var to = on[rng.Next(on.Length)];
                    var writer = rng.Next(3) == 0 ? kit.Server : to;
                    if (body.PositionSeenBy(writer) == null) continue;
                    kit.Handoff(body, to, writer);
                    log.Add($"{kit.Elapsed:F2} handoff {body.Key.Id} -> {to.Peer} by {writer.Peer}");
                }
                else if (roll < 80)
                {
                    var m = on[rng.Next(on.Length)];
                    kit.Unload(m, body); kit.Load(m, body);
                }
                else if (roll < 90)
                {
                    var c = on[rng.Next(on.Length)];
                    var l = rng.Next(2) == 0 ? kit.Link(kit.Server, c) : kit.Link(c, kit.Server);
                    l.Hold(); held.Add((l, kit.Elapsed + rng.NextDouble() * 2));
                }
                else if (roll < 94)
                {
                    var c = on[rng.Next(on.Length)];
                    kit.Relog(c);
                    foreach (var b in bodies) kit.Load(c, b);
                    log.Add($"{kit.Elapsed:F2} relog {c.Peer}");
                }
            }
            foreach (var h in held) h.L.Release();
            kit.RunUntil(() => false, 10);
        }
        catch (InvalidOperationException e) { output.WriteLine(string.Join("\n", log.TakeLast(30))); throw new Xunit.Sdk.XunitException($"seed {seed}: {e.Message}"); }
        foreach (var t in tickets)
        {
            var finals = t.A.Where(a => a.Kind != OwnerAnswerKind.Ended).ToArray();
            if (finals.Length != 1) bad.Add($"ticket {t.T.Id}: {finals.Length} final answers ({string.Join(",", t.A.Select(a => a.Kind))})");
            calls.TryGetValue(t.T.Id, out var n);
            if (n > 1) bad.Add($"ticket {t.T.Id}: handler ran {n} times");
            if (finals.Length == 1 && (finals[0].Kind == OwnerAnswerKind.Admitted || finals[0].Kind == OwnerAnswerKind.Refused) && n != 1)
                bad.Add($"ticket {t.T.Id}: {finals[0].Kind} with {n} handler runs");
        }
        output.WriteLine($"seed {seed}: tickets {tickets.Count}, kinds {string.Join(",", tickets.SelectMany(t => t.A).GroupBy(a => a.Kind).Select(g => g.Key + "=" + g.Count()))}");
        if (bad.Count > 0) { output.WriteLine(string.Join("\n", log.TakeLast(25))); Assert.Fail($"seed {seed}: " + string.Join("; ", bad.Distinct().Take(6))); }
    }
}
