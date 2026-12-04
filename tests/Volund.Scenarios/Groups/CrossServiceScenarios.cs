using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Bench.Harness;
using HarmonyLib;
using Unity.Profiling;
using UnityEngine;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Control;
using Volund.Scenarios.Framework;
using Velocity = System.Numerics.Vector3;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.CrossServiceScenarios))]

namespace Volund.Scenarios.Groups
{
    public sealed class CrossServiceScenarios : ScenarioGroup
    {
        private const string IdleMissing = "mixed flavours for the Volund-off baseline and per-patch timings";
        private const string BusyMissing = "per-service RateLimited results for body holds and record pushes";
        private const string ParityMissing = "mixed flavours for credit off and a second Volund reader";
        private const string Fighter = "Greydwarf";
        private const string Building = "wood_floor";
        // The field names are the on-wire format described in the gate and guide.
        private const string SummaryField = "volund.health.summary.v1";
        private const string HoldField = "volund.body.hold-note.v1";
        private const string ParityStage = "volund.scenarios.parity-stage";
        private static readonly byte[] Empty = Array.Empty<byte>();
        private static readonly Source ChannelSource = new Source("volund.scenarios", "all.channel");
        private static readonly Source RequestSource = new Source("volund.scenarios", "all.request");
        private static readonly Source HoldSource = new Source("volund.scenarios", "all.hold");
        private static readonly Source RecordSource = new Source("volund.scenarios", "all.record");
        private static ServerQuery s_query;
        private static ServerRun s_server;

        public override string Name => "cross-service";

        public override void Register(Registrar r)
        {
            r.Explicit("volund.server.all.idle-cost", IdleMissing, IdleCost, 150f);
            r.Explicit("volund.server.all.busy", BusyMissing, Busy, 150f);
            r.Explicit("volund.credit.receive-parity", ParityMissing, ReceiveParity, 150f);
            r.FixturePrefab(Fighter);
            r.FixturePrefab(Building);
            s_query = r.Query("volund-cross-service", Answer);
            r.EveryFrame("cross-service server run", () => s_server?.Tick());
        }

        private static double Now => Time.realtimeSinceStartupAsDouble;

        private static bool DedicatedClient(TestContext ctx)
        {
            if (HarnessMode.ClientOfServer) return true;
            ctx.Fail("this scenario needs one client joined to the dedicated test server");
            return false;
        }

        private static IEnumerator Ask(TestContext ctx, Action<ServerReply> got, params string[] args) =>
            s_query.Ask(ctx, args, got);

        private static IEnumerator Ready(TestContext ctx)
        {
            // ZNet.GetServerPeer (ZNet.cs:2870), m_socket (ZNetPeer.cs:9) and GetSendQueueSize
            // (ZSteamSocket.cs:342-360). Let initial world sync drain before sending direct frames
            // (dedicated ZDOMan.cs:1043-1106).
            yield return Waits.Until(ctx, () => Peers.Ready.Count == 1 &&
                ZNet.instance.GetServerPeer()?.m_socket?.GetSendQueueSize() < 2048, 30f, "server announced and client send queue drained");
        }

        private sealed class HoldRules : BodyHoldRules
        {
            internal readonly Dictionary<Guid, double> Steps = new Dictionary<Guid, double>();
            internal double LastStep = double.NegativeInfinity;
            internal double LongestGap;
            internal HoldRules(bool pause) { PauseLocomotion = pause; }
            public override string ServerAdmit(HoldRequest request) => null;
            public override HoldPrepare OwnerPrepare(HoldRequest request, object body) =>
                body is Character ? HoldPrepare.Ready() : HoldPrepare.Refuse("fixture must be a creature");
            public override bool OwnerRestore(HoldSnapshot snapshot, object body) => body is Character;
            public override Velocity Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds)
            {
                LastStep = Now;
                foreach (HoldSnapshot hold in holds)
                {
                    if (Steps.TryGetValue(hold.HoldId, out double previous))
                        LongestGap = Math.Max(LongestGap, LastStep - previous);
                    Steps[hold.HoldId] = LastStep;
                }
                return new Velocity(.35f, 0f, 0f);
            }
        }

        private sealed class Endpoints : IDisposable
        {
            private readonly Stack<Action> cleanup = new Stack<Action>();
            internal readonly Channel Channel;
            internal readonly BodyHoldScope Holds;
            internal readonly RecordScope Records;
            internal readonly HoldRules Rules;

