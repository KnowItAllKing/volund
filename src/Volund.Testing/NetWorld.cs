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
            Motion = machine.CreateBody(record.BodyKind);
            Motion.Owned = record.OwnerSeenBy(machine) == machine.Peer;
            // The frame reports where this machine sees the object, from the moment the instance exists.
            Motion.Center = record.PositionSeenBy(machine) ?? record.Position;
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
        internal readonly struct View
        {
            internal readonly ushort Revision;
            internal readonly uint DataRevision;
            internal readonly long Owner;
            internal readonly Vector3 Position;
            internal readonly Dictionary<string, byte[]> Fields;
            internal View(ushort revision, long owner, uint dataRevision, Vector3 position, Dictionary<string, byte[]> fields)
            { Revision = revision; Owner = owner; DataRevision = dataRevision; Position = position; Fields = fields; }
            internal View WithOwner(ushort revision, long owner) => new(revision, owner, DataRevision, Position, Fields);
            internal View WithData(Vector3 position, Dictionary<string, byte[]> fields) => new(Revision, Owner, unchecked(DataRevision + 1), position, fields);
        }
        internal readonly Dictionary<KitMachine, View> Views = new();
        internal readonly Dictionary<KitMachine, double> ReceivedSummaryExpiry = new();
        internal int RevisionSeenBy(KitMachine machine) => Views.TryGetValue(machine, out var view) ? view.Revision : 0;
        internal readonly BodyKit.Kind BodyKind;

        internal KitObject(ObjectKey key, string prefab, Vector3 at, bool persistent, KitMachine owner, BodyKit.Kind bodyKind)
        {
            Key = key; Prefab = prefab; Position = at; Persistent = persistent; Owner = owner?.Peer ?? 0;
            BodyKind = bodyKind;
        }
        /// <summary>Owner in this machine's copy of the record, including while its scene instance is unloaded.</summary>
        public long OwnerSeenBy(KitMachine machine) => Views.TryGetValue(machine, out var view) ? view.Owner : 0;
        /// <summary>Position in the machine’s last received record, or null before its first sync.</summary>
        public Vector3? PositionSeenBy(KitMachine machine) => Views.TryGetValue(machine, out var view) ? view.Position : null;
        /// <summary>Copy of a data field in the machine's record, or null if absent.</summary>
        public byte[] DataSeenBy(KitMachine machine, string key) =>
            Views.TryGetValue(machine, out var view) && view.Fields.TryGetValue(key, out var bytes) ? (byte[])bytes?.Clone() : null;
        /// <summary>Session-scoped object identifier.</summary>
        public ObjectKey Key { get; internal set; }
        /// <summary>Prefab name.</summary>
        public string Prefab { get; set; }
        /// <summary>World position.</summary>
        public Vector3 Position
        {
            get => position;
            set { position = value; IndexedPosition = value; }
        }
        private Vector3 position;
        /// <summary>A point in the sector list that contains this object. Load rebuilds this index from Position.</summary>
        public Vector3 IndexedPosition { get; set; }
        /// <summary>Include this prefab in distant-sector searches.</summary>
        public bool Distant { get; set; }
        /// <summary>Whether unload on the owner retains the record.</summary>
        public bool Persistent { get; set; }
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
        internal void AttachHealth(HealthKit health, KitObject record)
        {
            health.WorldTime = WorldTime;
            health.Attach(HealthRecord(record), record.OwnerSeenBy(this) == Peer ? healthMemory.GetOrCreateValue(record) : null, record.RevisionSeenBy(this));
        }
        private sealed class HealthReplica(KitMachine machine, KitObject record) : HealthKit.Record
        {
            internal override double Elapsed => machine.kit.Elapsed;
            // The game's owner takes over expiry when Health.State opens the exact ledger.
            internal override void UseOwnerLedger() => record.ReceivedSummaryExpiry.Remove(machine);
            protected override byte[] Read(string key) => record.DataSeenBy(machine,key);
            protected override void Write(string key, byte[] bytes)
            {
                if (bytes == null) machine.kit.RemoveData(record,machine,key);
                else machine.kit.SetData(record,machine,key,bytes);
            }
        }
        internal HealthKit.Record HealthRecord(KitObject record) => new HealthReplica(this,record);
        internal void FlushUnloadedCredit(KitObject record)
        {
            if (!healthMemory.TryGetValue(record,out var memory) || memory.Revision != record.RevisionSeenBy(this)) return;
            byte[] previous = null;
            HealthKit.Publish(memory.Summary,WorldTime,kit.Elapsed,HealthRecord(record),ref previous);
        }
        internal HealthKit CreateHealth(KitObject record)
        {
            var health = new HealthKit(100, guard) { Delivery = Kills.Delivery, Victim = record.Key,
                Position = record.PositionSeenBy(this) ?? default, WorldTime = WorldTime, Owned = record.OwnerSeenBy(this) == Peer };
            AttachHealth(health,record);
            return health;
        }
        internal BodyKit CreateBody(BodyKit.Kind kind) => new BodyKit(guard, kind);
        /// <summary>Append the server's latest contribution data, including records in unloaded zones.</summary>
        public int ReadContributions(ObjectKey key, List<Contribution> into)
        {
            var record = this == kit.Server ? kit.Find(key) : null;
            if (record == null || into == null) return 0;
            var local = record.OwnerSeenBy(this) == Peer ? record.Loaded(this) : null;
            var fields = HealthRecord(record);
            if (local != null && fields.Corpse == null) return local.Health.ReadContributions(into);
            return fields.Corpse != null ? Control.CreditLedger.Decode(fields.Corpse).Read(into) :
                Control.CreditSummary.Decode(fields.Published,WorldTime).Read(into);
        }
        /// <summary>Read a frozen report by its record key on the server.</summary>
        public bool TryReadKill(ObjectKey key, out KillReport report)
        {
            var record = this == kit.Server ? kit.Find(key) : null;
            var local = record?.OwnerSeenBy(this) == Peer ? record.Loaded(this) : null;
            var fields = record == null ? null : HealthRecord(record);
            report = fields?.Corpse != null ? Control.CreditLedger.Decode(fields.Corpse).Report(fields.Lethal) : local?.Health.Kill;
            return report != null;
        }
        /// <summary>Reference position used by the optional server sweep.</summary>
        public Vector3 ReferencePosition { get; set; }
        /// <summary>Peer-reported near sync distance, in sectors. Defaults to the world fixture's setting.</summary>
        public int? SyncNearDistance { get; set; }
        /// <summary>Peer-reported classic sync shape. Defaults to the world fixture's setting.</summary>
        public bool? SyncClassicDistance { get; set; }
        /// <summary>Record a consumer driving this incarnation during this step.</summary>
        public void Drive(KitInstance body) => kit.Drive(this, body);
        /// <summary>Fails a fixture if a library adapter tries to take ownership.</summary>
        public void RequestOwnership(KitObject record) => kit.FailObjectInvariant("Library code requested ownership.");
    }

    public sealed partial class NetKit
    {
        // ObjectKey has no hash of its own. The default one reads only the user ID, which every record object shares.
        private readonly Dictionary<ObjectKey, KitObject> objects = new(KeyComparer.Instance);
        private sealed class KeyComparer : IEqualityComparer<ObjectKey>
        {
            internal static readonly KeyComparer Instance = new();
            public bool Equals(ObjectKey a, ObjectKey b) => a.User == b.User && a.Id == b.Id;
            public int GetHashCode(ObjectKey key) => HashCode.Combine(key.User, key.Id);
        }
        private readonly Dictionary<KitObject, KitMachine> drivers = new Dictionary<KitObject, KitMachine>();
        private sealed class OwnerUpdate
        {
            internal KitObject Record;
            internal KitMachine From, To;
            internal KitObject.View View;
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
        /// <summary>Spawn a record and load its body on a simulating owner. A record a client spawns exists at first only
        /// on that client: as in the game, the server receives it through object sync, after any frame the client already
        /// sent on that link. Use <see cref="RunUntilServerHas"/> before work that needs the server to know it.</summary>
        public KitObject Spawn(string prefab, Vector3 at, KitMachine owner, bool persistent = true) =>
            Spawn(prefab, at, owner, BodyKit.Kind.Both, persistent);

        internal KitObject Spawn(string prefab, Vector3 at, KitMachine owner, BodyKit.Kind bodyKind, bool persistent = true)
        {
            if (string.IsNullOrEmpty(prefab)) throw new ArgumentException(nameof(prefab));
            CheckMachine(owner, true);
            var record = new KitObject(new ObjectKey(owner?.Peer ?? Server.Peer, ++nextObject), prefab, at, persistent, owner, bodyKind);
            objects.Add(record.Key, record);
            var initial = new KitObject.View(1, record.Owner, 1, at, new());
            if (owner == null || owner == Server)
            {
                record.Views[Server] = initial;
                foreach (var client in Clients.Where(c => c.Connected)) QueueOwner(record, Server, client);
            }
            else
            {
                // ZDOMan.CreateNewZDO, both builds: the creating peer's object reaches the server in a later SendZDOs.
                record.Views[owner] = initial;
                QueueOwner(record, owner, Server);
            }
            if (owner != null && (owner != Server || !DedicatedServer)) Load(owner, record);
            return record;
        }

        /// <summary>Step until the server has received this record (at most <paramref name="timeoutSeconds"/>). A
        /// record the server spawned is there at once.</summary>
        public bool RunUntilServerHas(KitObject record, float timeoutSeconds = 2)
        {
            CheckRecord(record);
            return RunUntil(() => record.Views.ContainsKey(Server), timeoutSeconds);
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
            var fields = owner.HealthRecord(corpse);
            fields.Corpse = hp.Frozen();
            fields.Lethal = hp.Kill.Lethal;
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
            if (!record.Views.TryGetValue(writer, out var old))
                throw new InvalidOperationException("The writer has not received this record.");
            if (old.Owner == owner) return;
            record.Owner = owner;
            Publish(record, writer, old.WithOwner(unchecked((ushort)(old.Revision + 1)), owner));
            RefreshAuthority(record);
        }

        private static bool Moved(Vector3 before, Vector3 after) => Vector3.DistanceSquared(before, after) >= 1e-10f;

        /// <summary>Publish changed position data from a machine that locally owns this record.</summary>
        public void SetPosition(KitObject record, KitMachine writer, Vector3 position)
        {
            var view = OwnedView(record, writer);
            // ZDO.InternalSetPosition and IncreaseDataRevision, both builds 488-499 and 587-595.
            if (Moved(view.Position, position)) Publish(record, writer, view.WithData(position, view.Fields));
        }

        /// <summary>Publish a byte-array field as new record data from its locally observed owner.</summary>
        public void SetData(KitObject record, KitMachine writer, string key, byte[] value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            var view = OwnedView(record, writer);
            // Each fixture write supplies a new array. ZDOHelper.InitAndSet compares array identity
            // (client 143-159, dedicated 158-174), so equal bytes can still advance the revision.
            var fields = new Dictionary<string, byte[]>(view.Fields) { [key] = (byte[])value.Clone() };
            if (key == HealthKit.Record.SummaryKey) record.ReceivedSummaryExpiry.Remove(writer);
            Publish(record, writer, view.WithData(view.Position, fields));
        }

        /// <summary>Remove a local byte field. A local owner also marks its record dirty for sync.</summary>
        public bool RemoveData(KitObject record, KitMachine machine, string key) => RemoveData(record, machine, key, true);

        internal bool RemoveData(KitObject record, KitMachine machine, string key, bool publish)
        {
            CheckRecord(record);
            CheckMachine(machine);
            if (!machine.Connected || !record.Views.TryGetValue(machine, out var view) || !view.Fields.ContainsKey(key)) return false;
            var fields = new Dictionary<string, byte[]>(view.Fields);
            fields.Remove(key);
            if (key == HealthKit.Record.SummaryKey) record.ReceivedSummaryExpiry.Remove(machine);
            // ZDO.Remove (both 837-840) only erases local data. An owner can publish the change
            // by calling IncreaseDataRevision (both 587-595).
            if (publish && view.Owner == machine.Peer) Publish(record, machine, view.WithData(view.Position, fields));
            else record.Views[machine] = new KitObject.View(view.Revision, view.Owner, view.DataRevision, view.Position, fields);
            if (machine == Server) record.Data.Remove(key);
            return true;
        }

        internal void PublishFields(KitObject record, KitMachine writer)
        {
            var view = OwnedView(record, writer);
            Publish(record, writer, view.WithData(view.Position, view.Fields));
        }

        private KitObject.View OwnedView(KitObject record, KitMachine writer)
        {
            CheckRecord(record);
            CheckMachine(writer);
            if (!writer.Connected || !record.Views.TryGetValue(writer, out var view) || view.Owner != writer.Peer)
                throw new InvalidOperationException("The writer does not own its local copy.");
            return view;
        }

        private void Publish(KitObject record, KitMachine machine, KitObject.View view)
        {
            record.Views.TryGetValue(machine, out var prior);
            record.Views[machine] = view;
            if (record.Instances.TryGetValue(machine, out var instance)) instance.Motion.Center = view.Position;
            if (machine == Server)
            {
                if (view.DataRevision != prior.DataRevision) record.Position = view.Position;
                if (view.Fields != prior.Fields)
                {
                    if (prior.Fields != null) foreach (var key in prior.Fields.Keys)
                        if (!view.Fields.ContainsKey(key)) record.Data.Remove(key);
                    // Setting one key leaves every other key's array in place, as ZDOExtraData does, so only the data
                    // revision shows that something else changed.
                    foreach (var pair in view.Fields)
                    {
                        if (prior.Fields != null && prior.Fields.TryGetValue(pair.Key, out var before) && ReferenceEquals(before, pair.Value) &&
                            record.Data.ContainsKey(pair.Key)) continue;
                        record.Data[pair.Key] = (byte[])pair.Value?.Clone();
                    }
                }
                foreach (var client in Clients.Where(c => c.Connected)) QueueOwner(record, machine, client);
            }
            else QueueOwner(record, machine, Server);
        }

        private static bool Newer(KitObject.View candidate, KitObject.View seen) =>
            candidate.DataRevision > seen.DataRevision || candidate.Revision > seen.Revision;

        private void QueueOwner(KitObject record, KitMachine from, KitMachine to)
        {
            // The server's sync filter keeps the store's own record objects off every client, whatever its position.
            if (bookVehicles.Contains(record)) return;
            if (from == Server && !InSyncArea(to, record)) return;
            if (!record.Views.TryGetValue(from, out var view)) return;
            if (record.Views.TryGetValue(to, out var other) && !Newer(view, other))
            {
                updates.RemoveAll(u => !u.InTransit && u.Record == record && u.From == from && u.To == to);
                return;
            }
            foreach (var update in updates.Where(u => u.Record == record && u.From == from && u.To == to))
            {
                if (!update.InTransit) { update.View = view; return; }
                if (update.View.Revision == view.Revision && update.View.DataRevision == view.DataRevision) return;
            }
            updates.Add(new OwnerUpdate { Record = record, From = from, To = to, View = view, Due = Elapsed + OwnerSyncDelay });
        }

        private void SyncOwners()
        {
            // CreateSyncList selects ordinary updates by the receiving peer's reference sector:
            // ZDOMan client 1264-1292, dedicated 1247-1275. A peer entering range needs the current record.
            var busyNear = new HashSet<KitMachine>();
            foreach (var client in Clients.Where(c => c.Connected))
            {
                int near = 0;
                foreach (var record in objects.Values)
                {
                    if (record.Views.TryGetValue(Server, out var sv) && (!record.Views.TryGetValue(client, out var seen) || Newer(sv, seen)) &&
                        InSyncArea(client, record, nearOnly: true)) near++;
                    QueueOwner(record, Server, client);
                }
                if (near >= 10) busyNear.Add(client);
            }
            foreach (var u in updates.OrderBy(u => u.Due).ToArray())
            {
                if (Find(u.Record.Key) != u.Record || bookVehicles.Contains(u.Record) || !u.From.Connected || !u.To.Connected ||
                    u.Record.Views.TryGetValue(u.To, out var seen) && !Newer(u.View, seen) ||
                    !u.InTransit && u.From == Server && !InSyncArea(u.To, u.Record, nearOnly: busyNear.Contains(u.To)))
                { updates.Remove(u); continue; }
                var link = Link(u.From, u.To);
                if (u.Due > Elapsed || link.Held) continue;
                if (!u.InTransit)
                {
                    // SendZDOs yields to queued traffic, client 1060-1072, dedicated 1043-1055.
                    if (link.Disconnected || link.QueuedBytes > 8192 || Draw() < link.Loss)
                    { u.Due = Elapsed + .05; continue; }
                    if (u.From.Version != 0 && u.View.Fields.TryGetValue(Volund.Net.HoldNote.Name, out var outgoingNote) &&
                        !u.From.Holds.Service.NoteIsLive(u.Record.Key, outgoingNote))
                    {
                        u.View = WithoutNote(u.View);
                        if (u.Record.Views[u.From].Fields.TryGetValue(Volund.Net.HoldNote.Name, out var local) &&
                            ReferenceEquals(local, outgoingNote)) RemoveData(u.Record, u.From, Volund.Net.HoldNote.Name, false);
                    }
                    u.InTransit = true;
                    link.LastArrival = Math.Max(link.LastArrival, Elapsed + link.Delay + Draw() * link.Jitter);
                    u.Due = link.LastArrival + Draw() * link.Reorder;
                    if (u.Due > Elapsed) continue;
                }
                updates.Remove(u);
                // RPC_ZDOData: client 1160-1183, dedicated 1143-1166. Newer data replaces the
                // whole view, even with an older owner revision. Otherwise only a newer owner applies.
                var received = u.View;
                bool ownerMoved = false;
                bool newData = !u.Record.Views.TryGetValue(u.To, out seen) || received.DataRevision > seen.DataRevision;
                if (seen.Fields != null)
                {
                    if (newData)
                        received = ReadData(received, seen, u.To, out ownerMoved);
                    else received = seen.WithOwner(received.Revision, received.Owner);
                }
                if (newData && u.To.Version != 0)
                {
                    received = TrackReceivedSummary(u.Record,u.To,received);
                    if (received.Fields.TryGetValue(Volund.Net.HoldNote.Name, out var note) &&
                        !u.To.Holds.Service.NoteIsLive(u.Record.Key, note)) received = WithoutNote(received);
                }
                if (u.To == Server || ownerMoved)
                    Publish(u.Record, u.To, received);
                else
                {
                    u.Record.Views[u.To] = received;
                    if (u.Record.Instances.TryGetValue(u.To, out var instance)) instance.Motion.Center = received.Position;
                }
                RefreshAuthority(u.Record);
            }
        }

        // HoldNetwork's Deserialize prefix clears its field before the vanilla reader
        // merges the remaining byte fields. The world-load sweep removes saved notes.
        private static KitObject.View WithoutNote(KitObject.View view)
        {
            if (!view.Fields.ContainsKey(Volund.Net.HoldNote.Name)) return view;
            var fields = new Dictionary<string, byte[]>(view.Fields);
            fields.Remove(Volund.Net.HoldNote.Name);
            return new KitObject.View(view.Revision, view.Owner, view.DataRevision, view.Position, fields);
        }

        private static KitObject.View TrackReceivedSummary(KitObject record, KitMachine receiver, KitObject.View view)
        {
            record.ReceivedSummaryExpiry.Remove(receiver);
            if (!view.Fields.TryGetValue(HealthKit.Record.SummaryKey,out var bytes)) return view;
            var summary = Control.CreditSummary.Decode(bytes,receiver.WorldTime);
            if (!summary.Empty)
            {
                record.ReceivedSummaryExpiry[receiver] = summary.Expires;
                return view;
            }
            var fields = new Dictionary<string, byte[]>(view.Fields);
            fields.Remove(HealthKit.Record.SummaryKey);
            return new KitObject.View(view.Revision,view.Owner,view.DataRevision,view.Position,fields);
        }

        private static KitObject.View ReadData(KitObject.View incoming, KitObject.View seen, KitMachine receiver, out bool ownerMoved)
        {
            uint revision = incoming.DataRevision;
            ownerMoved = incoming.Owner == receiver.Peer && Moved(seen.Position, incoming.Position);
            if (ownerMoved) revision++;
            // Deserialize reads the keys present in the packet. Omitted byte-array keys remain:
            // ZDO 975-1009, ZDODataHelper 70-83 and BinarySearchDictionary.Reserve 243-249 on both builds.
            var fields = incoming.Fields;
            if (seen.Fields.Keys.Any(key => !fields.ContainsKey(key)))
            {
                fields = new Dictionary<string, byte[]>(seen.Fields);
                // Volund removes its old live-summary key before native deserialization.
                if (receiver.Version != 0)
                {
                    fields.Remove(HealthKit.Record.SummaryKey);
                    fields.Remove(Volund.Net.HoldNote.Name);
                }
                foreach (var pair in incoming.Fields) fields[pair.Key] = pair.Value;
            }
            return new KitObject.View(incoming.Revision, incoming.Owner, revision, incoming.Position, fields);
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
                    body.Health.WorldTime = pair.Key.WorldTime;
                    body.Health.Position = record.PositionSeenBy(pair.Key) ?? default;
                    body.Health.Advance(seconds);
                    int before = body.Motion.Writes;
                    // The frame reports where this machine sees the object, as a game reports the body's centre.
                    if (record.Views.TryGetValue(pair.Key, out var seen)) body.Motion.Center = seen.Position;
                    body.Motion.Tick(seconds);
                    if (body.Motion.Writes != before)
                    {
                        Drive(pair.Key, body);
                        var position = record.Views[pair.Key].Position;
                        SetPosition(record, pair.Key, position + body.Motion.Velocity * seconds);
                        // The next frame is measured where the owner now sees the body.
                        if (record.Views.TryGetValue(pair.Key, out var moved)) body.Motion.Center = moved.Position;
                    }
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
            foreach (var record in objects.Values)
            {
                foreach (var replica in record.Instances.Values) Retire(replica);
                record.Instances.Clear();
                record.Views.Clear();
            }
            objects.Clear();
            drivers.Clear();
            sweepTimer = 0;
            updates.Clear();
            nextObject = 0;
            if (selectedSave < 0) return;
            var restored = new HashSet<KitObject>();
            foreach (var snapshot in saves[selectedSave])
            {
                var record = snapshot.Restore(restored);
                record.Owner = 0;
                if (Server.Version != 0) record.Data.Remove(Volund.Net.HoldNote.Name);
                record.Views.Clear();
                record.ReceivedSummaryExpiry.Clear();
                if (Server.Version != 0) record.Data.Remove(HealthKit.Record.SummaryKey);
                record.Views[Server] = new KitObject.View(1, 0, 1, record.Position, record.Data.ToDictionary(p => p.Key, p => (byte[])p.Value?.Clone()));
                record.Key = new ObjectKey(1, ++nextObject);
                objects.Add(record.Key, record);
            }
        }
        private double nextCreditSweep;
        private void ExpireCreditCopies()
        {
            if (Elapsed < nextCreditSweep) return;
            nextCreditSweep = Elapsed + .2;
            foreach (var record in objects.Values)
            foreach (var pair in record.Views.ToArray())
            {
                var machine = pair.Key;
                if (machine.Version == 0) continue;
                if (pair.Value.Owner == machine.Peer && record.Loaded(machine) == null)
                    machine.FlushUnloadedCredit(record);
                if (record.ReceivedSummaryExpiry.TryGetValue(machine,out var expires) && machine.WorldTime >= expires)
                    RemoveData(record,machine,HealthKit.Record.SummaryKey);
            }
        }
        private void StepObjects(float seconds)
        {
            drivers.Clear();
            if (DedicatedServer) Server.ReferencePosition = new Vector3(1000000, 0, 1000000);
            SyncOwners();
            ExpireCreditCopies();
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
            int index = SectorIndex(Sector(record.IndexedPosition.X), Sector(record.IndexedPosition.Z));
            // ZoneSystem.SectorToIndex maps every out-of-grid sector to the same bucket.
            double radius = NearDistance + (record.Distant ? .8 : .5);
            for (int x = -NearDistance; x <= NearDistance; x++)
            for (int z = -NearDistance; z <= NearDistance; z++)
                if (SectorIndex(sx + x, sz + z) == index &&
                    (ClassicDistance || x * x + z * z < radius * radius)) return true;
            return false;
        }
        private bool InSyncArea(KitMachine client, KitObject record, bool nearOnly = false)
        {
            // ZDOMan.FindSectorObjects: client 1194-1262, dedicated 1177-1245. Ordinary records
            // use near sectors; distant records also use the far ring. Both builds' SimulationDistance
            // presets add two far sectors. ZoneSystem.ZonesWithinRadius uses +0.5 near and +0.8 far.
            int near = client.SyncNearDistance ?? NearDistance;
            bool classic = client.SyncClassicDistance ?? ClassicDistance;
            bool distant = record.Distant && !nearOnly;
            int limit = near + (distant ? 2 : 0);
            double radius = limit + (distant ? .8 : .5);
            int sx = Sector(client.ReferencePosition.X), sz = Sector(client.ReferencePosition.Z);
            int x = Sector(record.Position.X), z = Sector(record.Position.Z);
            int dx = x - sx, dz = z - sz;
            bool Matches(int i, int j) => Math.Max(Math.Abs(i), Math.Abs(j)) <= limit &&
                (classic || (double)i * i + (double)j * j < radius * radius);
            if (Matches(dx, dz)) return true;
            if (SectorIndex(x, z) != 0) return false;
            // All out-of-grid sectors share the zero bucket with the first in-grid sector.
            for (int i = -limit; i <= limit; i++)
                for (int j = -limit; j <= limit; j++)
                    if (Matches(i, j) && SectorIndex(sx + i, sz + j) == 0) return true;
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
