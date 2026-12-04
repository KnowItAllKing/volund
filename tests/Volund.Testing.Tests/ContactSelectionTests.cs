using System.Numerics;
using Volund.Testing;

namespace Volund.Tests;

public class ContactSelectionTests
{
    [Fact]
    public void FirstContactWinsWhenTwoNormalsHaveEqualHeight()
    {
        var kit = new BodyKit();
        var lease = kit.Claim(new Source("example", "contact"), (frame, _) =>
        {
            Assert.Equal(Vector3.UnitZ, frame.SteepestNormal);
            Assert.Equal(Vector3.One, frame.ContactPoint);
            return Vector3.Zero;
        }, null);
        Assert.True(lease.Activate());
        kit.AddContact(Vector3.One, Vector3.UnitZ);
        kit.AddContact(Vector3.Zero, Vector3.UnitX);
        Assert.True(kit.Tick(.02f));
        Assert.True(lease.IsActive);
    }
}
