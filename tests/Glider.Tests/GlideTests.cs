using System.Numerics;
using GliderExample;
using Volund;
using Volund.Testing;
using C = Volund.Contracts;

namespace GliderTests;

public class GlideTests
{
    private readonly MotionKit kit = new(player: new KitBody { Position = new(0, 10, 0) });
    private readonly Glide glide = new() { MaxDescent = 3 };
    private readonly Source canopy = new("example.glider", "canopy");
    private readonly Source rescue = new("example.rescue", "line", 1);
    private readonly List<MotionEnd> ends = new();

    private C.StartResult<KitLease> Deploy() => kit.Start(canopy, glide.Step, ends.Add, glide.TryPay);

    [Fact]
    public void SteersAndCapsDescentUntilLanding()
    {
        kit.Player.Velocity = new(0, -20, 0);
        kit.Player.Input = Vector3.UnitX;
        glide.Refill(1);
        var result = Deploy();
        Assert.Equal(C.StartState.Started, result.State);
        var lease = result.Lease;
        kit.Step();
        Assert.Equal(new Vector3(kit.Player.RunSpeed, -3, 0), kit.Player.Velocity);
        Assert.True(kit.RunUntil(() => !lease.IsActive, 5));
        Assert.Equal(MotionEnd.Released, Assert.Single(ends));
    }

    [Fact]
    public void EmptyCanopyCannotDisplaceLowerRankedHolder()
    {
        glide.Refill(1);
        var result = Deploy();
        Assert.Equal(C.StartState.Started, result.State);
        var lease = result.Lease;
        lease.Dispose();
        var previous = kit.Start(new("lower", "line", -1), glide.Step, null).Lease;
        Assert.Equal(C.Refusal.PaymentRefused, Deploy().Reason);
        Assert.True(previous.IsActive);
        Assert.Equal(0, glide.Charges);
        Assert.Single(ends);
    }

    [Fact]
    public void HigherRankTakesOverAndRefusesAnotherPaidAttempt()
    {
        glide.Refill(2);
        Assert.Equal(C.StartState.Started, Deploy().State);
        Assert.Equal(C.StartState.Started, kit.Start(rescue, glide.Step, null).State);
        Assert.Equal(C.Refusal.Outranked, Deploy().Reason);
        Assert.Equal(1, glide.Charges);
        Assert.Equal(MotionEnd.Preempted, Assert.Single(ends));
    }

    [Fact]
    public void GateEndsFlightAndVetoesPayment()
    {
        glide.Refill(2);
        var result = Deploy();
        Assert.Equal(C.StartState.Started, result.State);
        var lease = result.Lease;
        using var gate = kit.AddGate(rescue, _ => "tethered", canopy);
        kit.Step();
        Assert.Equal(MotionEnd.Blocked, Assert.Single(ends));
        Assert.Equal("tethered", lease.EndDetail);
        Assert.Equal(C.Refusal.ClaimGate, Deploy().Reason);
        Assert.Equal(1, glide.Charges);
    }

    [Theory]
    [InlineData(true, MotionEnd.Blocked)]
    [InlineData(false, MotionEnd.Released)]
    public void DeathOrWaterEndsFlight(bool dead, MotionEnd expected)
    {
        glide.Refill(1);
        Assert.Equal(C.StartState.Started, Deploy().State);
        if (dead) kit.Block("dead");
        else kit.World.WaterLevel = 15;
        kit.Step();
        Assert.Equal(expected, Assert.Single(ends));
    }

    [Fact]
    public void PaidLeaseCanEndDuringAdmission()
    {
        var result = kit.Start(canopy, glide.Step, ends.Add, () => { kit.Shutdown(); return true; });
        Assert.Equal(C.StartState.EndedImmediately, result.State);
        Assert.False(result.Lease.IsActive);
        Assert.Single(ends);
        Assert.Equal(C.Refusal.Shutdown, Deploy().Reason);
    }

    [Fact]
    public void RefusesNonOwnerBeforePayment()
    {
        kit.Player.Owned = false;
        glide.Refill(1);
        Assert.Equal(C.Refusal.NotOwner, Deploy().Reason);
        Assert.Equal(1, glide.Charges);
    }

    [Fact]
    public void WadingEndsFlightAboveSwimDepth()
    {
        glide.Refill(1);
        Assert.Equal(C.StartState.Started, Deploy().State);
        kit.World.WaterLevel = kit.Player.Position.Y + 0.1f;
        kit.Step();
        Assert.Equal(MotionEnd.Released, Assert.Single(ends));
    }
}
