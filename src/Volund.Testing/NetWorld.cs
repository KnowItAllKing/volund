using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Volund.Contracts;

namespace Volund.Testing
{
    /// <summary>One local incarnation of a replicated object.</summary>
    public sealed class KitInstance
    {
        internal KitInstance(KitMachine machine, KitObject record, long generation)
        {
            Record = record; Generation = generation;
            Health = machine.CreateHealth(record);
            Motion = machine.CreateBody();
            Motion.Owned = record.OwnerSeenBy(machine) == machine.Peer;
        }
        /// <summary>Owner health and attribution for this simulated incarnation.</summary>
        public HealthKit Health { get; }
        /// <summary>Body claim service for this incarnation. The world advances it once per step.</summary>
        public BodyKit Motion { get; }
        /// <summary>Replicated data for this body.</summary>
        public KitObject Record { get; }
        /// <summary>Increases on each rebuild on this machine.</summary>
        public long Generation { get; }
    }

    /// <summary>A record whose local instances can be rebuilt independently.</summary>
    public sealed class KitObject
    {
        internal readonly Dictionary<KitMachine, KitInstance> Instances = new Dictionary<KitMachine, KitInstance>();
        internal readonly Dictionary<KitMachine, long> Generations = new Dictionary<KitMachine, long>();
        internal readonly HealthKit.Record Health = new HealthKit.Record();
        internal int RevisionSeenBy(KitMachine machine) => Views.TryGetValue(machine,out var view) ? view.Revision : 0;
        internal readonly Dictionary<KitMachine, (ushort Revision, long Owner)> Views = new();
        internal KitObject(ObjectKey key, string prefab, Vector3 at, bool persistent, KitMachine owner)
        { Key = key; Prefab = prefab; Position = at; Persistent = persistent; Owner = owner?.Peer ?? 0; }
        /// <summary>Owner in this machine's copy of the record, including while its scene instance is unloaded.</summary>
        public long OwnerSeenBy(KitMachine machine) => Views.TryGetValue(machine, out var view) ? view.Owner : 0;
        /// <summary>Session-scoped object identifier.</summary>
        public ObjectKey Key { get; internal set; }
        /// <summary>Prefab name.</summary>
        public string Prefab { get; }
        /// <summary>World position.</summary>
        public Vector3 Position { get; set; }
        /// <summary>Include this prefab in distant-sector searches.</summary>
        public bool Distant { get; set; }
        /// <summary>Whether unload on the owner retains the record.</summary>
        public bool Persistent { get; }
        /// <summary>Last ownership assignment made by the fixture. Use OwnerSeenBy for machine decisions.</summary>
        public long Owner { get; internal set; }
        /// <summary>Replicated fixture data.</summary>
        public IDictionary<string, byte[]> Data { get; } = new Dictionary<string, byte[]>();
        /// <summary>Local body, or null if unloaded.</summary>
        public KitInstance Loaded(KitMachine machine) => Instances.TryGetValue(machine, out var body) ? body : null;
    }

    public sealed partial class KitMachine
    {
        private System.Runtime.CompilerServices.ConditionalWeakTable<KitObject,HealthKit.OwnerMemory> healthMemory = new();
        internal void ForgetHealthMemory() => healthMemory = new();
        internal void AttachHealth(HealthKit health, KitObject record) =>
            health.Attach(record.Health, record.OwnerSeenBy(this) == Peer ? healthMemory.GetOrCreateValue(record) : null, record.RevisionSeenBy(this));
        internal HealthKit CreateHealth(KitObject record)
        {
            var health = new HealthKit(100, guard) { Delivery = Kills.Delivery, Victim = record.Key,
                Position = record.Position, WorldTime = kit.WorldTime, Owned = record.OwnerSeenBy(this) == Peer };
            AttachHealth(health,record);
            return health;
        }
        internal BodyKit CreateBody() => new BodyKit(guard);
        /// <summary>Append the server's latest contribution data, including records in unloaded zones.</summary>
        public int ReadContributions(ObjectKey key, List<Contribution> into)
        {
            var record = this == kit.Server ? kit.Find(key) : null;
            if (record == null || into == null) return 0;
            var local = record.OwnerSeenBy(this) == Peer ? record.Loaded(this) : null;
            if (local != null && record.Health.Corpse == null) return local.Health.ReadContributions(into);
            return record.Health.Corpse != null ? Control.CreditLedger.Decode(record.Health.Corpse).Read(into) :
                Control.CreditSummary.Decode(record.Health.Published,kit.WorldTime).Read(into);
        }
        /// <summary>Read a frozen report by its record key on the server.</summary>
        public bool TryReadKill(ObjectKey key, out KillReport report)
        {
            var record = this == kit.Server ? kit.Find(key) : null;
            var local = record?.OwnerSeenBy(this) == Peer ? record.Loaded(this) : null;
            report = record?.Health.Corpse != null ? Control.CreditLedger.Decode(record.Health.Corpse).Report(record.Health.Lethal) : local?.Health.Kill;
            return report != null;
        }
        /// <summary>Reference position used by the optional server sweep.</summary>
        public Vector3 ReferencePosition { get; set; }
        /// <summary>Record a consumer driving this incarnation during this step.</summary>
        public void Drive(KitInstance body) => kit.Drive(this, body);
        /// <summary>Fails a fixture if a library adapter tries to take ownership.</summary>
        public void RequestOwnership(KitObject record) => kit.FailObjectInvariant("Library code requested ownership.");
    }

