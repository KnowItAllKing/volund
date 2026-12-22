using Volund.Net;

namespace Volund.Testing.Tests;

public class ProtectedKeysTests
{
    private enum Modifier { NoMap = 31, NoPortals, EventRate = 3, TeleportAll = 35, NonServerOption = 41 }

    private static readonly Source Source = new("test", "keys");
    private int parses;

    private string Read(string key)
    {
        parses++;
        return Enum.TryParse<Modifier>(key.Split(' ')[0].Length == 0 ? key : key.Split(' ')[0], true, out var modifier) &&
            modifier != Modifier.NonServerOption ? modifier.ToString() : null;
    }

    private ProtectedKeys Keys() => new(Read);

    [Theory]
    [InlineData("teleportall")]
    [InlineData("TeleportAll 1")]
    [InlineData("teleportallowance")]
    [InlineData("35")]
    [InlineData("35 1")]
    [InlineData("+35")]
    [InlineData(" teleportall")]
    [InlineData("\tteleportall")]
    [InlineData("noportals,eventrate")]
    public void AKeyTheGameReadsAsAProtectedModifierIsRefusedFromAClientAndAllowedFromTheServer(string key)
    {
        var keys = Keys();
        using var protection = keys.Protect(Source, "Teleport");
        Assert.False(keys.Allows(key, true));
        Assert.True(keys.Allows(key, false));
        protection.Dispose();
        Assert.True(keys.Allows(key, true));
    }

    [Theory]
    [InlineData("31")]
    [InlineData("nomap")]
    [InlineData(" nomap")]
    [InlineData("nomap,eventrate")]
    [InlineData("41")]
    [InlineData("nonserveroption")]
    [InlineData("mymod.teleportall")]
    [InlineData("36")]
    [InlineData("")]
    [InlineData(null)]
    public void AKeyReadAsAnotherModifierOrNoneIsJudgedByItsOwnText(string key)
    {
        var keys = Keys();
        using var protection = keys.Protect(Source, "teleportall");
        Assert.True(keys.Allows(key, true));
    }

    [Fact]
    public void AModsOwnKeyIsJudgedByItsText()
    {
        var keys = Keys();
        using var protection = keys.Protect(Source, "mymod.");
        Assert.False(keys.Allows("MyMod.stage 2", true));
        Assert.True(keys.Allows(" mymod.stage", true));
        Assert.True(keys.Allows("35", true));
        Assert.True(keys.Allows("mymod.stage 2", false));
    }

    [Fact]
    public void AKeyIsReadOnlyWhenAnIncomingChangeMeetsAProtection()
    {
        var keys = Keys();
        Assert.True(keys.Allows("35", true));
        var protection = keys.Protect(Source, "teleportall");
        Assert.True(keys.Allows("35", false));
        Assert.Equal(0, parses);
        Assert.False(keys.Allows("35", true));
        Assert.Equal(1, parses);
        protection.Dispose();
        Assert.True(keys.Allows("35", true));
        Assert.Equal(1, parses);
    }
}
