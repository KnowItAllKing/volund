using Volund.Control;

namespace Volund.Tests;

public class RepeatedWarningsTests
{
    private readonly List<string> _log = new();
    private readonly RepeatedWarnings _warnings;
    private double _now;

    public RepeatedWarningsTests() => _warnings = new RepeatedWarnings(_log.Add, () => _now);

    private void At(double now, string place, string what)
    {
        _now = now;
        _warnings.Add(place, what);
    }

    private void Due(double now)
    {
        _now = now;
        _warnings.WriteDue();
    }

    [Fact]
    public void RepeatsAreCountedAndWrittenAtMostOnceAMinute()
    {
        At(100, "Inventory.Changed", "Exception: first");
        Assert.Equal("Volund: Inventory.Changed threw Exception: first. Only that call failed; the service stays on.", Assert.Single(_log));
        for (int i = 1; i <= 5; i++) At(100 + i, "Inventory.Changed", "Exception: repeat " + i);
        Due(100 + RepeatedWarnings.Seconds - 0.1);
        Assert.Single(_log);
        Due(100 + RepeatedWarnings.Seconds);
        Assert.Equal("Volund: Inventory.Changed threw 5 more times, the last time Exception: repeat 5. Only those calls failed; the service stays on.", _log[1]);
        Due(300);
        Assert.Equal(2, _log.Count);
    }

    [Fact]
    public void ARepeatAfterAQuietMinuteIsWrittenAtOnceAndStartsTheNextMinute()
    {
        At(0, "Character.Heal", "A: 1");
        At(500, "Character.Heal", "A: 2");
        Assert.Equal(2, _log.Count);
        Assert.Contains("threw 1 more time, the last time A: 2.", _log[1]);
        At(501, "Character.Heal", "A: 3");
        At(559, "Character.Heal", "A: 4");
        Assert.Equal(2, _log.Count);
        At(560, "Character.Heal", "A: 5");
        Assert.Equal(3, _log.Count);
        Assert.Contains("threw 3 more times, the last time A: 5.", _log[2]);
    }

    [Fact]
    public void EachPlaceHasItsOwnWarningAndCount()
    {
        At(0, "one", "A: 1");
        At(30, "two", "B: 1");
        At(31, "one", "A: 2");
        At(32, "two", "B: 2");
        Assert.Equal(2, _log.Count);
        Due(60);
        Assert.Contains("one threw 1 more time", _log[2]);
        Assert.Equal(3, _log.Count);
        Due(90);
        Assert.Contains("two threw 1 more time", _log[3]);
        Assert.Equal(4, _log.Count);
    }

    [Fact]
    public void NothingIsAllocatedWhenNothingThrows()
    {
        At(0, "one", "A: 1");
        Action call = () => { };
        void Quiet()
        {
            for (int i = 0; i < 100; i++)
            {
                GameCalls.Try(ServiceNames.Health, "one", call);
                _warnings.WriteDue();
            }
        }
        Quiet();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Quiet();
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }
}
