using Volund.Contracts;
using Volund.Control;

namespace Volund.Testing.Tests;

public class CreditArrivalTests
{
    private const string Summary = CreditSummary.Key;
    private const uint Hour = 3600;

    private static byte[] Written(double at)
    {
        var summary = new CreditSummary();
        summary.Add(17,ContributionKind.Hit,at,4);
        summary.Add(18,ContributionKind.StatusTick,at,2);
        summary.Effect(77,17,at);
        return summary.Encode(at);
    }

    private sealed class World
    {
        internal readonly NetKit Kit = new(3);
        internal readonly KitMachine Writer, Reader;
        internal readonly KitObject Body;
        internal readonly byte[] Bytes;
        internal double Arrived;

        internal World(uint written)
        {
            Kit.JumpWorldTime(200);
            Writer = Kit.Clients[0];
            Reader = Kit.Clients[1];
            Body = Kit.Spawn("victim",default,Writer);
            Assert.True(Kit.RunUntilServerHas(Body));
            Assert.True(Kit.RunUntil(() => Body.PositionSeenBy(Reader).HasValue,3));
            Kit.Load(Reader,Body);
            Bytes = Written(written == uint.MaxValue ? written : Math.Floor(Kit.WorldTime) + written);
            Kit.SetData(Body,Writer,Summary,Bytes);
            Assert.True(Kit.RunUntil(() => Body.DataSeenBy(Reader,Summary) != null && Body.DataSeenBy(Kit.Server,Summary) != null,3));
            Arrived = Kit.WorldTime;
        }
        internal void AdvanceTo(double sinceArrival)
        {
            Kit.JumpWorldTime(Arrived + sinceArrival - Kit.WorldTime);
            Kit.Step(.21f);
        }
        internal List<Contribution> Read(KitMachine machine)
        {
            var rows = new List<Contribution>();
            if (machine == Kit.Server) machine.ReadContributions(Body.Key,rows);
            else Body.Loaded(machine).Health.ReadContributions(rows);
            return rows;
        }
    }

    [Theory]
    [InlineData(Hour)]
    [InlineData(uint.MaxValue)]
    public void ACopyDatedAheadIsGoneSixtySecondsAfterItArrivesHoweverOftenItIsRead(uint written)
    {
        var w = new World(written);
        foreach (double later in new[] { 0, 10, 25, 40, 58 })
        {
            w.AdvanceTo(later);
            foreach (var machine in new[] { w.Reader, w.Kit.Server })
            {
                var rows = w.Read(machine);
                Assert.Equal(new[] { 17L, 18L },rows.Select(r => r.PlayerId));
                Assert.All(rows,r => Assert.InRange(r.LastAt,w.Arrived - 2,w.Arrived));
                Assert.Equal(w.Bytes,w.Body.DataSeenBy(machine,Summary));
            }
        }
        w.AdvanceTo(60.1);
        Assert.Empty(w.Read(w.Reader));
        Assert.Empty(w.Read(w.Kit.Server));
        Assert.Null(w.Body.DataSeenBy(w.Reader,Summary));
        Assert.Null(w.Body.DataSeenBy(w.Kit.Server,Summary));
    }

    [Theory]
    [InlineData(Hour)]
    [InlineData(uint.MaxValue)]
    public void ATakeoverKeepsTheArrivalAndTheNewOwnerDropsTheSummaryInTime(uint written)
    {
        var w = new World(written);
        w.AdvanceTo(30);
        w.Kit.Handoff(w.Body,w.Reader);
        w.Kit.Step();
        Assert.All(w.Read(w.Reader),r => Assert.InRange(r.LastAt,w.Arrived - 2,w.Arrived));
        w.AdvanceTo(50);
        Assert.NotNull(w.Body.DataSeenBy(w.Reader,Summary));
        w.AdvanceTo(60.1);
        w.Kit.Step(.21f);
        Assert.Null(w.Body.DataSeenBy(w.Reader,Summary));
        Assert.True(w.Kit.RunUntil(() => w.Body.DataSeenBy(w.Kit.Server,Summary) == null,3));
    }

    [Theory]
    [InlineData(Hour)]
    [InlineData(uint.MaxValue)]
    public void ATakeoverAfterTheLifetimeInheritsNothing(uint written)
    {
        var w = new World(written);
        w.AdvanceTo(60.1);
        w.Kit.Handoff(w.Body,w.Reader);
        w.Kit.Step();
        Assert.Empty(w.Read(w.Reader));
        var hp = w.Body.Loaded(w.Reader).Health;
        hp.Hit("Fall",200);
        Assert.All(hp.Kill.Contributions,r => Assert.False(r.SummaryOnly));
    }

