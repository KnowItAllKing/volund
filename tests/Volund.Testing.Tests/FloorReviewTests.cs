using Volund.Control;

namespace Volund.Testing.Tests;

public class FloorReviewTests
{
    [Fact]
    public void RegisteringAFloorAfterFirstContactProtectsTheBossInsideACallback()
    {
        var guard = new CallbackGuard(_ => {});
        object boss = new();
        var floors = new HealthFloors(guard,_ => {});
        using var other = floors.Add(new Source("other","floor"),_ => false,3);
        Assert.Equal(0,floors.Minimum(boss,_=>true));
        using var selected = floors.Add(new Source("boss","floor"),s => s == boss,50);
        float nested = -1;
        var callback = new ConsumerAction<int>(_ => nested = floors.Minimum(boss,_ => true));
        callback.Notify(guard,0,out var error);
        Assert.Null(error);
        Assert.Equal(50,nested);
    }

    [Fact]
    public void AlreadyLoadedUnselectedCreaturesStayUnprotectedOnTheirFirstNestedHit()
    {
        var guard = new CallbackGuard(_ => {});
        var floors = new HealthFloors(guard,_ => {});
        object boss = new(), wolf = new(), newborn = new();
        floors.Observe(boss,_ => true);
        floors.Observe(wolf,_ => true);
        using var floor = floors.Add(new Source("keep","boss"),s => s == boss,50);
        var results = new List<float>();
        new ConsumerAction<int>(_ =>
        {
            floors.Observe(newborn,_ => true);
            foreach (var c in new[] {boss,wolf,newborn}) results.Add(floors.Minimum(c,_ => true));
        }).Notify(guard,0,out var error);
        Assert.Null(error);
        Assert.Equal(new float[] {50,0,50},results);
        Assert.Equal(0,floors.Minimum(newborn,_ => true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PredicateFailureProtectsAndRetriesOnlyThreeTimes(bool transient)
    {
        var warnings = new List<string>();
        var floors = new HealthFloors(new CallbackGuard(warnings.Add),warnings.Add);
        object subject = new();
        int calls = 0;
        using var floor = floors.Add(new Source("keep","boss"),_ =>
        {
            if (++calls == 1 || !transient) throw new InvalidOperationException("read failed");
            return false;
        },50);
        Assert.Equal(50,floors.Minimum(subject,_=>true));
        for (int i=0; i<8; i++) Assert.Equal(transient ? 0 : 50,floors.Minimum(subject,_=>true));
        Assert.Equal(transient ? 2 : 3,calls);
        Assert.Single(warnings);
    }

    [Fact]
    public void RemovingAnotherFloorRefreshesTheSurvivorsBeforeTheNextNestedHit()
    {
        var guard = new CallbackGuard(_ => {});
        var floors = new HealthFloors(guard,_ => {});
        object subject = new();
        floors.Observe(subject,_ => true);
        bool selected = false;
        using var first = floors.Add(new Source("fixture","first"),_ => selected,25);
        var other = floors.Add(new Source("fixture","other"),_ => false,5);
        selected = true;
        other.Dispose();
        float minimum = 0;
        new ConsumerAction<int>(_ => minimum = floors.Minimum(subject,_ => true)).Notify(guard,0,out var error);
        Assert.Null(error);
        Assert.Equal(25,minimum);
    }

    [Fact]
    public void AFailedSelectionRetriesOnUpdateAndNeverInsideAnUnrelatedCallback()
    {
        var guard = new CallbackGuard(_ => {});
        var warnings = new List<string>();
        var floors = new HealthFloors(guard,warnings.Add);
        object subject = new();
        floors.Observe(subject,_ => true);
        int calls = 0;
        using var floor = floors.Add(new Source("fixture","floor"),_ =>
        {
            if (++calls == 1) throw new InvalidOperationException();
            return false;
        },50);
        var nested = new List<float>();
        var callback = new ConsumerAction<int>(_ =>
        {
            floors.RetryPending();
            nested.Add(floors.Minimum(subject,_ => true));
        });
        callback.Notify(guard,0,out var error);
        Assert.Null(error);
        Assert.Equal(1,calls);
        floors.RetryPending();
        Assert.Equal(2,calls);
        callback.Notify(guard,0,out error);
        Assert.Null(error);
        Assert.Equal(new float[] {50,0},nested);
        Assert.Single(warnings);
    }

    [Fact]
    public void DeferredRegistrationSelectsCreaturesLoadedBeforeActivationAndDuringItsPredicate()
    {
        var guard = new CallbackGuard(_ => {});
        var floors = new HealthFloors(guard,_ => {});
        var loaded = new List<object>();
        object late = new(), newborn = new();
        new ConsumerAction<int>(_ =>
        {
            floors.Add(new Source("fixture","first"),s =>
            {
                if (s == late && floors.Tracking) floors.Observe(newborn,_ => true);
                return false;
            },25,activeFloors =>
            {
                foreach (var c in loaded) activeFloors.Remember(c,_ => true);
                return true;
            });
            loaded.Add(late);
        }).Notify(guard,0,out var error);
        Assert.Null(error);
        var results = new List<float>();
        new ConsumerAction<int>(_ =>
        {
            foreach (var c in new[] {late,newborn}) results.Add(floors.Minimum(c,_ => true));
        }).Notify(guard,0,out error);
        Assert.Null(error);
        Assert.Equal(new float[] {0,0},results);
    }

    [Theory]
    [InlineData(0f)][InlineData(-1f)][InlineData(float.NaN)][InlineData(float.PositiveInfinity)]
    public void MinimumMustBePositiveAndFinite(float minimum)
    {
        var floors=new HealthFloors(new CallbackGuard(_=>{}),_=>{});
        Assert.Throws<ArgumentOutOfRangeException>(()=>floors.Add(new Source("fixture","floor"),_=>true,minimum));
    }

    [Fact]
    public void ShutdownStopsPredicateEvaluationAndDisposalTakesEffectDuringSelection()
    {
        var guard=new CallbackGuard(_=>{});
        var floors=new HealthFloors(guard,_=>{});
        int calls=0;
        using var first=floors.Add(new Source("fixture","first",1),_=>true,30);
        using var second=floors.Add(new Source("fixture","second"),_=>{ calls++; first.Dispose(); return false; },10);
        Assert.Equal(0,floors.Minimum(new object(),_=>true));
        int before=calls;
        guard.RequestShutdown(()=>{});
        Assert.Equal(0,floors.Minimum(new object(),_=>true));
        Assert.Equal(before,calls);
    }

    [Fact]
    public void FallIsLimitedBeforeShieldsReduceTheRemainingDamage()
    {
        var kit=new HealthKit();
        using var floor=kit.Floor(new Source("fixture","floor"),_=>true,50);
        Assert.Equal(25,kit.Hit("Fall",100,retained:.5f));
        Assert.Equal(75,kit.Health);
    }
}
