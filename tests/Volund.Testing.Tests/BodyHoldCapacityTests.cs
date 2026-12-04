using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public partial class BodyHoldTests
{
    private sealed class Population
    {
        internal readonly NetKit Kit;
        internal readonly KitMachine Destination;
        internal readonly List<KitObject> Bodies = new();
        internal readonly List<(int Index, HoldOutcome Result)> Outcomes = new();
        internal readonly List<HoldEnding> Endings = new();
        internal int Charges, Refunds;

        internal Population(int count, bool distributed, double resend = .5, double confirm = 2, bool moving = false, bool pause = false)
        {
            int machines = (count + 3) / 4;
            Kit = new NetKit(machines + 1);
            Destination = Kit.Clients[machines];
            var alternate = new Source("example", "other");
            Rules Configuration() => new Rules { ResendSeconds = resend, ConfirmSeconds = confirm, PauseLocomotion = pause,
                Velocity = moving ? System.Numerics.Vector3.UnitX : System.Numerics.Vector3.Zero };
            Kit.Server.Holds.Register(Source, Configuration()).OperationEnded += Endings.Add;
            Kit.Server.Holds.Register(alternate, Configuration()).OperationEnded += Endings.Add;
            var scopes = Kit.Clients.Select(c => c.Holds.Register(Source, Configuration())).ToArray();
            var other = Kit.Clients.Select(c => c.Holds.Register(alternate, Configuration())).ToArray();
            foreach (var c in Kit.Clients.Where(c => c != Destination)) c.ReferencePosition = new System.Numerics.Vector3(1000, 0, 1000);
            Assert.True(Kit.RunUntil(() => Kit.Server.Ready.Count == machines + 1 && Kit.Clients.All(c => c.Ready.Count == 1), 2));
            for (int i = 0; i < count; i++) Bodies.Add(Kit.Spawn("body", default, distributed ? Kit.Clients[i / 4] : Destination));
            Assert.All(Bodies, b => Assert.True(Kit.RunUntilServerHas(b)));
            for (int i = 0; i < count; i++)
            {
                int index = i;
                var body = Bodies[i];
                (i % 2 == 0 ? scopes : other)[i / 4].Request(body.Key, Array.Empty<byte>(), 30 + .1 * i, () => { Charges++; return true; },
                    _ => Refunds++, h => Outcomes.Add((index, h)));
            }
            Assert.True(Kit.RunUntil(() => Outcomes.Count == count, 5));
        }

        internal void AssertContinuous(IEnumerable<KitObject> bodies)
        {
            var motions = bodies.Select(b => b.Loaded(Destination).Motion).ToArray();
            var started = motions.Select(m => m.Writes).ToArray();
            for (int i = 0; i < 220; i++)
            {
                Kit.Step();
                for (int n = 0; n < motions.Length; n++) Assert.Equal(started[n] + i + 1, motions[n].Writes);
            }
        }
    }

    [Theory]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(200)]
    public void AdmissionReservesOneOwnersStartBudgetBeforeCharging(int count)
    {
        var group = new Population(count, false);
        Assert.Equal(25, group.Charges);
        Assert.Equal(0, group.Refunds);
        Assert.Equal(25, group.Outcomes.Count(o => o.Result.Kind == HoldOutcomeKind.Committed));
        Assert.Equal(count - 25, group.Outcomes.Count(o => o.Result.Kind == HoldOutcomeKind.Aborted &&
            o.Result.Reason == "Owner admission capacity reached"));
        Assert.Equal(25, group.Bodies.Count(b => b.Loaded(group.Destination).Motion.Writes > 0));
        group.AssertContinuous(group.Outcomes.Where(o => o.Result.Kind == HoldOutcomeKind.Committed).Select(o => group.Bodies[o.Index]));
        Assert.Equal(0, group.Kit.Server.RateDrops);
    }

    [Theory]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(200)]
    public void MassHandoffKeepsEarliestDeadlinesAndEndsEachOverflowOnce(int count)
    {
        var group = new Population(count, true);
        Assert.All(group.Outcomes, o => Assert.Equal(HoldOutcomeKind.Committed, o.Result.Kind));
        Assert.True(group.Kit.RunUntil(() => group.Bodies.All(b => b.DataSeenBy(group.Destination, HoldNote.Name) != null), 2));
        foreach (var body in group.Bodies)
        {
            group.Kit.Handoff(body, group.Destination);
            group.Kit.Load(group.Destination, body);
        }
        var kept = group.Bodies.Take(25).Select(b => b.Loaded(group.Destination).Motion).ToArray();
        double end = group.Kit.Elapsed + 8;
        while (group.Kit.Elapsed < end && kept.Any(m => m.Writes == 0))
        {
            var before = kept.Select(m => m.Writes).ToArray();
            group.Kit.Step();
            for (int i = 0; i < kept.Length; i++)
                if (before[i] != 0) Assert.Equal(before[i] + 1, kept[i].Writes);
        }
        Assert.All(kept, m => Assert.True(m.Writes > 0));
        int steady = group.Kit.Trace.Count;
        group.AssertContinuous(group.Bodies.Take(25));
        var traffic = group.Kit.Trace.Skip(steady).Where(e => e.Kind == "send" && e.To == group.Destination.Peer)
            .Select(e => (e.Time, Bytes: Convert.FromBase64String(e.Data))).Where(e => e.Bytes[0] == 2 &&
                System.Text.Encoding.UTF8.GetString(e.Bytes, 11, 21) == "6/volundholds.renew.1").ToList();
        Assert.Contains(traffic, e => e.Bytes.Length == 282 && e.Bytes[33] == 4);
        foreach (var e in traffic)
        {
            Assert.InRange(e.Bytes.Length, 126, 282);
            Assert.True(traffic.Count(x => x.Time > e.Time - 1 && x.Time <= e.Time) <= 50);
        }
        Assert.Equal(0, group.Kit.Server.RateDrops);
        var ended = group.Outcomes.Where(o => o.Result.Kind == HoldOutcomeKind.Ended).OrderBy(o => o.Index).ToArray();
        Assert.Equal(Enumerable.Range(25, count - 25), ended.Select(o => o.Index));
        Assert.All(ended, o => Assert.Equal("Owner renewal capacity reached", o.Result.Reason));
        Assert.Equal(ended.Length, group.Endings.Count);
        foreach (var (index, outcome) in ended)
        {
            var ending = Assert.Single(group.Endings, e => e.HoldId == outcome.HoldId);
            Assert.Equal((group.Bodies[index].Key, outcome.Reason, true, true),
                (ending.Target, ending.Reason, ending.PaymentConfirmed, ending.DriveGrantSent));
        }
        Assert.All(group.Bodies.Skip(25), b => Assert.Equal(0, b.Loaded(group.Destination).Motion.Writes));
        Assert.Equal(count, group.Charges);
        Assert.Equal(0, group.Refunds);
    }

    private static HoldFrame Message(KitTrace trace)
    {
        if (trace.Kind != "send" && trace.Kind != "receive") return null;
        var bytes = Convert.FromBase64String(trace.Data);
        if (bytes.Length < 11 || bytes[0] != 2) return null;
        int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(9));
        return HoldFrame.Decode(bytes[(11 + length)..]);
    }

    [Fact]
    public void OrdinaryHandoffWaitsForAcknowledgementBeforeSendingTerms()
    {
        var s = new Setup();
        s.Start();
        Assert.True(s.Kit.RunUntil(() => s.Body.DataSeenBy(s.Payer, HoldNote.Name) != null, 1));
        int start = s.Kit.Trace.Count;
        s.Kit.Load(s.Payer, s.Body);
        s.Kit.Handoff(s.Body, s.Payer, s.Owner);
        Assert.True(s.Kit.RunUntil(() => s.P.Steps > 0, .85f));
        var events = s.Kit.Trace.Skip(start).ToList();
        int ack = events.FindIndex(e => e.Kind == "receive" && e.From == s.Owner.Peer && Message(e)?.Op == HoldOp.Revoked);
        int grant = events.FindIndex(e => e.Kind == "send" && e.To == s.Payer.Peer && Message(e)?.Op == HoldOp.Live);
        Assert.True(ack >= 0 && grant > ack);
    }

    [Fact]
    public void FullTermsTravelOnceAndAnUndisturbedOwnerDoesNotAnswerRenewals()
    {
        var s = new Setup(); s.O.DataSize = 1024;
        var t = s.Request(12, new byte[1024]);
        Assert.True(s.Kit.RunUntil(() => !t.Pending, 2));
        s.Kit.RunUntil(() => false, 3);
        var live = s.Kit.Trace.Where(e => e.Kind == "send" && e.To == s.Owner.Peer && Message(e)?.Op == HoldOp.Live).ToArray();
        Assert.Single(live);
        var term = Message(live[0]);
        Assert.Equal(1024, term.Payload.Length);
        Assert.Equal(1024, term.Data.Length);
        var answers = s.Kit.Trace.Where(e => e.Kind == "send" && e.From == s.Owner.Peer)
            .Select(Message).Where(f => f?.Op == HoldOp.Started || f?.Op == HoldOp.Seen);
        Assert.Equal(HoldOp.Started, Assert.Single(answers).Op);
        Assert.Equal(0, s.O.Restorations);
        Assert.Equal(1, s.Debits);
    }
}