    [Theory]
    [InlineData(Hour)]
    [InlineData(uint.MaxValue)]
    public void AKillInTheWindowReportsNoRowLaterThanTheArrival(uint written)
    {
        var w = new World(written);
        w.AdvanceTo(40);
        w.Kit.Handoff(w.Body,w.Reader);
        w.Kit.Step();
        var hp = w.Body.Loaded(w.Reader).Health;
        hp.Hit("Fall",200);
        var inherited = hp.Kill.Contributions.Where(r => r.SummaryOnly).ToArray();
        Assert.Equal(new[] { 17L, 18L },inherited.Select(r => r.PlayerId));
        Assert.All(inherited,r => Assert.InRange(r.LastAt,w.Arrived - 2,w.Arrived));
    }

    [Theory]
    [InlineData(Hour)]
    [InlineData(uint.MaxValue)]
    public void AMachineThatOwnedTheCreatureForAMomentStillLetsTheReceivedRowsEnd(uint written)
    {
        var w = new World(written);
        w.Kit.Handoff(w.Body,w.Reader);
        Assert.True(w.Kit.RunUntil(() => w.Body.OwnerSeenBy(w.Kit.Server) == w.Reader.Peer,3));
        Assert.Equal(2,w.Read(w.Reader).Count);
        w.Kit.Handoff(w.Body,w.Writer,w.Kit.Server);
        Assert.True(w.Kit.RunUntil(() => w.Body.OwnerSeenBy(w.Reader) == w.Writer.Peer,3));
        w.Kit.Link(w.Kit.Server,w.Reader).Hold();
        w.AdvanceTo(50);
        Assert.Equal(2,w.Read(w.Reader).Count);
        w.AdvanceTo(60.1);
        Assert.Empty(w.Read(w.Reader));
    }

    [Fact]
    public void AnHonestSummaryKeepsItsOwnAgeOnEveryMachine()
    {
        var w = new World(0);
        double written = BitConverter.ToUInt32(w.Bytes,0);
        w.AdvanceTo(40);
        foreach (var machine in new[] { w.Reader, w.Kit.Server })
            Assert.All(w.Read(machine),r => Assert.Equal(written,r.LastAt));
        w.Kit.Handoff(w.Body,w.Reader);
        w.Kit.Step();
        Assert.All(w.Read(w.Reader),r => Assert.Equal(written,r.LastAt));
    }

    private sealed class Pooled
    {
        internal ObjectKey Key;
        public override int GetHashCode() => Key.GetHashCode();
        public override bool Equals(object value) => value is Pooled other && other.Key == Key;
    }

    [Fact]
    public void TheEntryOfADestroyedObjectGoesAtTheNextSweep()
    {
        var received = new ReceivedSummaries<Pooled>();
        var gone = new Pooled { Key = new ObjectKey(1,1) };
        var kept = new Pooled { Key = new ObjectKey(1,2) };
        Assert.True(received.Track(gone,gone.Key,Written(100),100));
        Assert.True(received.Track(kept,kept.Key,Written(100),100));
        var expired = new List<Pooled>();
        gone.Key = default;
        received.Sweep(101,o => o.Key,expired.Add);
        Assert.Empty(expired);
        kept.Key = default;
        received.Sweep(102,o => o.Key,expired.Add);
        Assert.False(received.Any);
        Assert.Empty(expired);
    }

    [Fact]
    public void AnObjectReusedUnderANewKeyDoesNotTakeTheOldArrival()
    {
        var received = new ReceivedSummaries<Pooled>();
        var subject = new Pooled { Key = new ObjectKey(1,1) };
        Assert.True(received.Track(subject,subject.Key,Written(500),100));
        var rows = new List<Contribution>();
        received.Read(subject,subject.Key,Written(500),130).Read(rows);
        Assert.All(rows,r => Assert.Equal(100,r.LastAt));
        subject.Key = new ObjectKey(1,9);
        rows.Clear();
        received.Read(subject,subject.Key,Written(130),130).Read(rows);
        Assert.All(rows,r => Assert.Equal(130,r.LastAt));
    }

    [Fact]
    public void ASweepExpiresACurrentObjectOnceAtItsTime()
    {
        var received = new ReceivedSummaries<Pooled>();
        var subject = new Pooled { Key = new ObjectKey(1,1) };
        Assert.True(received.Track(subject,subject.Key,Written(500),100));
        var expired = new List<Pooled>();
        received.Sweep(159.9,o => o.Key,expired.Add);
        Assert.Empty(expired);
        received.Sweep(160,o => o.Key,expired.Add);
        received.Sweep(161,o => o.Key,expired.Add);
        Assert.Same(subject,Assert.Single(expired));
    }
}
