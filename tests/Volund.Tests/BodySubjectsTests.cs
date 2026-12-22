using System.Numerics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Volund.Bodies;
using Volund.Control;

namespace Volund.Tests;

public class BodySubjectsTests
{
    private static readonly Source First = new("example.body", "first"), Second = new("example.body", "second");
    private static readonly Source Higher = new("example.body", "higher", 1), Gatekeeper = new("example.body", "gatekeeper");

    private sealed class StubAdapter : IBodyAdapter
    {
        internal readonly List<string> Calls = new();
        internal MotionEnd? Lost;
        public MotionEnd? Authority { get { Calls.Add("authority"); return Lost; } }
        public BodyFrame Measure() { Calls.Add("measure"); return default; }
        public void Write(Vector3 velocity) => Calls.Add("write");
        public void End(bool successor) => Calls.Add(successor ? "hand over" : "end");
        internal List<string> Take()
        {
            var calls = Calls.Where(c => c != "authority").ToList();
            Calls.Clear();
            return calls;
        }
    }

    private readonly CallbackGuard _guard = new(_ => { });
    private readonly BodySubjects _subjects;
    private readonly object _body = new(), _view = new(), _record = new();

    public BodySubjectsTests() => _subjects = new BodySubjects(_guard, _ => { });

    private BodySubject Loaded => _subjects.For(_body, _view, _record);

    private BodyLease Claim(Source source, StubAdapter adapter = null, Action<MotionEnd> ended = null) =>
        Loaded.Claim(adapter ?? new StubAdapter(), source, (_, _) => Vector3.UnitX, ended);

    [Fact]
    public void AGateStaysWhenTheLastLeaseEnds()
    {
        var lease = Claim(First);
        var asked = new List<BodySubject>();
        var gate = lease.Subject.Gate(Gatekeeper, new[] { Higher }, body => { asked.Add(body); return "mine"; });
        Assert.Null(Claim(Higher));
        lease.Dispose();
        Assert.Null(Claim(Higher));
        Assert.Equal(new[] { lease.Subject, lease.Subject }, asked);

        var again = Claim(First);
        Assert.NotNull(again);
        Assert.Same(lease.Subject, again.Subject);
        again.Dispose();
        gate.Dispose();
        Assert.NotNull(Claim(Higher));
        Assert.Equal(2, asked.Count);
    }

    [Fact]
    public void ABodyThatChangedBetweenTwoLeasesIsClaimedThroughItsNewAdapter()
    {
        var before = new StubAdapter();
        var lease = Claim(First, before);
        Assert.True(lease.Activate());
        Assert.True(Loaded.FixedStep(.02f));
        lease.Dispose();
        Assert.Equal(new[] { "measure", "write", "end" }, before.Take());
        before.Lost = MotionEnd.Blocked;

        var after = new StubAdapter();
        var next = Claim(First, after);
        Assert.NotNull(next);
        Assert.True(next.Activate());
        Assert.True(Loaded.FixedStep(.02f));
        Assert.True(Loaded.IsClaimedBy(First));
        next.Dispose();
        Assert.Equal(new[] { "measure", "write", "end" }, after.Take());
        Assert.Empty(before.Calls);
        Assert.Null(Loaded.Adapter);
    }

