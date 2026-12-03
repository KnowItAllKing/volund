using System.Numerics;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Control;
using Volund.Net;
using Volund.Testing;

namespace Volund.Tests;

// Hold renewal delivery must stop immediately once the hold world is unavailable (an outage or fault before Update closes it).
public partial class BodyHoldTests
{
    private sealed class ToggleHoldWorld : IHoldWorld
    {
        private readonly IHoldWorld inner;
        public bool IsAvailable = true;
        public int WorldUidReads, OwnerReads, Writes;
        public ToggleHoldWorld(IHoldWorld inner) => this.inner = inner;
        public bool Available => IsAvailable && inner.Available;
        public double Now => inner.Now;
        public long WorldUid { get { WorldUidReads++; return inner.WorldUid; } }
        public double WorldTime => inner.WorldTime;
        public Guid NewId() => inner.NewId();
        public long Owner(ObjectKey key) { OwnerReads++; return inner.Owner(key); }
        public object Loaded(ObjectKey key) => inner.Loaded(key);
        public PeerIdentity Identity(long peer) => inner.Identity(peer);
        public void Warn(string text) => inner.Warn(text);
        public BodyLease Claim(object body, Source source, Func<BodyFrame, float, Vector3> step) => inner.Claim(body, source, step);
        public byte[] Read(ObjectKey key, string name) => inner.Read(key, name);
        public void Write(object body, string name, byte[] bytes) { Writes++; inner.Write(body, name, bytes); }
        public void Remove(ObjectKey target, Guid id, bool publish, bool confirmAbsence = false) => inner.Remove(target, id, publish, confirmAbsence);
        public void Paid(Guid id) => inner.Paid(id);
        public void Observed(Guid id, double deadline) => inner.Observed(id, deadline);
    }

    [Fact]
    public void RenewalDeliveryIgnoresFramesOnceHoldWorldIsUnavailable()
    {
        var kit = new NetKit(2);
        var owner = kit.Clients[0];
        var payer = kit.Clients[1];
        Assert.True(kit.RunUntil(() => kit.Server.Ready.Count == 2 && owner.Ready.Count > 0 && payer.Ready.Count > 0, 2));
        var body = kit.Spawn("body", Vector3.Zero, owner);
        Assert.True(kit.RunUntilServerHas(body));

        var serverScope = kit.Server.Holds.Register(Source, new Rules());
        var payerScope = payer.Holds.Register(Source, new Rules());

        // Replace owner's HoldService with one backed by ToggleHoldWorld so we can drop World.Available without disconnecting PeerProtocol.
        var baseWorld = owner.Holds.Service.World;
        var guard = owner.Holds.Service.Guard;
        owner.StopHolds();
        var toggle = new ToggleHoldWorld(baseWorld);
        var ownerService = new HoldService(toggle, owner.Protocol, guard);
        var ownerRules = new Rules();
        var ownerScope = ownerService.Register(Source, ownerRules);

        var outcomes = new List<HoldOutcomeKind>();
        payerScope.Request(body.Key, new byte[] { 1 }, 10, () => true, _ => { }, o => outcomes.Add(o.Kind));
        for (int i = 0; i < 60 && outcomes.Count == 0; i++)
        {
            kit.Step();
            ownerService.Update();
        }
        Assert.Equal(new[] { HoldOutcomeKind.Committed }, outcomes);

        // Now mark the hold world unavailable (simulating a BodyHolds outage before HoldNetwork.Update closes the service).
        toggle.IsAvailable = false;
        toggle.WorldUidReads = toggle.OwnerReads = toggle.Writes = 0;
        int stepsAtOutage = ownerRules.Steps;

        // Advance the kit so the server sends renewal batches on holds.renew.1 while ownerService.Update does not run.
        kit.RunUntil(() => false, 1.2f);
        Assert.Equal((0, 0, 0), (toggle.WorldUidReads, toggle.OwnerReads, toggle.Writes));
        Assert.Equal(stepsAtOutage, ownerRules.Steps);
        ownerService.Close();
    }
}