    public sealed partial class NetKit
    {
        private readonly Dictionary<ObjectKey, KitObject> objects = new Dictionary<ObjectKey, KitObject>();
        private readonly Dictionary<KitObject, KitMachine> drivers = new Dictionary<KitObject, KitMachine>();
        private sealed class OwnerUpdate
        {
            internal KitObject Record;
            internal KitMachine From, To;
            internal ushort Revision;
            internal long Owner;
            internal double Due;
            internal bool InTransit;
        }
        private readonly List<OwnerUpdate> updates = new();
        private uint nextObject;
        private float sweepTimer;
        /// <summary>Suppress server body simulation, as on the dedicated build.</summary>
        public bool DedicatedServer { get; set; }
        /// <summary>Run Valheim's periodic ownership sweep.</summary>
        public bool SweepOwnership { get; set; }
        /// <summary>Near simulation distance in sectors.</summary>
        public int NearDistance { get; set; } = 2;
        /// <summary>Use the classic square sector search.</summary>
        public bool ClassicDistance { get; set; } = true;
        /// <summary>Time before an explicit handoff reaches the server's routing view. May be infinite.</summary>
        public double OwnerSyncDelay { get; set; } = .1;
        /// <summary>Spawn a record and load its body on a simulating owner.</summary>
        public KitObject Spawn(string prefab, Vector3 at, KitMachine owner, bool persistent = true)
        {
            if (string.IsNullOrEmpty(prefab)) throw new ArgumentException(nameof(prefab));
            CheckMachine(owner, true);
            var record = new KitObject(new ObjectKey(owner?.Peer ?? Server.Peer, ++nextObject), prefab, at, persistent, owner);
            objects.Add(record.Key, record);
            foreach (var machine in Clients.Append(Server)) record.Views[machine] = (1, record.Owner);
            if (owner != null && (owner != Server || !DedicatedServer)) Load(owner, record);
            return record;
        }
        private void CheckMachine(KitMachine machine, bool optional = false)
        {
            if (!(optional && machine == null) && machine != Server && !Clients.Contains(machine))
                throw new ArgumentException("Machine belongs to another world.");
        }
        private void CheckRecord(KitObject record)
        {
            if (record == null || Find(record.Key) != record) throw new ArgumentException("Unknown object.");
        }
        /// <summary>Find a current world record.</summary>
        public KitObject Find(ObjectKey key) => objects.TryGetValue(key, out var record) ? record : null;
        /// <summary>Copy an owner's frozen report and lethal hit to a separate corpse record.</summary>
        public void CopyKillTo(KitMachine owner, KitObject victim, KitObject corpse)
        {
            CheckMachine(owner); CheckRecord(victim); CheckRecord(corpse);
            if (victim.OwnerSeenBy(owner) != owner.Peer || corpse.OwnerSeenBy(owner) != owner.Peer) return;
            var hp = victim.Loaded(owner)?.Health;
            if (hp?.Kill == null) return;
            corpse.Health.Corpse = hp.Frozen();
            corpse.Health.Lethal = hp.Kill.Lethal;
        }
        /// <summary>Fixture-driven ownership transfer. Does not load a body.</summary>
        public void Handoff(KitObject record, KitMachine to)
            => Handoff(record, to, to ?? Server);

        /// <summary>Specify which machine made the assignment, for a relinquish or a server-side transfer.</summary>
        public void Handoff(KitObject record, KitMachine to, KitMachine changedOn)
        {
            CheckRecord(record);
            CheckMachine(to, true);
            CheckMachine(changedOn);
            if (!changedOn.Connected) throw new ArgumentException("The writer must be connected.", nameof(changedOn));
            SetOwner(record, changedOn, to?.Peer ?? 0);
        }