    [Fact]
    public void AClaimOnAHeldBodyKeepsTheAdapterOfTheLease()
    {
        StubAdapter held = new(), late = new();
        var lease = Claim(First, held);
        Assert.Null(Claim(Second, late));
        var successor = Claim(Higher, late);
        Assert.NotNull(successor);
        Assert.False(lease.IsActive);
        Assert.True(successor.Activate());
        Assert.True(Loaded.FixedStep(.02f));
        successor.Dispose();
        Assert.Equal(new[] { "hand over", "measure", "write", "end" }, held.Take());
        Assert.Empty(late.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mine")]
    public void AHolderReleasedWhileAClaimIsCheckedLeavesItsAdapterToTheClaim(string refusal)
    {
        var held = new StubAdapter();
        var lease = Claim(First, held);
        lease.Subject.Gate(Gatekeeper, new[] { Higher }, _ => { lease.Dispose(); return refusal; });
        var next = Claim(Higher, held);
        Assert.False(lease.IsActive);
        Assert.Equal(refusal == null, next != null);
        Assert.Equal(refusal == null ? held : null, Loaded.Adapter);
        Assert.Equal(new[] { "end" }, held.Take());
        if (next == null) return;
        Assert.True(next.Activate());
        Assert.True(Loaded.FixedStep(.02f));
        Assert.Equal(new[] { "measure", "write" }, held.Take());
    }

    [Fact]
    public void ARefusedClaimLeavesNoAdapterBehind()
    {
        var adapter = new StubAdapter { Lost = MotionEnd.Blocked };
        Assert.Null(Claim(First, adapter));
        Assert.Null(Loaded.Adapter);
        Assert.Empty(adapter.Take());
    }

    [Fact]
    public void AClaimFromInsideAGateIsRefusedAndChangesNothing()
    {
        StubAdapter outer = new(), inner = new();
        BodyLease nested = null;
        Loaded.Gate(Gatekeeper, null, _ => { nested = Claim(Second, inner); return null; });
        var lease = Claim(First, outer);
        Assert.Null(nested);
        Assert.NotNull(lease);
        Assert.Same(outer, Loaded.Adapter);
        Assert.Empty(inner.Calls);
    }

    [Fact]
    public void OneSubjectStandsForOneLoadedBody()
    {
        var known = Loaded;
        Assert.Same(known, Loaded);
        Assert.NotSame(known, _subjects.For(new object(), _view, _record));
        var replacedView = _subjects.For(_body, new object(), _record);
        Assert.NotSame(known, replacedView);
        Assert.NotSame(replacedView, Loaded);
        known = Loaded;
        var replacedRecord = _subjects.For(_body, _view, new object());
        Assert.NotSame(known, replacedRecord);
        Assert.NotSame(replacedRecord, Loaded);
    }

    [Theory]
    [InlineData(MotionEnd.Faulted)]
    [InlineData(MotionEnd.WorldLeft)]
    public void AClosedSubjectIsNeverHandedOutAgain(MotionEnd reason)
    {
        MotionEnd? why = null;
        var lease = Claim(First, ended: r => why = r);
        var closed = lease.Subject;
        closed.Gate(Gatekeeper, null, _ => "mine");
        closed.Close(reason);
        Assert.Equal(reason, why);
        Assert.NotSame(closed, Loaded);
        Assert.NotNull(Claim(Second));
        Assert.Null(closed.Claim(new StubAdapter(), Second, (_, _) => Vector3.Zero, null));
    }

    [Fact]
    public void AStoppedServiceForgetsEveryBody()
    {
        var known = Loaded;
        known.Gate(Gatekeeper, null, _ => "mine");
        _subjects.Forget();
        Assert.NotSame(known, Loaded);
        Assert.NotNull(Claim(First));
    }

    [Fact]
    public void AnUnloadedBodyIsNotKept()
    {
        var body = Forgotten();
        for (int i = 0; i < 10 && body.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(body.IsAlive);
    }

    private sealed class BodyAdapter(object body) : IBodyAdapter
    {
        public MotionEnd? Authority => body == null ? MotionEnd.OwnershipLost : null;
        public BodyFrame Measure() => default;
        public void Write(Vector3 velocity) { }
        public void End(bool successor) { }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private WeakReference Forgotten()
    {
        var body = new object();
        var subject = _subjects.For(body, _view, _record);
        subject.Gate(Gatekeeper, new[] { Second }, _ => "mine");
        Assert.NotNull(subject.Claim(new BodyAdapter(body), First, (_, _) => Vector3.Zero, null));
        return new WeakReference(body);
    }

    [Theory]
    [InlineData("Volund.Game.CreatureBodies", "Creature", "Shutdown")]
    [InlineData("Volund.Game.LooseBodies", "Loose", "Stop")]
    public void OnlyAClaimAsksForTheSubjectOfALoadedBody(string service, string adapter, string stop)
    {
        using var dll = CallbackDisciplineTests.Volund();
        var type = dll.GetType(service);
        List<string> Users(Func<MethodReference, bool> called) => type.NestedTypes.Append(type).SelectMany(t => t.Methods).Where(m => m.HasBody &&
            m.Body.Instructions.Any(i => i.Operand is MethodReference r && called(r))).Select(m => m.Name).ToList();
        Assert.Empty(Users(m => m.Name == ".ctor" && m.DeclaringType.Name == "BodySubject"));
        Assert.Equal("get_LoadedSubject", Assert.Single(Users(m => m.Name == "For" && m.DeclaringType.Name == "BodySubjects")));
        Assert.Equal("Claim", Assert.Single(Users(m => m.Name == "get_LoadedSubject" && m.DeclaringType.Name == adapter)));
        Assert.Equal(stop, Assert.Single(Users(m => m.Name == "Forget" && m.DeclaringType.Name == "BodySubjects")));
        var made = dll.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody && m.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Newobj && i.Operand is MethodReference { DeclaringType.Name: "BodySubject" }));
        Assert.Equal("BodySubjects", Assert.Single(made).DeclaringType.Name);
    }
}