            internal Endpoints(bool pause, Action<KillReport> reported, Action<KillReport> credited)
            {
                try
                {
                    Channel = Add(Channels.Open(ChannelSource, 1, _ => { }));
                    Add(OwnerRequests.Handle(RequestSource, _ => OwnerVerdict.Admit()));
                    Rules = new HoldRules(pause);
                    Holds = Add(BodyHolds.Register(HoldSource, Rules));
                    Records = Add(ServerRecords.Register(RecordSource));
                    Kills.Reported += reported;
                    cleanup.Push(() => Kills.Reported -= reported);
                    Kills.Credited += credited;
                    cleanup.Push(() => Kills.Credited -= credited);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            private T Add<T>(T value) where T : IDisposable
            {
                cleanup.Push(value.Dispose);
                return value;
            }

            public void Dispose()
            {
                var errors = new List<Exception>();
                while (cleanup.Count > 0)
                {
                    try { cleanup.Pop()(); }
                    catch (Exception e) { errors.Add(e); }
                }
                if (errors.Count > 0) throw new AggregateException(errors);
            }
        }

        private sealed class FrameSample : IDisposable
        {
            private ProfilerRecorder gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            private readonly int limit;
            private readonly int earliestFrame = Time.frameCount + 2;
            private int frames;
            private double ms;
            private long bytes;

            internal FrameSample(int frames) { limit = frames; }
            internal bool Complete => frames >= limit;
            internal bool HasCounter => gc.Valid;
            internal double FrameMs => frames == 0 ? 0 : ms / frames;
            internal double Bytes => frames == 0 ? 0 : (double)bytes / frames;
            internal void Tick()
            {
                if (Complete || Time.frameCount < earliestFrame) return;
                // LastValue is the preceding completed profiler frame.
                frames++;
                ms += Time.unscaledDeltaTime * 1000;
                if (gc.Valid) bytes += gc.LastValue;
            }

            internal void Write(ServerAnswer answer) => answer.Put("frames", frames).Put("gcValid", HasCounter)
                .Put("frameMs", FrameMs).Put("bytesPerFrame", Bytes);
            public void Dispose() => gc.Dispose();
        }

        private static void KeyLookups(TestContext ctx)
        {
            var map = new Dictionary<ObjectKey, int>(100000);
            const long creator = 1L << 36;
            _ = new ObjectKey(creator, 0).GetHashCode();
            map[new ObjectKey(creator, 0)] = -1;
            map.TryGetValue(new ObjectKey(creator, 0), out _);
            map.Clear();
            _ = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            for (long user = creator; user < creator + 4; user++)
                for (uint id = 1; id <= 25000; id++)
                    map.Add(new ObjectKey(user, id), (int)id);
            double fillMs = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            long before = GC.GetAllocatedBytesForCurrentThread();
            int found = 0;
            for (int pass = 0; pass < 4; pass++)
                for (long user = creator; user < creator + 4; user++)
                    for (uint id = 1; id <= 50000; id++)
                        if (map.TryGetValue(new ObjectKey(user, id), out _)) found++;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            double probeMs = watch.Elapsed.TotalMilliseconds;
            ctx.Log($"ObjectKey fill {fillMs:F2} ms, probes {probeMs:F2} ms, {bytes} B, {found} hits");
            ctx.AssertEqual(found, 400000, "half of the 800,000 probes find their key");
            ctx.Assert(bytes <= 256, $"the probes allocate at most 256 B ({bytes})");
            ctx.Assert(fillMs + probeMs < 2000, "the fill and probes take under two seconds");
        }

        private static IEnumerator IdleCost(TestContext ctx)
        {
            if (!DedicatedClient(ctx)) yield break;
            yield return Ready(ctx);
            using (var scope = Scope.Open(ctx))
            {
                scope.Add("idle client endpoints", new Endpoints(false, _ => { }, _ => { }));
                ServerReply prepared = null;
                yield return Ask(ctx, r => prepared = r, "idle");
                if (prepared == null) yield break;

                using (var sample = new FrameSample(600))
                {
                    while (!sample.Complete)
                    {
                        yield return null;
                        sample.Tick();
                    }
                    ctx.Log($"Volund on, client, 600 frames, {sample.FrameMs:F3} ms/frame, {sample.Bytes:F1} B/frame");
                    if (!sample.HasCounter) ctx.Fail("client Unity profiler has no GC Allocated In Frame counter");
                }
                ServerReply result = null;
                yield return Ask(ctx, r => result = r, "sample");
                while (result?.Long("frames") < 600)
                {
                    yield return ctx.WaitRealtime(0.5f);
                    yield return Ask(ctx, r => result = r, "sample");
                }
                if (result != null)
                {
                    ctx.Log($"Volund on, server, {result.Long("frames")} frames, {result.Double("frameMs"):F3} ms/frame, {result.Double("bytesPerFrame"):F1} B/frame");
                    ctx.Assert(result.Bool("gcValid") == true, "server Unity profiler exposes GC Allocated In Frame");
                }
                yield return ServerFixtures.Release(ctx, prepared.Text("id"));
            }
            KeyLookups(ctx);
            ctx.Fail("missing mixed flavours to measure the Volund-off frame time and 64 B/frame delta on both roles");
            ctx.Fail("missing timing attributed to Volund's own ZDO.Serialize and ZDO.Deserialize patches per object");
        }

        private static IEnumerator SpawnFight(TestContext ctx, Scope scope, List<Character> creatures)
        {
            // CharacterDrop.cs:31,62-69 and Ragdoll.cs:132-140 read this fixture's drops.
            // Player.cs:4469-4477 and Character.cs:2268-2310,2431-2479 govern damage. The floor
            // keeps the test character alive while leaving normal incoming hits in the workload.
            Player player = ctx.Player;
            float hp = player.GetHealth();
            scope.Undo("player health", () => { if (player) player.SetHealth(hp); }); // Character.cs:3020-3031
            scope.Add("test player survival floor", Health.Floor(new Source("volund.scenarios", "all.survive"),
                subject => ReferenceEquals(subject, player), 1f));
            for (int i = 0; i < 10; i++)
            {
                Character creature = null;
                yield return Creatures.Spawn(ctx, Fighter, Creatures.Beside(ctx, 5f, 36f * i),
                    c => creature = c, still: false);
                if (!creature) yield break;
                creature.GetComponent<CharacterDrop>()?.m_drops.Clear();
                creatures.Add(creature);
            }
        }

        private static void Strike(TestContext ctx, Character creature, float amount) =>
            Hits.Land(creature, Hits.Melee(ctx.Player, creature, new HitData.DamageTypes { m_damage = amount }));

        private static void TrackDeaths(Scope scope, IEnumerable<Character> fixtures)
        {
            // Character.OnDeath creates effects before destroying the networked victim (Character.cs:2970-3012).
            // Character.cs:2969-2991 passes the spawned ragdoll to OnRagdollCreated.
            // A separate observer records the ragdoll returned for each fixture so scenery recovery can remove it.
            var victims = new HashSet<Character>(fixtures);
            var ragdolls = new List<ZNetView>();
            s_death = (character, ragdoll) => { if (victims.Contains(character)) ragdolls.Add(ragdoll); };
            scope.Undo("fixture ragdolls", () =>
            {
                s_death = null;
                foreach (ZNetView view in ragdolls)
                    if (view && view.IsValid() && view.IsOwner()) ZNetScene.instance.Destroy(view.gameObject);
            });
            scope.Add("death observation", Patch("death", typeof(Character), "OnRagdollCreated", postfix: nameof(SeeRagdoll)));
        }

        private static Action<Character, ZNetView> s_death;
        private static void SeeRagdoll(Character __instance, Ragdoll __0) => s_death?.Invoke(__instance, __0.GetComponent<ZNetView>());

        private static IEnumerator Busy(TestContext ctx)
        {
            if (!DedicatedClient(ctx)) yield break;
            yield return Ready(ctx);
            using (var scope = Scope.Open(ctx))
            {
                var credited = new List<KillReport>();
                var client = scope.Add("busy client endpoints", new Endpoints(true, _ => { }, credited.Add));
                int pushes = 0;
                void OnPush(RecordView _) => pushes++;
                scope.Subscribe("record pushes", () => client.Records.OwnChanged += OnPush, () => client.Records.OwnChanged -= OnPush);
                var creatures = new List<Character>();
                yield return SpawnFight(ctx, scope, creatures);
                if (creatures.Count != 10) yield break;
                TrackDeaths(scope, creatures);
                var keys = creatures.Select(c => Peers.KeyOf(c)).ToArray();
                var args = new[] { "busy" }.Concat(keys.SelectMany(KeyArgs)).ToArray();

                yield return WaitForFixtures(ctx, keys);
                if (ctx.Failed) yield break;
                ServerReply prepared = null;
                yield return Ask(ctx, r => prepared = r, args);
                if (prepared == null) yield break;

                ServerReply holds = null;
                do
                {
                    yield return Ask(ctx, r => holds = r, "holds");
                    if (holds == null) yield break;
                    if (holds.Long("committed") != 3) yield return ctx.WaitRealtime(.2f);
                } while (holds.Long("committed") != 3 && holds.Bool("pending") == true);
                ctx.AssertEqual(holds.Long("committed"), 3L, "three holds committed from the dedicated server");
                if (ctx.Failed)
                {
                    yield return ServerFixtures.Release(ctx, prepared.Text("id"));
                    yield break;
                }

                yield return Waits.Until(ctx, () => client.Rules.Steps.Count == 3, 5f,
                    "all three committed holds are driving creatures");
                if (ctx.Failed)
                {
                    yield return ServerFixtures.Release(ctx, prepared.Text("id"));
                    yield break;
                }

                ServerReply started = null;
                yield return Ask(ctx, r => started = r, "start");
                if (started == null) yield break;
                var sendResults = new Dictionary<SendResult, int>();
                var oneByte = new byte[1];
                // Each native round is observed on the server, independently of this client telemetry.
                double start = Now;
                float nextLog = 0;
                int sent = 0, hits = 0, killed = 0;
                // Gaps between drive steps are measured from here, against the frame intervals of the same span.
                client.Rules.LongestGap = 0;
                double lastFrame = Now, longestFrame = 0;
                while (sent < 1500 || Now - start < 30)
                {
                    longestFrame = Math.Max(longestFrame, Now - lastFrame);
                    lastFrame = Now;
                    double elapsed = Now - start;
                    while (sent < 1500 && elapsed >= sent / 50d)
                    {
                        SendResult send = client.Channel.ToServer(oneByte);
                        sendResults.TryGetValue(send, out int oldCount);
                        sendResults[send] = oldCount + 1;
                        sent++;
                    }

                    if (hits < 10 && elapsed >= hits * .5)
                    {
                        Strike(ctx, creatures[hits], 1f);
                        hits++;
                    }
                    // Keep the held bodies and all request targets live until the last request was sent.
                    // The three other kills occur during the fight and leave seven live request targets.
                    if (killed < 3 && elapsed >= 22 + killed * 2)
                    {
                        Strike(ctx, creatures[7 + killed], 10000f);
                        killed++;
                    }

                    if (elapsed >= nextLog)
                    {
                        int queue = ZNet.instance.GetServerPeer().m_socket.GetSendQueueSize();
                        ctx.Log($"client second {nextLog:F0}, socket queue {queue} B, consumer results " +
                            string.Join(", ", sendResults.Select(pair => $"{pair.Key}={pair.Value}")));
                        nextLog++;
                    }
                    yield return null;
                }
                ctx.AssertEqual(sent, 1500, "the consumer channel was exercised at 50 calls per second for 30 seconds");
                ctx.AssertEqual(killed, 3, "three lethal fixture hits during the fight");
                ctx.Log($"record pushes received during the workload {pushes}");
                // Renewals keep a held creature's lease from lapsing: the server renews every R (ResendSeconds, 0.5 s),
                // and C >= 2R + 1 covers one lost renewal plus the age of the echoed probe (guide, Time and capacity; owner
                // cap, guarantee 2). Drive is therefore continuous: one Step per fixed step in game time. In real time a
                // frame delays the fixed steps due within it to its end, so consecutive steps are at most the longest frame
                // interval plus one fixed step apart. The margin is 10 ms for timer resolution. A lapsed lease would show as
                // a gap of a round trip or more (drop, refresh, full grant, restore), and the old check allowed up to C.
                double allowedGap = longestFrame + Time.fixedDeltaTime + .01;
                ctx.Log($"longest drive gap {client.Rules.LongestGap:R} s, longest frame {longestFrame:R} s, allowed {allowedGap:R} s");
                ctx.Assert(client.Rules.LongestGap <= allowedGap &&
                    client.Rules.Steps.Values.All(at => Now - at <= allowedGap + (Now - lastFrame)),
                    $"no held creature missed drive for longer than the longest frame plus one fixed step ({allowedGap:R} s); " +
                    $"longest gap {client.Rules.LongestGap:R} s");

                RecordView? own = null;
                bool answered = false;
                double requestedAt = Now;
                client.Records.RequestOwn(view => { own = view; answered = true; });
                yield return Waits.Until(ctx, () => answered, 10f, "RequestOwn answered after the grants stopped");
                ctx.Assert(answered && Now - requestedAt <= 10, "RequestOwn completed within 10 seconds");
                ctx.Assert(own.HasValue && own.Value.Revision == 60 &&
                    own.Value.Bytes.SequenceEqual(RecordPayload(60)), "RequestOwn returned the whole last revision");

                // Let frames still on the way reach the server's live counters (Peers.Counters).
                yield return ctx.WaitRealtime(3f);
                ServerReply result = null;
                yield return Ask(ctx, r => result = r, "busy-result");
                if (result != null)
                {
                    foreach (string line in (result.Text("samples") ?? "").Split('\n')) ctx.Log(line);
                    ctx.AssertEqual(result.Long("grants"), 60L, "60 grants of 16 KB applied at two per second");
                    ctx.AssertEqual(result.Long("requests"), 240L, "240 owner requests submitted at eight per second");
                    ctx.AssertEqual(result.Long("badFinals"), 0L, "every owner request answered exactly once, none NoAnswer");
                    ctx.AssertEqual(result.Long("badHolds"), 0L, "no hold ended from renewal capacity or missing confirmation");
                    ctx.AssertEqual(result.Long("overBudget"), 0L, "no object sync round exceeded the guide's per-object budgets");
                    ctx.Assert(result.Long("rounds") > 0 && result.Long("measuredFields") > 0,
                        "observed round bytes and replicated hold or credit fields");
                    ctx.AssertEqual(result.Long("rateDrops"), 0L, "no new peerRateDrops on the dedicated server");
                    ctx.AssertEqual(result.Long("sampleCount"), 30L, "30 seconds of server telemetry");
                    for (int i = 7; i < 10; i++)
                    {
                        ctx.AssertEqual(result.Long("kills" + i), 1L, $"one Kills.Reported for {keys[i]}");
                        ctx.AssertEqual(credited.Count(report => report.Victim == keys[i] &&
                            report.Contributions.Any(c => c.PlayerId == ctx.Player.GetPlayerID())), 1,
                            $"one Kills.Credited for this player and {keys[i]}"); // Player.cs:754-759
                    }
                }
                yield return ServerFixtures.Release(ctx, prepared.Text("id"));
            }
            ctx.Fail("missing public RateLimited results for body-hold renewal sends and server-record pushes");
        }

        private static IEnumerator ReceiveParity(TestContext ctx)
        {
            if (!DedicatedClient(ctx)) yield break;
            yield return Ready(ctx);
            using (var scope = Scope.Open(ctx))
            {
                var creatures = new List<Character>();
                yield return SpawnFight(ctx, scope, creatures);
                if (creatures.Count != 10) yield break;
                TrackDeaths(scope, creatures);
                ServerReply prepared = null;
                yield return Ask(ctx, r => prepared = r, "parity");
                if (prepared == null) yield break;

                // Place fixture floors while the creatures are active. Record accepted snapshots and
                // server GC/frame time before retrieving any samples from the server.
                for (int i = 0; i < 10; i++)
                {
                    GameObject floor = ctx.SpawnPrefab(Building, Creatures.Beside(ctx, 8f, 36f * i));
                    if (!floor) break;
                    FixtureScenery.Track(ctx, floor, Building);
                    Strike(ctx, creatures[i], 1f);
                    yield return ctx.WaitRealtime(.5f);
                }

                // A controlled same-ZDO omission over the actual client-to-server receive path.
                // TCData is the native terrain byte-array key (TerrainComp.cs:218,250; ZDOVars.cs:29).
                // Use opaque test bytes on this creature so no world terrain is edited.
                ZDO data = creatures[0].GetComponent<ZNetView>().GetZDO(); // ZNetView.cs:253-256
                ObjectKey key = Peers.KeyOf(creatures[0]);
                byte[] terrain = { 84, 67, 12, 0, 211, 31 };
                data.Set(ZDOVars.s_TCData, terrain);
                data.Set("volund.scenarios.parity-control", new byte[] { 7, 31, 42, 59 });
                data.Set(ParityStage, 1);
                ServerReply first = null;
                yield return ReadStage(ctx, key, 1, r => first = r);
                if (first != null)
                {
                    ctx.Assert(first.Bool("summary") == true, "server physically holds the earlier live summary");
                    ctx.AssertEqual(first.Text("terrain"), Convert.ToBase64String(terrain), "server initially holds the terrain field");
                }
                // Omit both fields in the next snapshot. RemoveByteArray changes local storage.
                // Set the stage to advance DataRevision and queue a send (ZDO.cs:402-416,832-835).
                data.RemoveByteArray(SummaryField.GetStableHashCode());
                data.RemoveByteArray(ZDOVars.s_TCData);
                data.Set(ParityStage, 2);
                ServerReply second = null;
                yield return ReadStage(ctx, key, 2, r => second = r);
                if (second != null)
                {
                    ctx.Assert(second.Bool("summary") == false, "server physically removes an omitted live summary");
                    ctx.AssertEqual(second.Text("terrain"), Convert.ToBase64String(terrain), "server retains omitted terrain bytes");
                    if (first != null) ctx.AssertEqual(second.Text("unrelated"), first.Text("unrelated"),
                        "all unrelated byte-array fields survive the next snapshot");
                }
                Strike(ctx, creatures[0], 1f);
                data.Set(ParityStage, 3);
                ServerReply last = null;
                yield return ReadStage(ctx, key, 3, r => last = r);
                if (last != null) ctx.Assert(last.Bool("summary") == true, "server saw a live summary before the victim died");
                Strike(ctx, creatures[0], 10000f);

                ServerReply sample = null;
                do
                {
                    yield return Ask(ctx, r => sample = r, "sample");
                    if (sample == null) break;
                    if (sample.Long("frames") < 600) yield return ctx.WaitRealtime(.5f);
                } while (sample.Long("frames") < 600);
                if (sample != null)
                {
                    ctx.Log($"credit on, server, {sample.Long("frames")} frames, {sample.Double("frameMs"):F3} ms/frame, " +
                        $"{sample.Double("bytesPerFrame"):F1} B/frame, {sample.Long("accepted")} accepted object snapshots");
                    ctx.Assert(sample.Bool("gcValid") == true, "server Unity profiler exposes GC Allocated In Frame");
                    ctx.Assert(sample.Long("accepted") > 0, "server accepted object updates during the workload");
                }
                yield return ServerFixtures.Release(ctx, prepared.Text("id"));
            }

            ctx.Fail("missing mixed flavours that run the identical workload with damage-credit off on the dedicated server");
            ctx.Fail("missing a second Volund reader that can leave range before the owner kills the victim, and a native modified-terrain fixture");
        }

        private static IEnumerator ReadStage(TestContext ctx, ObjectKey key, int stage, Action<ServerReply> got)
        {
            double deadline = Now + 8;
            string[] args = new[] { "snapshot" }.Concat(KeyArgs(key)).ToArray();
            while (Now < deadline)
            {
                ServerReply reply = null;
                yield return Ask(ctx, r => reply = r, args);
                if (reply == null) yield break;
                if (reply.Long("stage") == stage)
                {
                    got(reply);
                    yield break;
                }
                yield return ctx.WaitRealtime(.1f);
            }
            ctx.Fail($"server did not accept stage {stage} for {key}");
        }

        private static IEnumerator WaitForFixtures(TestContext ctx, ObjectKey[] keys)
        {
            double deadline = Now + 20;
            string[] args = new[] { "ready" }.Concat(keys.SelectMany(KeyArgs)).ToArray();
            while (Now < deadline)
            {
                ServerReply result = null;
                yield return Ask(ctx, r => result = r, args);
                if (result == null || result.Bool("ready") == true) yield break;
                yield return ctx.WaitRealtime(.25f);
            }
            ctx.Fail("server never saw all fixture owners and a drained world-sync socket queue");
        }

        private static IEnumerable<string> KeyArgs(ObjectKey key)
        {
            yield return Observe.Text(key.User);
            yield return Observe.Text(key.Id);
        }

        private static ObjectKey ReadKey(string[] args, int at) =>
            new ObjectKey(long.Parse(args[at], CultureInfo.InvariantCulture), uint.Parse(args[at + 1], CultureInfo.InvariantCulture));

        private static ZDO Lookup(ObjectKey key) => ZDOMan.instance.GetZDO(new ZDOID(key.User, key.Id));

        private static byte[] RecordPayload(int revision)
        {
            var bytes = new byte[16 * 1024];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(revision * 11 ^ i * 17 ^ i >> 8);
            return bytes;
        }

        // Read live in the server process (Peers.Counters), not from the report file, which writes counter-only changes
        // at most once a minute.
        private static (long Rate, long Relay) ReadDrops()
        {
            var counters = Peers.Counters;
            return (counters.RateDrops, counters.RelayDrops);
        }

        private static string Answer(long sender, string[] args, ServerAnswer answer)
        {
            if (!Observe.IsDedicated) return "requires dedicated server";
            if (args.Length == 0) return "missing cross-service command";
            string verb = args[0];
            if (verb == "ready" && args.Length > 1 && args.Length % 2 == 1)
            {
                bool allOwned = Enumerable.Range(0, args.Length / 2).All(i => Lookup(ReadKey(args, 1 + i * 2))?.GetOwner() == sender);
                answer.Put("ready", allOwned && ZNet.instance.GetPeer(sender)?.m_socket?.GetSendQueueSize() < 2048);
                return null;
            }
            if (verb == "idle" || verb == "parity" || verb == "busy")
            {
                if (s_server != null) return "a cross-service run is already armed";
                int keyCount = verb == "busy" ? 10 : 0;
                if (args.Length != 1 + 2 * keyCount) return $"expected {keyCount} fixture keys";
                var keys = Enumerable.Range(0, keyCount).Select(i => ReadKey(args, 1 + i * 2)).ToArray();
                // The dedicated process tracks objects and their owners in ZDOMan rather than
                // requiring a loaded body (dedicated Game.cs:667-675, ZNetScene.cs:360-367,
                // ZDOMan.cs:939-961,1141-1166).
                if (keys.Any(key => Lookup(key)?.GetOwner() != sender)) return "the server has not seen every client-owned fixture";
                var peer = ZNet.instance.GetPeer(sender);
                if (peer == null || !peer.IsReady()) return "no ready client for cross-service run";
                if (keyCount != 0 && peer.m_socket.GetSendQueueSize() >= 2048) return "server's initial world sync queue is still occupied";

                var run = new ServerRun(verb, sender, peer, keys);
                s_server = run;
                answer.Put("id", ServerFixtures.Hold("cross-service " + verb, run));
                return null;
            }

            ServerRun current = s_server;
            if (current == null || current.Sender != sender) return "no cross-service run for this connection";
            if (current.Error != null) return current.Error;
            switch (verb)
            {
                case "sample" when current.Sample != null:
                    current.Sample.Write(answer);
                    answer.Put("accepted", current.Accepted);
                    return null;
                case "holds":
                    answer.Put("committed", current.Committed).Put("pending", current.HoldPending);
                    return null;
                case "start" when current.Mode == "busy":
                    current.Start();
                    return null;
                case "busy-result" when current.Mode == "busy":
                    current.WriteBusyResult(answer);
                    return null;
                case "snapshot" when current.Mode == "parity" && args.Length == 3:
                    var data = Lookup(ReadKey(args, 1));
                    if (data == null)
                    {
                        answer.Put("stage", 0L);
                        return null;
                    }
                    // Read physical byte-array storage, independent of Volund's summary reader.
                    // Dedicated ZDO.cs:737-745 and ZDOExtraData.cs:377-388 expose these stored fields.
                    var terrain = data.GetByteArray(ZDOVars.s_TCData);
                    answer.Put("stage", data.GetInt(ParityStage)).Put("summary", data.GetByteArray(SummaryField) != null)
                        .Put("terrain", terrain == null ? "" : Convert.ToBase64String(terrain))
                        .Put("unrelated", Unrelated(data));
                    return null;
                default:
                    return "unexpected cross-service command " + verb;
            }
        }

        private static string Unrelated(ZDO data)
        {
            var fields = new SortedDictionary<int, string>();
            ZDOExtraData.GetData(data.m_uid, out _, out _, out _, out _, out _, out _, out var arrays, out _);
            for (int i = 0; i < arrays.Count; i++)
            {
                var field = arrays[i];
                if (field.Key != SummaryField.GetStableHashCode()) fields.Add(field.Key, Convert.ToBase64String(field.Value));
            }
            return string.Join(",", fields.Select(pair => $"{pair.Key}={pair.Value}"));
        }

        private sealed class ServerRun : IDisposable
        {
            internal readonly string Mode;
            internal readonly long Sender;
            internal readonly FrameSample Sample;
            internal int Accepted;
            internal string Error;
            private readonly ZNetPeer peer;
            private readonly ObjectKey[] keys;
            private readonly double expires = Now + 135;
            private readonly Endpoints endpoints;
            private readonly IDisposable observation;
            private readonly IDisposable receiveRounds;
            private readonly List<HoldTicket> holds = new List<HoldTicket>();
            private readonly List<HoldOutcome> outcomes = new List<HoldOutcome>();
            private readonly List<(OwnerRequestTicket Ticket, List<OwnerAnswer> Finals)> requests =
                new List<(OwnerRequestTicket, List<OwnerAnswer>)>();
            private readonly List<KillReport> reports = new List<KillReport>();
            private readonly List<string> samples = new List<string>();
            private double start = double.PositiveInfinity;
            private (long Rate, long Relay) baseline;
            private int attemptedGrants, grants, badHolds, rounds, measuredFields, overBudget;
            private string outgoingRounds = "", incomingRounds = "";
            private ZDOID playerKey;
            private RecordSubject own;
            private bool disposed;

            internal long Committed => outcomes.Count(o => o.Kind == HoldOutcomeKind.Committed);
            internal bool HoldPending => holds.Any(ticket => ticket.Pending);

            internal ServerRun(string mode, long sender, ZNetPeer peer, ObjectKey[] keys)
            {
                Mode = mode;
                Sender = sender;
                this.peer = peer;
                this.keys = keys;
                try
                {
                    if (mode == "idle" || mode == "parity") Sample = new FrameSample(600);
                    if (mode == "parity")
                    {
                        observation = Patch("credit-receive", typeof(ZDO), nameof(ZDO.Deserialize), postfix: nameof(SeeReceive));
                        return;
                    }

                    endpoints = new Endpoints(mode != "idle", reports.Add, _ => { });
                    if (mode == "idle") return;
                    observation = Patch("world-sync", typeof(ZRpc), nameof(ZRpc.Invoke), prefix: nameof(SeeSend),
                        arguments: new[] { typeof(string), typeof(object[]) });
                    // Receipt records the sender's revisions (dedicated ZDOMan.cs:1144-1166).
                    // ShouldSend (45-56) will usually suppress the echo to the sole owner.
                    // Measure that owner's replication on the upstream rounds as well.
                    receiveRounds = Patch("world-sync-receive", typeof(ZDOMan), "RPC_ZDOData", postfix: nameof(SeeIncomingRound));
                    endpoints.Holds.OperationEnded += HoldEnded;
                    for (int i = 0; i < 3; i++)
                        holds.Add(endpoints.Holds.Request(keys[i], Empty, 55, () => true, _ => { }, outcomes.Add));
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            internal void Start()
            {
                if (!double.IsPositiveInfinity(start)) throw new InvalidOperationException("busy workload already started");
                if (!Peers.TryIdentify(Sender, out var who) || who.ReportedPlayerId == 0 || !endpoints.Records.Ready)
                    throw new InvalidOperationException("server has no ready record scope and reported player ID");
                own = RecordSubject.Character(who.ReportedPlayerId);
                playerKey = peer.m_characterID; // ZNetPeer.cs:21; ZNet.cs:2108-2117 receives the character ID.
                baseline = ReadDrops();
                start = Now;
            }

            private void HoldEnded(HoldEnding ending)
            {
                if (ending.Reason == "Owner renewal capacity reached") badHolds++;
            }

            internal void Tick()
            {
                if (disposed) return;
                try
                {
                    if (Now >= expires || ZNet.instance == null || !ReferenceEquals(ZNet.instance.GetPeer(Sender), peer))
                    {
                        Dispose();
                        return;
                    }
                    if (Error != null) return;
                    Sample?.Tick();
                    double elapsed = Now - start;
                    if (elapsed < 0 || elapsed >= 31) return;
                    while (requests.Count < 240 && elapsed >= requests.Count / 8d)
                    {
                        var finals = new List<OwnerAnswer>();
                        var ticket = OwnerRequests.Send(RequestSource, keys[requests.Count % 7], Empty, 5f, finals.Add);
                        requests.Add((ticket, finals));
                    }
                    while (attemptedGrants < 60 && elapsed >= attemptedGrants / 2d)
                    {
                        byte[] payload = RecordPayload(++attemptedGrants);
                        if (endpoints.Records.TryApply(own, Guid.NewGuid(), _ => payload) == RecordWrite.Applied) grants++;
                    }
                    if (samples.Count < 30 && elapsed >= samples.Count + 1)
                    {
                        var counters = ReadDrops();
                        int limited = requests.Sum(request => request.Finals.Count(a => a.Kind == OwnerAnswerKind.RateLimited));
                        samples.Add($"server second {samples.Count + 1}, object sync total/hold and summary/budget per round (B), " +
                            $"to client [{outgoingRounds}], from owner [{incomingRounds}], socket queue to client {peer.m_socket.GetSendQueueSize()} B, " +
                            $"owner-request RateLimited {limited}, peerRateDrops {counters.Rate}, peerRelayDrops {counters.Relay}");
                        outgoingRounds = incomingRounds = "";
                    }
                }
                catch (Exception e) { Error = $"{Mode} server work failed: {e.GetType().Name}: {e.Message}"; }
            }

            internal void WriteBusyResult(ServerAnswer answer)
            {
                answer.Put("rounds", rounds).Put("measuredFields", measuredFields).Put("overBudget", overBudget)
                    .Put("requests", requests.Count).Put("grants", grants).Put("badHolds", badHolds)
                    .Put("badFinals", requests.Count(r => r.Finals.Count != 1 || r.Finals[0].Kind == OwnerAnswerKind.NoAnswer))
                    .Put("rateDrops", ReadDrops().Rate - baseline.Rate)
                    .Put("sampleCount", samples.Count).Put("samples", string.Join("\n", samples));
                for (int i = 7; i < keys.Length; i++) answer.Put("kills" + i, reports.Count(r => r.Victim == keys[i]));
            }

            internal void SeeRound(ZRpc rpc, ZPackage packet, bool incoming)
            {
                if (disposed || Error != null || !ReferenceEquals(rpc, peer.m_rpc) || Now < start || Now >= start + 30) return;

                // Dedicated ZDOMan.cs:1063-1106 builds the packet, then immediately invokes ZDOData.
                // Read a copy of the packet. For outgoing data these are the live fields just
                // written by Serialize (dedicated ZDO.cs:867-937). For incoming data the accepted
                // updates have already taken effect (dedicated ZDOMan.cs:1144-1166).
                var read = new ZPackage(packet.GetArray());
                int invalid = read.ReadInt();
                for (int i = 0; i < invalid; i++) read.ReadZDOID();
                int addedBytes = 0, budget = 0;
                bool oversized = false;
                for (ZDOID id = read.ReadZDOID(); !id.IsNone(); id = read.ReadZDOID())
                {
                    read.ReadUShort();
                    uint revision = read.ReadUInt();
                    read.ReadLong();
                    read.ReadVector3();
                    read.ReadPackage();
                    ZDO zdo = ZDOMan.instance.GetZDO(id);
                    if (zdo == null || incoming && zdo.DataRevision != revision) continue;

                    ZDOExtraData.GetData(id, out _, out _, out _, out _, out _, out _, out var arrays, out _);
                    bool isPlayer = id == playerKey;
                    int hold = zdo.GetByteArray(HoldField)?.Length ?? 0;
                    int summary = zdo.GetByteArray(SummaryField)?.Length ?? 0;
                    int fields = (hold > 0 ? 1 : 0) + (summary > 0 ? 1 : 0);
                    if (fields == 0) continue;
                    // ZDODataHelper.cs:57-70, ZPackage.cs:213-223 (a 1- or 2-byte count)
                    // plus an int key and length for every byte-array field.
                    int without = arrays.Count - fields;
                    int sizeDelta = CountBytes(arrays.Count) - CountBytes(without);
                    int summaryBudget = isPlayer ? 19 : 131;
                    if (hold > 0 && hold + 8 > 81 || summary > 0 && summary + 8 > summaryBudget) oversized = true;
                    addedBytes += hold + summary + 8 * fields + sizeDelta;
                    budget += (hold > 0 ? 81 : 0) + (summary > 0 ? summaryBudget : 0);
                    measuredFields += fields;
                }
                if (oversized || addedBytes > budget) overBudget++;
                rounds++;
                ref string bytes = ref (incoming ? ref incomingRounds : ref outgoingRounds);
                bytes += (bytes.Length == 0 ? "" : ",") + packet.Size() + "/" + addedBytes + "/" + budget;
            }

            private static int CountBytes(int items) => items == 0 ? 0 : items < 128 ? 1 : 2;

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (ReferenceEquals(s_server, this)) s_server = null;
                receiveRounds?.Dispose();
                observation?.Dispose();
                Sample?.Dispose();
                foreach (var request in requests) request.Ticket.Cancel();
                if (endpoints == null) return;
                endpoints.Holds.OperationEnded -= HoldEnded;
                foreach (var hold in holds) endpoints.Holds.Release(hold.Id);
                // A successful grant creates a persistent record. Delete it before disposing the scope.
                try
                {
                    if (grants > 0 && !endpoints.Records.Remove(own))
                        throw new InvalidOperationException("cross-service busy record could not be removed from the throwaway world");
                }
                finally { endpoints.Dispose(); }
            }
        }

        private static IDisposable Patch(string name, Type type, string method, string prefix = null,
            string postfix = null, Type[] arguments = null)
        {
            var harmony = new Harmony(ScenarioPlugin.Guid + ".all." + name);
            var target = AccessTools.DeclaredMethod(type, method, arguments) ??
                throw new MissingMethodException(type.Name, method);
            HarmonyMethod Hook(string hook) => hook == null ? null :
                new HarmonyMethod(AccessTools.DeclaredMethod(typeof(CrossServiceScenarios), hook));
            try { harmony.Patch(target, Hook(prefix), Hook(postfix)); }
            catch
            {
                harmony.UnpatchSelf();
                throw;
            }
            return new PatchLifetime(harmony);
        }

        private sealed class PatchLifetime : IDisposable
        {
            private readonly Harmony harmony;
            internal PatchLifetime(Harmony harmony) { this.harmony = harmony; }
            public void Dispose() => harmony.UnpatchSelf();
        }

        // Only accepted data revisions reach Deserialize in RPC_ZDOData
        // (dedicated ZDOMan.cs:1149-1166). The parity sample does no work here besides counting.
        private static void SeeReceive(bool __runOriginal)
        {
            if (__runOriginal && s_server?.Sample is FrameSample sample && !sample.Complete) s_server.Accepted++;
        }

        private static void SeeSend(ZRpc __instance, string __0, object[] __1)
        {
            if (__0 != "ZDOData" || __1.Length != 1 || !(__1[0] is ZPackage packet) || s_server == null) return;
            ObserveRound(__instance, packet, incoming: false);
        }

        private static void SeeIncomingRound(ZRpc __0, ZPackage __1) => ObserveRound(__0, __1, incoming: true);

        private static void ObserveRound(ZRpc rpc, ZPackage packet, bool incoming)
        {
            ServerRun server = s_server;
            if (server == null) return;
            try { server.SeeRound(rpc, packet, incoming); }
            catch (Exception e) { server.Error = $"observing ZDOData failed: {e.GetType().Name}: {e.Message}"; }
        }
    }
}
