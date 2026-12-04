using System.Numerics;
using Volund.Bodies;
using Volund.Testing;

namespace Volund.Tests;

// What a kit body's frame reports: contacts as a creature's collision does, and the centre as the body moves.
public class BodyKitFrameTests
{
    private static readonly Source Lease = new("example.frames", "lease");

    [Fact]
    public void ACreatureFrameReportsContactsUntilTheStepEndsAndKeepsTheSteepest()
    {
        var kit = new BodyKit();
        var frames = new List<BodyFrame>();
        Assert.True(kit.Claim(Lease, (f, dt) => { frames.Add(f); return Vector3.Zero; }, null).Activate());
        kit.AddContact(new Vector3(1, 0, 0), Vector3.Normalize(new Vector3(0, 1, 1)));
        kit.AddContact(new Vector3(2, 0, 0), Vector3.UnitX);
        kit.AddContact(new Vector3(3, 0, 0), Vector3.UnitY);
        kit.Tick(.02f);
        kit.Tick(.02f);
        Assert.Equal(2, frames.Count);
        Assert.Equal(3, frames[0].ContactCount);
        Assert.Equal(new Vector3(2, 0, 0), frames[0].ContactPoint);
        Assert.Equal(Vector3.UnitX, frames[0].SteepestNormal);
        Assert.Equal(0, frames[1].ContactCount);
    }

    [Fact]
    public void AnItemFrameNeverReportsContacts()
    {
        var kit = BodyKit.Loose(new BodyPathKit());
        var frames = new List<BodyFrame>();
        Assert.True(kit.Claim(Lease, (f, dt) => { frames.Add(f); return Vector3.Zero; }, null).Activate());
        kit.AddContact(Vector3.Zero, Vector3.UnitX);
        kit.Tick(.02f);
        Assert.Single(frames);
        Assert.Equal(0, frames[0].ContactCount);
    }

    [Fact]
    public void IntegrateMovesTheCentreByTheWrittenVelocityWithoutGravity()
    {
        var kit = new BodyKit { Center = new Vector3(0, 5, 0) };
        var frames = new List<BodyFrame>();
        Assert.True(kit.Claim(Lease, (f, dt) => { frames.Add(f); return new Vector3(2, 0, 0); }, null).Activate());
        kit.Tick(.02f);
        Assert.Equal(new Vector3(0, 5, 0), kit.Center);
        kit.Integrate = true;
        for (int i = 0; i < 50; i++) kit.Tick(.02f);
        Assert.Equal(2f, kit.Center.X, 3);
        Assert.Equal(5f, kit.Center.Y, 5);
        Assert.Equal(kit.Center.X - .04f, frames[^1].Center.X, 3);
    }

    [Fact]
    public void ANetKitBodyFrameFollowsTheObjectAsTheHoldDrivesIt()
    {
        var kit = new NetKit(1);
        var client = kit.Clients[0];
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 1 && client.Ready.Count > 0, 4));
        var body = kit.Spawn("body", new Vector3(10, 0, 0), client);
        Assert.True(kit.RunUntilServerHas(body));
        var frames = new List<BodyFrame>();
        var lease = body.Loaded(client).Motion.Claim(Lease, (f, dt) => { frames.Add(f); return new Vector3(1, 0, 0); }, null);
        Assert.True(lease.Activate());
        Assert.True(kit.RunUntil(() => frames.Count >= 51, 2));
        Assert.Equal(10f, frames[0].Center.X, 3);
        Assert.Equal(11f, frames[50].Center.X, 2);
        lease.Dispose();
    }
}
