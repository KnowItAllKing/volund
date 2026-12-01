using System.Numerics;
using C = Volund.Contracts;

namespace Volund.Testing.Tests;

public class PortableFrameTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void OptionalWaterQueryDoesNotPreventMotion(bool available, bool expectedWet)
    {
        var kit = new MotionKit();
        kit.World.WaterContactAvailable = available;
        kit.World.WaterLevel = 0.1f;
        bool? known = null, wet = null;
        C.Command Step(in C.Frame frame)
        {
            known = frame.WaterContactKnown;
            wet = frame.InWater;
            return C.Command.Finish();
        }
        var result = kit.Start(new Source("test", "water"), Step, null);
        Assert.Equal(C.StartState.Started, result.State);
        kit.Step();
        Assert.Equal(available, known);
        Assert.Equal(expectedWet, wet);
        Assert.Equal(MotionEnd.Released, result.Lease.EndReason);
    }

    [Fact]
    public void PreparationFaultPrecedesPaymentAndDisablesFurtherClaims()
    {
        var kit = new MotionKit();
        static C.Command Step(in C.Frame f) => C.Command.Finish();
        var holder = kit.Start(new Source("test", "first"), Step, null).Lease;
        kit.World.FailMotionPreparation = true;
        int payments = 0, ends = 0;
        var higher = new Source("test", "higher", 1);
        var result = kit.Start(higher, Step, _ => ends++, () => { payments++; return true; });
        Assert.Equal(C.Refusal.ServiceUnusable, result.Reason);
        Assert.Null(result.Lease);
        Assert.Equal(0, payments);
        Assert.Equal(0, ends);
        Assert.Equal(MotionEnd.Faulted, holder.EndReason);
        kit.World.FailMotionPreparation = false;
        Assert.Equal(C.Refusal.ServiceUnusable, kit.Start(higher, Step, null).Reason);
    }

    [Fact]
    public void NestedRefusalCannotSupplyTheOuterPaymentDetail()
    {
        var kit = new MotionKit();
        var source = new Source("mod", "drive");
        static C.Command Step(in C.Frame frame) => C.Command.Finish();
        C.StartResult<KitLease> nested = default;
        var result = kit.Start(source, Step, null, () =>
        {
            nested = kit.Start(source, Step, null);
            return false;
        });
        Assert.Equal(C.Refusal.InCallback, nested.Reason);
        Assert.NotNull(nested.Detail);
        Assert.Equal(C.Refusal.PaymentRefused, result.Reason);
        Assert.Null(result.Detail);
    }

    [Fact]
    public void DriveReportsTheFollowingContactAndRankedWind()
    {
        var kit = new MotionKit();
        kit.Player.Position = new Vector3(0, 0.05f, 0);
        var breeze = new Source("weather", "breeze", 5);
        using var wind = kit.AddWind(breeze, _ => Vector3.UnitX, default);
        C.Contact[] contacts = null;
        C.WindContribution[] contributions = null;
        bool fresh = false;
        var velocity = new Vector3(0, -10, 0);
        C.Command Step(in C.Frame frame)
        {
            if (!frame.HasPreviousCommand)
                return C.Command.Drive(velocity, C.BodyMode.ControllerGravity, 0, C.FallMode.Vanilla, C.MotionPose.Airborne);

            fresh = frame.PreviousCommandFresh && frame.PreviousCommand == velocity;
            contacts = frame.Contacts.ToArray();
            contributions = frame.WindSources.ToArray();
            return C.Command.Finish();
        }
        var start = kit.Start(new Source("mod", "drive"), Step, null);
        kit.Step(2);
        Assert.Equal(MotionEnd.Released, start.Lease.EndReason);
        Assert.True(fresh);
        var ground = Assert.Single(contacts);
        Assert.True(ground.Ground);
        Assert.Equal(Vector3.UnitY, ground.Normal);
        var push = Assert.Single(contributions);
        Assert.Equal((breeze.PluginGuid, breeze.Name, breeze.Priority, Vector3.UnitX),
            (push.PluginGuid, push.Name, push.Priority, push.Acceleration));
    }
}
