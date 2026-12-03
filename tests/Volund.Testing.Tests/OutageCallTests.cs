using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

public class OutageCallTests
{
    private static readonly Source Tag = new("example", "calls");

    private sealed class Rules : BodyHoldRules
    {
        public override string ServerAdmit(HoldRequest request) => null;
        public override HoldPrepare OwnerPrepare(HoldRequest request, object body) => HoldPrepare.Ready(new byte[1]);
        public override bool OwnerRestore(HoldSnapshot snapshot, object body) => true;
        public override Vector3 Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) => Vector3.Zero;
    }

    [Fact]
    public void HoldRegistrationIsUnavailableDuringAnOutage()
    {
        var machine = new NetKit(0).Server;
        machine.StopHolds();
        Assert.ThrowsAny<InvalidOperationException>(() => machine.Holds.Register(Tag, new Rules()));
    }

    [Fact]
    public void RequestHandlerRegistrationIsUnavailableDuringAnOutage()
    {
        var machine = new NetKit(0).Server;
        machine.StopRequests();
        Assert.ThrowsAny<InvalidOperationException>(() => machine.Requests.Handle(Tag, _ => OwnerVerdict.Admit()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequestDuringAnOutageReceivesAnUnavailableAnswer(bool restartBeforeDelivery)
    {
        var world = new NetKit(0);
        var machine = world.Server;
        machine.StopRequests();
        var answers = new List<OwnerAnswer>();
        var ticket = machine.Requests.Send(Tag, new ObjectKey(1, 1), new byte[1], 2, answers.Add);
        Assert.Empty(answers);
        if (restartBeforeDelivery) machine.StartRequests();
        world.Step();
        Assert.False(ticket.Pending);
        Assert.Equal(OwnerAnswerKind.Unavailable, Assert.Single(answers).Kind);
    }
}