        private void SetOwner(KitObject record, KitMachine writer, long owner)
        {
            record.Views.TryGetValue(writer, out var old);
            if (old.Owner == owner) return;
            record.Owner = owner;
            Apply(record, writer, unchecked((ushort)(old.Revision + 1)), owner);
        }

        private void Apply(KitObject record, KitMachine machine, ushort revision, long owner)
        {
            record.Views[machine] = (revision, owner);
            if (machine == Server)
            {
                foreach (var client in Clients.Where(c => c.Connected)) QueueOwner(record, machine, client);
            }
            else if (Server.Connected && record.Views[Server].Revision < revision) QueueOwner(record, machine, Server);
            RefreshAuthority(record);
        }

        private void QueueOwner(KitObject record, KitMachine from, KitMachine to)
        {
            var view = record.Views[from];
            if (record.Views.TryGetValue(to, out var other) && other.Revision >= view.Revision) return;
            updates.Add(new OwnerUpdate { Record = record, From = from, To = to, Owner = view.Owner,
                Revision = view.Revision, Due = Elapsed + OwnerSyncDelay });
        }

        private void SyncOwners()
        {
            // ZDO.IsOwner/SetOwner 1386-1405 (both builds). With unchanged data revision
            // RPC_ZDOData applies only newer owner revisions: client 1160-1172, server 1143-1155.
            // SendZDOs yields to queued traffic (client 1060-1072, server 1043-1055).
            foreach (var u in updates.OrderBy(u => u.Due).ToArray())
            {
                if (Find(u.Record.Key) != u.Record || !u.From.Connected || !u.To.Connected ||
                    u.Record.Views.TryGetValue(u.To, out var seen) && seen.Revision >= u.Revision)
                { updates.Remove(u); continue; }
                var link = Link(u.From, u.To);
                if (u.Due > Elapsed || link.Held) continue;
                if (!u.InTransit)
                {
                    if (link.Disconnected || link.QueuedBytes > 8192 || Draw() < link.Loss)
                    { u.Due = Elapsed + .05; continue; }
                    u.InTransit = true;
                    link.LastArrival = Math.Max(link.LastArrival, Elapsed + link.Delay + Draw() * link.Jitter);
                    u.Due = link.LastArrival + Draw() * link.Reorder;
                    if (u.Due > Elapsed) continue;
                }
                updates.Remove(u);
                Apply(u.Record, u.To, u.Revision, u.Owner);
            }
        }
        /// <summary>Build an incarnation if this machine has none.</summary>
        public void Load(KitMachine on, KitObject record)
        {
            CheckMachine(on);
            CheckRecord(record);
            if (record.Loaded(on) != null) return;
            record.Generations.TryGetValue(on, out long last);
            record.Generations[on] = last + 1;
            record.Instances.Add(on, new KitInstance(on, record, last + 1));
        }
        /// <summary>Destroy the incarnation. An owner also deletes its nonpersistent record.</summary>
        public void Unload(KitMachine on, KitObject record)
        {
            CheckMachine(on);
            CheckRecord(record);
            // ZNetScene.RemoveObjects, both builds, lines 300-318.
            var body = record.Loaded(on);
            if (body == null) return;
            record.Instances.Remove(on);
            Retire(body);
            if (!record.Persistent && record.OwnerSeenBy(on) == on.Peer)
                DestroyRecord(record);
        }
        private void DestroyRecord(KitObject record)
        {
            foreach (var replica in record.Instances.Values) Retire(replica);
            record.Instances.Clear();
            objects.Remove(record.Key);
        }
        private static void Retire(KitInstance body)
        {
            body.Health.Exists = false;
            body.Motion.Present = false;
            body.Motion.Tick(0);
        }
        private static void RefreshAuthority(KitObject record)
        {
            foreach (var pair in record.Instances.ToArray())
            {
                var motion = pair.Value.Motion;
                bool lost = motion.Owned && record.OwnerSeenBy(pair.Key) != pair.Key.Peer;
                motion.Owned = record.OwnerSeenBy(pair.Key) == pair.Key.Peer;
                if (motion.Owned && (!pair.Value.Health.Owned || pair.Value.Health.OwnerRevision != record.RevisionSeenBy(pair.Key)))
                    pair.Key.AttachHealth(pair.Value.Health,record);
                pair.Value.Health.Owned = motion.Owned;
                if (lost) motion.Tick(0);
            }
        }
        internal void TickBodies(float seconds)
        {
            foreach (var record in objects.Values.ToArray())
            {
                RefreshAuthority(record);
                foreach (var pair in record.Instances.ToArray())
                {
                    var body = pair.Value;
                    body.Health.WorldTime = WorldTime;
                    body.Health.Position = record.Position;
                    body.Health.Advance(seconds);
                    int before = body.Motion.Writes;
                    body.Motion.Tick(seconds);
                    if (body.Motion.Writes != before) Drive(pair.Key, body);
                }
            }
        }
        private string objectViolation;
        internal void FailObjectInvariant(string message)
        {
            objectViolation = message;
            throw new InvalidOperationException(message);
        }
        internal void Drive(KitMachine on, KitInstance body)
        {
            if (body == null || body.Record.Loaded(on) != body || body.Record.OwnerSeenBy(on) != on.Peer ||
                !on.Connected || (drivers.TryGetValue(body.Record, out var prior) && prior != on))
                FailObjectInvariant("Body drive without exclusive local ownership.");
            drivers[body.Record] = on;
        }
        private void RestartObjects()
        {
            // ZDO.Load (client line 1321) assigns a fresh ID. Ownership is not saved.
            var prior = objects.Values.ToArray();
            objects.Clear();
            drivers.Clear();
            sweepTimer = 0;
            updates.Clear();
            nextObject = 0;
            foreach (var record in prior)
            {
                foreach (var replica in record.Instances.Values) Retire(replica);
                record.Instances.Clear();
                record.Owner = 0;
                record.Views.Clear();
                record.Views[Server] = (1, 0);
                record.Health.Published = null;
                if (!record.Persistent) continue;
                record.Key = new ObjectKey(1, ++nextObject);
                objects.Add(record.Key, record);
            }
        }
        private void StepObjects(float seconds)
        {
            drivers.Clear();
            if (DedicatedServer) Server.ReferencePosition = new Vector3(1000000, 0, 1000000);
            SyncOwners();
            if (!SweepOwnership) return;
            sweepTimer += seconds;
            if (sweepTimer <= 2) return;
            sweepTimer = 0;
            // ZDOMan.ReleaseZDOS/ReleaseNearbyZDOS: client 924-978, dedicated 907-961.
            var peers = new[] { Server }.Concat(Clients.Where(c => c.Connected).OrderBy(c => c.JoinOrder)).ToArray();
            foreach (var candidate in peers)
            foreach (var record in objects.Values)
            {
                if (!record.Persistent || !InSearch(candidate, record)) continue;
                bool active = InArea(candidate, record.Position);
                var owner = peers.FirstOrDefault(p => p.Peer == record.OwnerSeenBy(Server));
                if (owner == candidate && !active) SetOwner(record, Server, 0);
                else if (active && (owner == null || !InArea(owner, record.Position)))
                    SetOwner(record, Server, candidate.Peer);
            }
        }
        private static int Sector(float x) => (int)Math.Floor(((double)x + 32) / 64);
        private bool InSearch(KitMachine peer, KitObject record)
        {
            // ZDOMan.FindSectorObjects 1194ff and ZoneSystem.ZonesWithinRadius.
            int sx = Sector(peer.ReferencePosition.X), sz = Sector(peer.ReferencePosition.Z);
            int index = SectorIndex(Sector(record.Position.X), Sector(record.Position.Z));
            // ZoneSystem.SectorToIndex maps every out-of-grid sector to the same bucket.
            double radius = NearDistance + (record.Distant ? .8 : .5);
            for (int x = -NearDistance; x <= NearDistance; x++)
            for (int z = -NearDistance; z <= NearDistance; z++)
                if (SectorIndex(sx + x, sz + z) == index &&
                    (ClassicDistance || x * x + z * z < radius * radius)) return true;
            return false;
        }
        private static int SectorIndex(int x, int z) => x < -256 || z < -256 || x >= 256 || z >= 256 ? 0 :
            (z + 256) * 512 + x + 256;
        private bool InArea(KitMachine peer, Vector3 point)
        {
            // ZNetScene.PointInsideActiveArea 390-412 on both builds.
            float x = point.X - Sector(peer.ReferencePosition.X) * 64f;
            float z = point.Z - Sector(peer.ReferencePosition.Z) * 64f;
            return Math.Max(Math.Abs(x), Math.Abs(z)) <= (NearDistance == 1 ? 64 : 96) &&
                (ClassicDistance || NearDistance != 2 || x * x + z * z < 112 * 112);
        }
    }
}
