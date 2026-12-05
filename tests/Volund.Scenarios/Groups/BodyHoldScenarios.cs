using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Bench.Harness;
using HarmonyLib;
using UnityEngine;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Game;
using Volund.Scenarios.Framework;
using ValheimGame = global::Game;
using Velocity = System.Numerics.Vector3;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.BodyHoldScenarios))]

namespace Volund.Scenarios.Groups
{
    public sealed class BodyHoldScenarios : ScenarioGroup
    {
        private const string Local = "volund.holds.local.";
        private const string Server = "volund.server.holds.";
        private const string DeadlineReached = "Deadline reached";
        private const string FixtureKey = "volund.test.hold-fixture";
        private const string StopKey = "volund.test.hold-stop";
        private const string SpinPrefab = "Stone";
        private const string PauseGaps = "a controllable post-prepare setup timeout, a public service stop, and " +
            "locomotion observations across world exit, reload, or owner handoff";
        private static readonly int NoteKey = "volund.body.hold-note.v1".GetStableHashCode();
        private static readonly Source Source = new Source("volund.test", "hold");
        private static readonly byte[] Contact = Encode(new Vector3(.125f, .25f, 0));
        private static readonly Dictionary<ObjectKey, Trace> Traces = new Dictionary<ObjectKey, Trace>();
        private static readonly Rules HoldRules = new Rules();
        private static BodyHoldScope s_holds;
        private static ServerQuery s_query;
        private static List<Trace> s_serverRequests;
        private static RejoinProbe s_rejoin;
        private static int s_notesAtLoad = -1;
        private static Harmony s_shutdownProbe;
        private static string s_restartFixture;

        public override string Name => "holds";

        public override void Register(Registrar r)
        {
            // Two holds of 4 s and 15 s, each with a rebuild watchdog of its length plus 5 s and an end wait as long.
            Host(r, "rebuild", ctx => Rebuild(ctx, false), 180f);
            Host(r, "expiry", Expiry);
            Host(r, "save-load", ctx => ReloadHost(ctx, false), 180f);
            Host(r, "sleep", Sleep);
            r.Explicit(Local + "pause-locomotion", PauseGaps, PauseLocomotion);
            r.HostOnly(Local + "pause-locomotion", "requires a local creature and follow target");
            Host(r, "loose-spin", LooseSpin);
            // Destroying the Volund plugin ends Volund for every later scenario of the process, and the row's repeat (the
            // plugin destroyed from inside the hold's Step) needs Volund again: two fresh processes, one per half.
            const string unload = "a fresh game process for each half: destroying the Volund plugin leaves no Volund for the " +
                "repeat or any later scenario";
            r.Explicit(Local + "unload-ending", unload, ctx =>
            {
                ctx.Fail("Cannot assert the gate without " + unload);
                return Enumerable.Empty<object>().GetEnumerator();
            });
            r.HostOnly(Local + "unload-ending", "destroys the local Volund plugin");
            r.WithTestOutages(Local + "outage-restart", OutageRestart, 90f);
            r.HostOnly(Local + "outage-restart", "puts the local body-hold service into a test outage");
            r.WithTestOutages(Local + "bodies-outage-faulted", BodiesOutageFaulted, 60f);
            r.HostOnly(Local + "bodies-outage-faulted", "puts the local bodies service into a test outage");
            r.ServerCheck(Server + "re-register", ReRegister, 90f);
            r.ServerCheck(Server + "rebuild-alive", ctx => Rebuild(ctx, true), 180f);
            r.ServerCheck(Server + "from-server", FromServer);
            r.ServerCheck(Server + "relog-payer", RelogPayer, 240f);
            r.ServerCheck(Server + "relog-slots", RelogSlots, 240f);
            r.ServerCheck(Server + "payer-death", PayerDeath, 240f);
            r.ServerCheck(Server + "owner-relog", RelogOwner, 240f);
            MissingServer(r, "slow-payer", "controlled round-trip delay and a public observation of both payment confirmations and replies");
            r.ServerCheck(Server + "restart", ctx => Restart(ctx, false), 240f);
            r.RestartsServer(Server + "restart");
            r.ServerCheck(Server + "note-wire", NoteWire);
            MissingServer(r, "revoke-no-pullback", "a public observation of revocation receipt, acknowledgement, and the rebuilt body's in-flight full terms");
            r.ServerAndHostCheck(Server + "world-load-sweep",
                ctx => HarnessMode.ClientOfServer ? Restart(ctx, true) : ReloadHost(ctx, true), 240f);
            r.RestartsServer(Server + "world-load-sweep");

            r.FixturePrefab(Creatures.Boar);
            r.FixturePrefab("piece_bed02");
            r.FixturePrefab(SpinPrefab);
            s_requests = r.Query("volund-hold", Answer);
            s_query = r.Query("volund-hold-state", State);
            r.RecoverStep(Recover);
            r.RestartCheck(ArmShutdownProbe);
            r.RestartAborted(RemoveShutdownProbe);
            r.EveryFrame("hold reconnect samples", () => s_rejoin?.Sample());
            // ZNet.OnWorldSaveLoaded emits this after both loaders and after prefixes (client ZNet.cs:1991, 2049, 2693;
            // dedicated ZNet.cs:1945, 2007, 2645). Observe before outbound Serialize can also remove stale notes.
            ZNet.HistoricalPlayersLoaded += _ =>
            {
                if (!HarnessMode.ServerSession && !HarnessMode.Boot && !Observe.IsServer) return;
                try { s_notesAtLoad = Records().Count(zdo => Note(zdo) != null); }
                catch (Exception e)
                {
                    s_notesAtLoad = -1;
                    ScenarioPlugin.Log.LogError("Hold load observation failed: " + e);
                }
            };
        }

        private static void Host(Registrar r, string row, Func<TestContext, IEnumerator> run, float timeout = 60f)
        {
            r.Scenario(Local + row, run, timeout);
            r.HostOnly(Local + row, "requires the local world's clock and loaded creatures");
        }

        private static void MissingServer(Registrar r, string row, string missing) =>
            r.Explicit(Server + row, missing, ctx => Missing(ctx, missing));

        private static IEnumerator Missing(TestContext ctx, string missing)
        {
            if (HarnessMode.ClientOfServer) ctx.Fail("Cannot assert the gate without " + missing);
            else ctx.Skip("requires a dedicated server");
            yield break;
        }

        private static BodyHoldScope Holds => s_holds ??= BodyHolds.Register(Source, HoldRules);

        private static byte[] Encode(Vector3 point) => BitConverter.GetBytes(point.x)
            .Concat(BitConverter.GetBytes(point.y)).Concat(BitConverter.GetBytes(point.z)).ToArray();

        private static Vector3 Decode(byte[] bytes) => new Vector3(
            BitConverter.ToSingle(bytes, 0), BitConverter.ToSingle(bytes, 4), BitConverter.ToSingle(bytes, 8));

        private static void Log(string what, Guid id, ObjectKey target) => ScenarioPlugin.Log.LogInfo(
            $"holds {what} real={Time.realtimeSinceStartupAsDouble:R} world={Observe.WorldTime:R} " +
            $"role={Observe.Role ?? "menu"} peer={Peers.Local} hold={id} ZDOID={target}");

        private sealed class Rules : BodyHoldRules
        {
            public override string ServerAdmit(HoldRequest request)
            {
                Log($"admit from={request.From.Peer}/{request.From.ReportedPlayerId}", request.HoldId, request.Target);
                if (Traces.TryGetValue(request.Target, out var trace)) trace.Admissions.Add(request);
                return null;
            }

            public override HoldPrepare OwnerPrepare(HoldRequest request, object body)
            {
                Log("prepare", request.HoldId, request.Target);
                if (!(body is Character creature) || request.Payload.Length != 12)
                    return HoldPrepare.Refuse("Expected a creature and contact point");
                Vector3 point = Decode(request.Payload);
                byte[] data = Encode(creature.transform.InverseTransformPoint(creature.transform.TransformPoint(point)));
                if (Traces.TryGetValue(request.Target, out var trace)) trace.Prepared = data;
                return HoldPrepare.Ready(data);
            }

            public override bool OwnerRestore(HoldSnapshot snapshot, object body)
            {
                Log("restore", snapshot.HoldId, snapshot.Target);
                if (!(body is Character creature) || snapshot.OwnerData.Length != 12 || snapshot.Payload.Length != 12)
                    return false;
                Vector3 ownerPoint = creature.transform.TransformPoint(Decode(snapshot.OwnerData));
                Vector3 expected = creature.transform.TransformPoint(Decode(snapshot.Payload));
                float error = Vector3.Distance(ownerPoint, expected);
                if (Traces.TryGetValue(snapshot.Target, out var trace))
                    trace.Restores.Add((creature, snapshot, error));
                return error <= .1f;
            }

            public override Velocity Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds)
            {
                foreach (HoldSnapshot snapshot in holds)
                {
                    Log("step", snapshot.HoldId, snapshot.Target);
                    if (Traces.TryGetValue(snapshot.Target, out var trace))
                        trace.Writes.Add(new Write(snapshot, trace.Fixture.Body));
                }
                return new Velocity(.1f, 0, 0);
            }
        }

        private sealed class Write
        {
            internal readonly HoldSnapshot Terms;
            internal readonly Character Body;
            internal readonly double Real = Time.realtimeSinceStartupAsDouble;
            internal readonly double Fixed = Time.fixedTimeAsDouble;
            internal readonly double World = ZNet.instance.GetTimeSeconds();
            internal readonly long Utc = DateTime.UtcNow.Ticks;
            internal readonly int Frame = Time.frameCount;

            internal Write(HoldSnapshot terms, Character body) { Terms = terms; Body = body; }
        }

        private sealed class Trace
        {
            internal readonly ObjectKey Key;
            internal readonly Fixture Fixture;
            internal readonly List<HoldRequest> Admissions = new List<HoldRequest>();
            internal readonly List<HoldOutcome> Outcomes = new List<HoldOutcome>();
            internal readonly List<Write> Writes = new List<Write>();
            internal readonly List<(Character Body, HoldSnapshot Terms, float Error)> Restores =
                new List<(Character, HoldSnapshot, float)>();
            internal byte[] Prepared;
            internal int Debits, Refunds;
            internal double DecidedAt;
            internal long DecisionServer;
            internal HoldTicket Ticket;

            internal Trace(ObjectKey key, Fixture fixture = null) { Key = key; Fixture = fixture; }

            internal void Request(double seconds, Action onPay = null)
            {
                Ticket = Holds.Request(Key, Contact, seconds, () =>
                {
                    Debits++;
                    Log("debit", Ticket.Id, Key);
                    onPay?.Invoke();
                    return true;
                }, refund =>
                {
                    Refunds++;
                    Log("refund", refund.HoldId, Key);
                }, outcome =>
                {
                    Outcomes.Add(outcome);
                    if (Outcomes.Count == 1)
                    {
                        DecidedAt = Time.realtimeSinceStartupAsDouble;
                        DecisionServer = ServerPeer();
                    }
                    Log($"{outcome.Kind} reason={outcome.Reason} deadline={outcome.Deadline:R}", outcome.HoldId, Key);
                });
            }

            internal bool Committed => Outcomes.Count > 0 && Outcomes[0].Kind == HoldOutcomeKind.Committed;
            internal double Deadline => Committed ? Outcomes[0].Deadline : double.NaN;
            internal bool Finished => Outcomes.Any(o => o.Kind != HoldOutcomeKind.Committed);
        }

        private sealed class Fixture
        {
            internal readonly string Marker;
            private ObjectKey identity;
            internal readonly Vector3 Position;

            // ZDOMan's constructor resets the user index backing ZDOID (client ZDOMan.cs:194-206,
            // dedicated ZDOMan.cs:190-204; both ZDOID.cs:27-54). Keep the full ID across relog.
            internal ZDOID Id
            {
                get => new ZDOID(identity.User, identity.Id);
                set => identity = new ObjectKey(value.UserID, value.ID);
            }

            internal Fixture(Character body, string marker)
            {
                Marker = marker;
                Id = body.GetComponent<ZNetView>().GetZDO().m_uid;
                Position = body.transform.position;
            }

            // ZNetScene.FindInstance (client ZNetScene.cs:321-346) reads the loaded incarnation of a retained ZDO.
            internal Character Body => ZNetScene.instance?.FindInstance(Id)?.GetComponent<Character>();
            internal ObjectKey Key => Peers.KeyOf(Body);
            internal ZDO Data => ZDOMan.instance?.GetZDO(Id);
        }

        private static byte[] Note(ZDO zdo) => zdo?.GetByteArray(NoteKey, null);

        private static int Size(ZDO zdo)
        {
            // ZDO.Serialize writes the regular transport format on both builds (ZDO.cs:867-931).
            var package = new ZPackage();
            zdo.Serialize(package);
            return package.Size();
        }

        /// <summary>
        /// The object's byte-array fields other than the hold note, as sorted "hash:base64" pairs. The hold path's only
        /// write to a held creature is its note, a byte array (BodyWorld.WriteRecord, ZDO.Set(string, byte[])); the
        /// creature's own fields (velocity, tilt, noise, animator parameters) keep changing with its life and are not the
        /// hold's. Other services write other fields (a lethal hit's string, growth credit), which these rows never cause.
        /// </summary>
        private static string OtherByteArrays(ZDO zdo)
        {
            ZDOExtraData.GetData(zdo.m_uid, out _, out _, out _, out _, out _, out _, out var arrays, out _);
            var pairs = new List<string>();
            for (int i = 0; i < arrays.Count; i++)
                if (arrays[i].Key != NoteKey) pairs.Add(arrays[i].Key.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToBase64String(arrays[i].Value));
            pairs.Sort(StringComparer.Ordinal);
            return string.Join(";", pairs);
        }

        private static IEnumerable<ZDO> Records()
        {
            // Both ZDOMan builds index all loaded records by ID, including unloaded scene objects (ZDOMan.cs:91,
            // LoadChunks:537-546 and Load:641-650). Byte arrays are unsupported by GetAllZDOIDsWithHash.
            var all = Traverse.Create(ZDOMan.instance).Field("m_objectsByID").GetValue<Dictionary<ZDOID, ZDO>>();
            return all?.Values.AsEnumerable() ?? throw new InvalidOperationException("ZDOMan record index unavailable");
        }

        private static ZDO FindFixture(string marker)
        {
            // The fixture marker is a string stored in the world save. Old loaders can reassign object IDs
            // (ZDOMan.cs:605-647; ZDOID.cs:70-74). The marker remains the same.
            return ZDOExtraData.GetAllZDOIDsWithHash(ZDOExtraData.Type.String, FixtureKey.GetStableHashCode())
                .Select(id => ZDOMan.instance.GetZDO(id))
                .SingleOrDefault(zdo => zdo != null && zdo.GetString(FixtureKey) == marker);
        }

        // The walking path excludes swimming, flying and sleeping (Character.cs:1416-1438).
        private static bool Ready(Character body) => body && body.IsOnGround() &&
            CreatureBodies.HandoffReady(body, out _) && CreatureBodies.CanClaim(body, Source);

        private static void Quiet(Character body)
        {
            // BaseAI.OnDisable removes it from AI updates (BaseAI.cs:259-268). Character.UpdateMotion still
            // runs walking for an awake, non-flying, non-swimming body (Character.cs:1416-1438).
            if (body.GetBaseAI() is BaseAI ai) ai.enabled = false;
        }

        private sealed class SettingsRules : BodyHoldRules
        {
            private readonly Component body;
            private readonly Func<HoldPrepare> prepare;
            private readonly Func<Velocity> step;

            internal SettingsRules(Component body, Func<HoldPrepare> prepare, Func<Velocity> step)
            {
                this.body = body;
                this.prepare = prepare;
                this.step = step;
                PauseLocomotion = true;
            }

            public override string ServerAdmit(HoldRequest request) => null;
            public override HoldPrepare OwnerPrepare(HoldRequest request, object candidate) =>
                ReferenceEquals(candidate, body) ? prepare() : HoldPrepare.Refuse("Expected the scenario fixture");
            public override bool OwnerRestore(HoldSnapshot snapshot, object candidate) => ReferenceEquals(candidate, body);
            public override Velocity Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) => step();
        }

        private enum PauseEnd { Refusal, Expiry, Release, Disposal }

        private sealed class FollowProbe
        {
            internal MonsterAI Ai;
            internal GameObject Target;
            internal int Calls;
        }

        private static FollowProbe s_followProbe;

        private static void Followed(BaseAI __instance, GameObject __0)
        {
            if (s_followProbe is FollowProbe probe && __instance == probe.Ai && __0 == probe.Target)
                probe.Calls++;
        }

        private static IEnumerator PauseLocomotion(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;

            // BaseAI.Follow is the native move-to-target branch beyond 3 m (BaseAI.cs:425-436).
            var harmony = new Harmony(ScenarioPlugin.Guid + ".hold-follow");
            scope.Undo("follow observation", () =>
            {
                s_followProbe = null;
                harmony.UnpatchSelf();
            });
            var follow = AccessTools.Method(typeof(BaseAI), "Follow", new[] { typeof(GameObject), typeof(float) });
            if (follow == null)
            {
                ctx.Fail("Cannot observe the creature's native BaseAI.Follow call");
                yield break;
            }
            harmony.Patch(follow, postfix: new HarmonyMethod(typeof(BodyHoldScenarios), nameof(Followed)));
            foreach (PauseEnd end in new[] { PauseEnd.Refusal, PauseEnd.Expiry, PauseEnd.Release, PauseEnd.Disposal })
            {
                yield return PauseRun(ctx, end);
                if (ctx.Failed) break;
                yield return null;
            }
            ctx.Fail("Cannot assert pause recovery without " + PauseGaps);
        }

        private static bool FindFollowLane(TestContext ctx, out Vector3 start, out Vector3 goal)
        {
            // The harness points use ZoneSystem.GetGroundHeight, which rays against terrain (ZoneSystem.cs:2747-2756).
            // Sample the whole lane for grade. The fixture must also demonstrate native progress along it.
            for (int degrees = 0; degrees < 360; degrees += 30)
            {
                start = Creatures.Beside(ctx, 16f, degrees);
                goal = Creatures.Beside(ctx, 25f, degrees);
                float height = start.y;
                bool level = true;
                for (int distance = 17; distance <= 25; distance++)
                {
                    float next = distance == 25 ? goal.y : Creatures.Beside(ctx, distance, degrees).y;
                    if (Mathf.Abs(next - height) > .05f)
                    {
                        level = false;
                        break;
                    }
                    height = next;
                }
                if (level) return true;
            }
            start = goal = default;
            return false;
        }

        private static Vector3 Horizontal(Vector3 value) => new Vector3(value.x, 0f, value.z);

        private static IEnumerator PauseRun(TestContext ctx, PauseEnd end)
        {
            using var scope = Scope.Open(ctx);
            ctx.Log("Pause locomotion ending by " + end);
            if (!FindFollowLane(ctx, out Vector3 start, out Vector3 goal))
            {
                ctx.Fail("Cannot observe native locomotion without a level follow lane near home");
                yield break;
            }
            Character creature = null;
            yield return Creatures.Spawn(ctx, Creatures.Boar, start, body => creature = body);
            if (!creature) yield break;
            // Destroy this run's owned fixture before the next one uses the lane. ZNetView.Destroy
            // delegates to ZNetScene.Destroy, which removes the owned record (ZNetView.cs:222-225;
            // ZNetScene.cs:116-129). The harness still tracks it if the view is lost during the run.
            var view = creature.GetComponent<ZNetView>();
            scope.Undo("remove the follow creature", () =>
            {
                if (view && ZNetScene.instance && view.IsValid() && view.IsOwner()) view.Destroy();
            });

            // Character caches the Rigidbody in Awake and exposes its BaseAI (Character.cs:666, 4309-4312).
            var rigidbody = creature.GetComponent<Rigidbody>();
            if (!rigidbody || !(creature.GetBaseAI() is MonsterAI ai))
            {
                ctx.Fail("The follow fixture needs a Rigidbody and MonsterAI");
                yield break;
            }

            var target = new GameObject("Hold follow target");
            scope.Undo("follow target", () => UnityEngine.Object.Destroy(target));
            target.transform.position = goal;
            var follow = new FollowProbe { Ai = ai, Target = target };
            s_followProbe = follow;
            scope.Undo("follow fixture observation", () => s_followProbe = null);
            // MakeTame clears combat targets. SetFollowTarget stores the object's reference, and the
            // no-combat-target branch calls Follow (MonsterAI.cs:225-231, 482-493, 945-953).
            ai.MakeTame();
            ai.SetFollowTarget(target);
            // BaseAI.OnEnable puts the fixture back in the native AI update list (BaseAI.cs:259-268).
            ai.enabled = true;

            var source = new Source("volund.test", "hold-pause-" + end.ToString().ToLowerInvariant());
            var lowerRank = new Source("volund.test", "hold-pause-observer", priority: -1);
            var key = Peers.KeyOf(creature);
            Vector3 direction = Horizontal(goal - start).normalized;
            Vector3 initial = rigidbody.position;
            // IsOnGround uses recent ground contact or a sleeping Rigidbody (Character.cs:2860-2867).
            bool Following() => follow.Calls != 0 && creature && creature.IsOnGround() &&
                CreatureBodies.HandoffReady(creature, out _) && ai.GetFollowTarget() == target &&
                Vector3.Dot(rigidbody.linearVelocity, direction) > .2f &&
                Vector3.Distance(rigidbody.position, goal) > 3.5f;
            yield return Waits.Until(ctx, () => Following() && CreatureBodies.CanClaim(creature, lowerRank) &&
                Vector3.Dot(rigidbody.position - initial, direction) > .15f, 6, "native locomotion toward the fixed target");
            if (ctx.Failed) yield break;

            const float stillTolerance = .02f;
            Vector3 preparedAt = default;
            bool prepared = false;
            int commands = 0, paymentCalls = 0;
            var outcomes = new List<HoldOutcome>();
            var rules = new SettingsRules(creature, () =>
            {
                if (!Following()) return HoldPrepare.Refuse("Fixture was no longer following at prepare");
                preparedAt = rigidbody.position;
                prepared = true;
                return HoldPrepare.Ready();
            }, () =>
            {
                commands++;
                return Velocity.Zero;
            });
            var holds = scope.Add("pause hold scope", BodyHolds.Register(source, rules));
            // Mutation check: make BodyHoldScope.Pause return true without pausing. Payment sees native velocity.
            var ticket = holds.Request(key, Array.Empty<byte>(), 2, () =>
            {
                paymentCalls++;
                // An enabled zero-velocity command would also stop the fixture. Check payment before the first Step.
                ctx.Assert(prepared && commands == 0 && Vector3.Distance(rigidbody.position, preparedAt) <= stillTolerance &&
                    Horizontal(rigidbody.linearVelocity).magnitude <= .02f,
                    "creature stopped after successful prepare and before payment completed");
                return end != PauseEnd.Refusal;
            }, _ => { }, outcomes.Add);

            int heldSamples = 0;
            float maxDrift = 0f;
            bool requestedEnd = false;
            bool committed = false;
            double deadline = double.PositiveInfinity;
            double limit = Time.realtimeSinceStartupAsDouble + 9;
            while (!ctx.Failed && Time.realtimeSinceStartupAsDouble < limit)
            {
                yield return new WaitForFixedUpdate();
                if (!creature || !CreatureBodies.HandoffReady(creature, out _))
                {
                    ctx.Fail("Lost the locally owned pause fixture while sampling");
                    yield break;
                }
                // A lower-ranked source is refused while the hold's claim is reserved or driving.
                bool claimed = !CreatureBodies.CanClaim(creature, lowerRank);
                if (prepared && claimed)
                {
                    heldSamples++;
                    maxDrift = Mathf.Max(maxDrift, Vector3.Distance(rigidbody.position, preparedAt));
                }
                if (outcomes.Count > 0 && outcomes[0].Kind == HoldOutcomeKind.Committed)
                {
                    committed = true;
                    deadline = outcomes[0].Deadline;
                }
                bool finished = outcomes.Any(o => o.Kind != HoldOutcomeKind.Committed);
                if (committed && !requestedEnd && Observe.WorldTime < deadline && (!claimed || finished))
                    ctx.Fail("The live creature hold stopped before the selected ending");
                if (finished && !claimed) break;
                if (requestedEnd || !committed || commands < 12) continue;
                if (end == PauseEnd.Release)
                {
                    requestedEnd = holds.Release(ticket.Id);
                    ctx.Assert(requestedEnd, "explicit release accepted");
                }
                else if (end == PauseEnd.Disposal)
                {
                    requestedEnd = true;
                    holds.Dispose();
                }
            }

            ctx.Assert(prepared && paymentCalls == 1, "successful prepare followed by one payment attempt");
            ctx.Assert(maxDrift <= stillTolerance,
                $"creature stayed within {stillTolerance} m of prepare across {heldSamples} reserved or driven fixed steps (max {maxDrift:F3} m)");
            if (end == PauseEnd.Refusal)
            {
                ctx.Assert(commands == 0 && outcomes.Count == 1 && outcomes[0].Kind == HoldOutcomeKind.Aborted &&
                    outcomes[0].Reason == "Payment declined or reservation expired", "payment refusal aborted the prepared reservation");
            }
            else
            {
                string expected = end == PauseEnd.Expiry ? DeadlineReached : end == PauseEnd.Release ? "Released" : "Scope closed";
                ctx.Assert(commands >= 12 && heldSamples >= 12 && outcomes.Count == 2 &&
                    outcomes[0].Kind == HoldOutcomeKind.Committed && outcomes[1].Kind == HoldOutcomeKind.Ended &&
                    outcomes[1].Reason == expected, $"the sampled hold committed and ended by {end}");
            }
            if (ctx.Failed) yield break;
            ctx.Assert(CreatureBodies.CanClaim(creature, lowerRank), "reservation or hold released the local claim");

            int calls = follow.Calls;
            Vector3 stopped = rigidbody.position;
            yield return Waits.Until(ctx, () => follow.Calls > calls && Following() &&
                Vector3.Dot(rigidbody.position - stopped, direction) > .15f, 4, "native locomotion resumed toward the same target");
        }

        private static IEnumerator LooseSpin(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;

            // Start in open air to keep the physics solve free of ground contacts while the item rises.
            var go = ctx.SpawnPrefab(SpinPrefab, Creatures.Beside(ctx, 10f) + Vector3.up * 12f);
            if (!go) yield break;
            FixtureScenery.Track(ctx, go, SpinPrefab);
            // ItemDrop caches the prefab's Rigidbody and ZNetView in Awake (ItemDrop.cs:1293-1306).
            var item = go.GetComponent<ItemDrop>();
            var rigidbody = go.GetComponent<Rigidbody>();
            if (!item || !rigidbody)
            {
                ctx.Fail("Dropped stone needs an ItemDrop and Rigidbody");
                yield break;
            }
            var source = new Source("volund.test", "hold-loose-spin");
            var key = Peers.KeyOf(item);
            ctx.Assert(key.IsValid, "Peers.KeyOf resolved the dropped item");
            yield return Waits.Until(ctx, () => LooseBodies.HandoffReady(item, out _) &&
                LooseBodies.CanClaim(item, source), 5, "local item is ready to drive");
            if (ctx.Failed) yield break;
            if (rigidbody.SweepTest(Vector3.up, out _, 5f, QueryTriggerInteraction.Ignore))
            {
                ctx.Fail("The dropped item needs five metres of clear space above it");
                yield break;
            }

            const float upSpeed = 2f;
            int commands = 0, sampled = 0;
            double commandTick = 0;
            bool spunBeforeFirst = false;
            Vector3 before = default;
            float minAdvance = float.PositiveInfinity;
            var outcomes = new List<HoldOutcome>();
            var rules = new SettingsRules(item, () => HoldPrepare.Ready(), () =>
            {
                if (commands == 0) spunBeforeFirst = rigidbody.angularVelocity.sqrMagnitude > .01f;
                before = rigidbody.position;
                commandTick = Time.fixedTimeAsDouble;
                commands++;
                return new Velocity(0, upSpeed, 0);
            }) { SuppressSpinWhileDriven = true };
            var holds = scope.Add("loose spin hold scope", BodyHolds.Register(source, rules));
            // Mutation check: omit StopSpin from BodySubject.FixedStep. The first applied command leaves visible spin.
            rigidbody.angularVelocity = Vector3.up * 6f;
            holds.Request(key, Array.Empty<byte>(), 2, () => true, _ => { }, outcomes.Add);

            int spinningSamples = 0;
            double limit = Time.realtimeSinceStartupAsDouble + 9;
            while (!outcomes.Any(o => o.Kind != HoldOutcomeKind.Committed) && Time.realtimeSinceStartupAsDouble < limit)
            {
                yield return new WaitForFixedUpdate();
                if (commands == sampled) continue;
                if (!rigidbody || commands != sampled + 1 || commandTick != Time.fixedTimeAsDouble)
                {
                    ctx.Fail("Cannot match every loose-body command to its own fixed-step physics sample");
                    yield break;
                }
                sampled++;
                if (!rigidbody.angularVelocity.Equals(Vector3.zero)) spinningSamples++;
                minAdvance = Mathf.Min(minAdvance, Vector3.Dot(rigidbody.position - before, Vector3.up));
            }

            ctx.Assert(outcomes.Count == 2 && outcomes[0].Kind == HoldOutcomeKind.Committed &&
                outcomes[1].Kind == HoldOutcomeKind.Ended && outcomes[1].Reason == DeadlineReached,
                "the dropped item committed once and ran to its deadline with both settings enabled");
            ctx.Assert(spunBeforeFirst, "the dropped item was still spinning just before the first command");
            ctx.Assert(sampled > 1 && sampled == commands && minAdvance > 0f,
                $"item advanced in the commanded direction in all {sampled} sampled command steps");
            ctx.AssertEqual(spinningSamples, 0, "the dropped item had zero angular velocity after every sampled command");
        }

        private static IEnumerator Open(TestContext ctx, Scope scope)
        {
            ctx.Log("Valheim " + global::Version.GetVersionString());
            CheckProcess(ctx);
            if (ctx.Failed) yield break;
            var capture = LogCapture.VolundProblems(scope);
            scope.Undo("check hold diagnostics", () =>
            {
                foreach (string line in capture.Lines.Where(HoldFault))
                    ctx.Fail(line);
            });
            if (HarnessMode.ClientOfServer)
                yield return s_query.Ask(ctx, new[] { "open" }, reply =>
                {
                    if (reply != null) ctx.Log("Dedicated Valheim " + reply.Text("version"));
                });
            else _ = Holds;
            yield return Waits.Until(ctx, () => ServerReady(),
                5, "Volund peer channel is ready");
            if (!ctx.Failed) _ = Holds;
        }

        private static bool HoldFault(string line) => line.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0 ||
            line.IndexOf("body-holds disabled after a fault", StringComparison.OrdinalIgnoreCase) >= 0;

        private static void CheckProcess(TestContext ctx)
        {
            string problem = ProcessProblem();
            if (problem != null) ctx.Fail(problem);
        }

        private static string ProcessProblem()
        {
            if (!Api.GetStatus(ServiceNames.BodyHolds).IsUsable) return "body-holds is unusable";
            if (SelfCheckReport.Read(out var problem) == null) return problem;
            var lines = LogFile.ReadLines();
            if (lines == null) return "cannot read the BepInEx log";
            return lines.FirstOrDefault(line => !ScenarioLine(line) &&
                line.IndexOf("Volund", StringComparison.OrdinalIgnoreCase) >= 0 && HoldFault(line));
        }

        // The harness's own lines carry each scenario's log, and a scenario logs the exceptions it expects (re-register).
        // Only the BepInEx header names the source ("[Info   :Bench harness] ..."); a message quoting it does not count.
        internal static bool ScenarioLine(string line)
        {
            if (line == null || !line.StartsWith("[", StringComparison.Ordinal)) return false;
            int end = line.IndexOf(']');
            return end > 0 && line.Substring(0, end + 1).EndsWith(":Bench harness]", StringComparison.Ordinal);
        }

        private static IEnumerator Spawn(TestContext ctx, Action<Fixture> got, float degrees = 90f, bool survivesSession = false)
        {
            var go = ctx.SpawnPrefab(Creatures.Boar, Creatures.Beside(ctx, 8f, degrees));
            if (!go) yield break;
            var creature = go.GetComponent<Character>();
            var view = go.GetComponent<ZNetView>();
            if (!creature || !view || !view.IsValid() || !view.IsOwner())
            {
                ctx.Fail("spawn did not produce a locally owned creature record");
                yield break;
            }
            // Scene unload drops an owned nonpersistent ZDO (ZNetScene.cs:308-317). Keep this fixture until cleanup.
            ZDO data = view.GetZDO();
            data.Persistent = true;
            string marker = survivesSession ? Guid.NewGuid().ToString("N") : null;
            if (survivesSession) data.Set(FixtureKey, marker);
            else FixtureScenery.Track(ctx, go, Creatures.Boar);
            Quiet(creature);
            yield return Waits.Until(ctx, () => Ready(creature), 5f, "creature is eligible and transform-ready");
            if (ctx.Failed) yield break;
            var fixture = new Fixture(creature, marker);
            if (HarnessMode.ClientOfServer)
            {
                // The client sends newly spawned records on a later object send (client ZDOMan.cs:882-913).
                // Ask the server until it sees this exact record and owner.
                double end = Time.realtimeSinceStartupAsDouble + 5;
                bool known = false;
                do
                {
                    yield return s_query.Ask(ctx, Args("record", fixture.Key), reply =>
                        known = reply?.Long("owner") == Peers.Local && reply.Long("owner") != 0);
                    if (ctx.Failed || known) break;
                    yield return null;
                } while (Time.realtimeSinceStartupAsDouble < end);
                ctx.Assert(known, "server has the spawned creature and sees this client as its owner");
            }
            if (!ctx.Failed) got(fixture);
        }

        private static Trace Watch(Scope scope, Fixture fixture)
        {
            var trace = new Trace(fixture.Key, fixture);
            Traces.Add(trace.Key, trace);
            scope.Undo("hold ticket and callback trace", () =>
            {
                Traces.Remove(trace.Key);
                if (trace.Ticket != null && !trace.Finished) Holds.Release(trace.Ticket.Id);
            });
            return trace;
        }

        private static IEnumerator Committed(TestContext ctx, Trace trace)
        {
            yield return Waits.Until(ctx, () => trace.Outcomes.Count != 0, 5, "requester received a decision");
            ctx.Assert(trace.Committed, "decision is Committed");
        }

        private static void EndedAtDeadline(TestContext ctx, Trace trace)
        {
            ctx.AssertEqual(trace.Debits, 1, "one debit");
            ctx.AssertEqual(trace.Refunds, 0, "no refund");
            ctx.Assert(trace.Outcomes.Select(o => o.Kind).SequenceEqual(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }),
                "exactly Committed then Ended");
            ctx.Assert(trace.Outcomes.All(o => o.HoldId == trace.Ticket.Id), "same hold ID in every outcome");
            if (trace.Outcomes.Count == 2)
            {
                ctx.AssertEqual(trace.Outcomes[1].Reason, DeadlineReached, "end reason");
                ctx.AssertEqual(trace.Outcomes[1].Deadline, trace.Deadline, "unchanged outcome deadline");
            }
        }

        private static void LastWrite(TestContext ctx, Trace trace, double deadline, double allowance = 0)
        {
            ctx.Assert(trace.Writes.Count != 0, "saw a real owner Step callback");
            if (trace.Writes.Count == 0) return;
            double last = trace.Writes.Last().World;
            ctx.Assert(last <= deadline && deadline - last <= Time.fixedDeltaTime + allowance,
                $"last write {last:R} within one fixed step (+{allowance:R}s) of deadline {deadline:R}");
        }

        private static IEnumerator Expiry(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            Fixture fixture = null;
            yield return Spawn(ctx, found => fixture = found);
            if (fixture == null) yield break;
            FreezeTransform(scope, fixture.Body);
            string baseline = OtherByteArrays(fixture.Data);
            var trace = Watch(scope, fixture);
            trace.Request(4);
            yield return Committed(ctx, trace);
            if (ctx.Failed) yield break;
            ctx.Assert(Note(fixture.Data) != null, "a live note was published");
            yield return Waits.Until(ctx, () => Observe.WorldTime >= trace.Deadline, 6, "world clock reached the deadline");
            yield return null;
            LastWrite(ctx, trace, trace.Deadline);
            ctx.Assert(Note(fixture.Data) == null, "raw note absent one frame after the deadline, before Serialize");
            ctx.AssertEqual(Holds.Read(fixture.Key, new List<HoldObservation>()), 0, "no observation after expiry");
            ctx.AssertEqual(OtherByteArrays(fixture.Data), baseline, "no library byte-array field left besides the removed note");
        }

        private static readonly Source OutageSource = new Source("volund.test", "hold-outage");
        private static readonly Source GapSource = new Source("volund.test", "hold-outage-gap");

        private sealed class OutageRules : BodyHoldRules
        {
            internal int Prepares, Restores, Steps;
            public override string ServerAdmit(HoldRequest request) => null;
            public override HoldPrepare OwnerPrepare(HoldRequest request, object body) { Prepares++; return HoldPrepare.Ready(); }
            public override bool OwnerRestore(HoldSnapshot snapshot, object body) { Restores++; return true; }
            public override Velocity Step(BodyFrame frame, float dt, IReadOnlyList<HoldSnapshot> holds) { Steps++; return new Velocity(.1f, 0, 0); }
        }

        private static string Thrown(Action call)
        {
            try { call(); return null; }
            catch (Exception e) { return e.GetType().Name + ": " + e.Message; }
        }

        // docs/body-holds-gates.md, holds.local.bodies-outage-faulted. A body lease ended by an outage of the bodies
        // service reports Faulted, never OwnershipLost: no other owner took the body.
        private static IEnumerator BodiesOutageFaulted(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            Fixture fixture = null;
            yield return Spawn(ctx, found => fixture = found);
            if (fixture == null) yield break;
            MotionEnd? ended = null;
            var lease = CreatureBodies.Claim(fixture.Body, OutageSource, (frame, dt) => System.Numerics.Vector3.Zero, e => ended = e);
            ctx.Assert(lease != null, "the creature is claimed");
            if (lease == null) yield break;
            scope.Undo("release the lease", lease.Dispose);
            ctx.Assert(lease.Activate(), "the lease is active");
            yield return Waits.FixedSteps(2);
            ctx.Assert(lease.IsActive && ended == null, "the lease drives before the outage");
            using (TestOutages.Inject(OutageSource, ServiceNames.Bodies, "holds.local.bodies-outage-faulted"))
            {
                TestOutages.Deliver();
                yield return Waits.FixedSteps(3);
                ctx.Assert(!lease.IsActive, "the lease ended during the outage");
                ctx.AssertEqual(ended?.ToString() ?? "none", nameof(MotionEnd.Faulted), "a bodies outage ends the lease Faulted, not OwnershipLost");
            }
        }

        // docs/body-holds-gates.md, holds.local.outage-restart. The outage stops body holds on this machine as a fault
        // would; once it ends the service starts afresh, as at plugin start: the same source registers again and runs a
        // hold, the scope from before stays closed, LongestConfirmSeconds keeps its value, and a call in the gap between an
        // outage's end and the fresh start gets the documented unavailable exception, never a null reference.
        private static IEnumerator OutageRestart(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            // Every scope from before the outage closes with it, the group's shared one too: later rows register it again.
            scope.Undo("register the shared hold scope again after the outage", () => s_holds = null);
            Fixture fixture = null;
            yield return Spawn(ctx, found => fixture = found);
            if (fixture == null) yield break;
            var before = new OutageRules { ConfirmSeconds = 3 };
            var old = BodyHolds.Register(OutageSource, before);
            scope.Undo("outage scope from before", old.Dispose);
            double longest = BodyHolds.LongestConfirmSeconds;
            ctx.Assert(longest >= 3, "LongestConfirmSeconds counts the scope from before");

            var refused = new List<HoldOutcome>();
            int debits = 0, refunds = 0;
            using (TestOutages.Inject(OutageSource, ServiceNames.BodyHolds, "holds.local.outage-restart"))
            {
                TestOutages.Deliver();
                ctx.Assert(!Api.IsUsable(ServiceNames.BodyHolds), "body holds unusable during the outage");
                string during = Thrown(() => BodyHolds.Register(GapSource, new OutageRules()));
                ctx.Assert(during != null && during.StartsWith(nameof(ServiceUnavailableException)),
                    "Register during the outage throws ServiceUnavailableException: " + (during ?? "nothing thrown"));
                old.Request(fixture.Key, Contact, 2, () => { debits++; return true; }, _ => refunds++, refused.Add);
                ctx.Assert(refused.Count == 1 && refused[0].Kind == HoldOutcomeKind.Aborted, "a request during the outage is Aborted at once");
                // A Volund update runs during the outage and closes the service.
                yield return null;
                yield return null;
            }
            ctx.Assert(Api.IsUsable(ServiceNames.BodyHolds), "body holds usable once the handle is disposed");
            ctx.Assert(BodyHolds.LongestConfirmSeconds >= longest, "LongestConfirmSeconds never decreases across the restart");
            ctx.Assert(!BodyHolds.IsClosing(OutageSource), "nothing of the scope from before is closing in the fresh service");
            BodyHoldScope fresh = null;
            var after = new OutageRules();
            string again = Thrown(() => fresh = BodyHolds.Register(OutageSource, after));
            ctx.Assert(again == null, "the same source registers again at once after the outage: " + (again ?? "ok"));
            if (fresh == null) yield break;
            scope.Undo("outage scope after", fresh.Dispose);

            old.Request(fixture.Key, Contact, 2, () => { debits++; return true; }, _ => refunds++, refused.Add);
            ctx.Assert(refused.Count == 2 && refused[1].Kind == HoldOutcomeKind.Aborted, "the scope from before stays closed");
            var outcomes = new List<HoldOutcome>();
            fresh.Request(fixture.Key, Contact, 2, () => { debits++; return true; }, _ => refunds++, outcomes.Add);
            yield return Waits.Until(ctx, () => outcomes.Count == 2, 8, "the fresh scope's hold commits and ends");
            ctx.Assert(outcomes.Select(o => o.Kind).SequenceEqual(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }),
                "exactly Committed then Ended");
            if (outcomes.Count == 2) ctx.AssertEqual(outcomes[1].Reason, DeadlineReached, "end reason");
            ctx.AssertEqual((debits, refunds), (1, 0), "one debit, for the fresh hold, and no refund");
            ctx.Assert(after.Steps > 0, "the fresh scope drove the body");
            ctx.AssertEqual(before.Steps + before.Prepares + before.Restores, 0, "the scope from before never prepared, restored or drove");

            // An outage that ends before any Volund update ran: until the next update the entry says unavailable.
            TestOutages.Inject(OutageSource, ServiceNames.BodyHolds, "holds.local.outage-restart, ended at once").Dispose();
            ctx.Assert(Api.IsUsable(ServiceNames.BodyHolds), "usable again");
            string gap = Thrown(() => BodyHolds.Register(GapSource, new OutageRules()).Dispose());
            ctx.Assert(gap != null && gap.StartsWith(nameof(ServiceUnavailableException)),
                "Register before the next update throws ServiceUnavailableException, never a null reference: " + (gap ?? "nothing thrown"));
            yield return null;
            yield return null;
            string next = Thrown(() => BodyHolds.Register(GapSource, new OutageRules()).Dispose());
            ctx.Assert(next == null, "Register after the next update succeeds: " + (next ?? "ok"));
        }

        // docs/body-holds-gates.md, server.holds.re-register. A scope disposed while its committed hold is still open stays
        // closing until the server answers the release; meanwhile registering the same source is refused with a message
        // that says so, and afterwards it succeeds.
        private static IEnumerator ReRegister(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            Fixture fixture = null;
            yield return Spawn(ctx, found => fixture = found);
            if (fixture == null) yield break;
            var trace = Watch(scope, fixture);
            const double seconds = 4;
            trace.Request(seconds);
            yield return Committed(ctx, trace);
            if (ctx.Failed) yield break;

            var closing = s_holds;
            s_holds = null;
            closing.Dispose();
            double disposed = Time.realtimeSinceStartupAsDouble;
            ctx.Assert(BodyHolds.IsClosing(Source), "IsClosing is true right after the dispose");
            string refused = Thrown(() => BodyHolds.Register(Source, HoldRules));
            ctx.Log("register while closing: " + (refused ?? "nothing thrown"));
            ctx.Assert(refused != null && refused.StartsWith(nameof(ArgumentException)) &&
                refused.Contains("A body hold scope for volund.test/hold was disposed and is still closing; " +
                    "register again once BodyHolds.IsClosing(source) is false."), "register while closing is refused with the closing message");
            // A committed ticket closes when the server answers its release, and at the latest the seconds it had left at
            // commit plus C (S + C), however the server answers.
            double bound = seconds + 2;
            yield return Waits.Until(ctx, () => !BodyHolds.IsClosing(Source), (float)bound, "the disposed scope finished closing");
            if (ctx.Failed) yield break;
            ctx.Log($"closed {Time.realtimeSinceStartupAsDouble - disposed:R}s after the dispose (bound {bound:R}s, round trip {RoundTripSeconds():R}s)");
            string again = Thrown(() => { var registered = Holds; });
            ctx.Assert(again == null, "the same source registers once IsClosing is false: " + (again ?? "ok"));
            ctx.AssertEqual(trace.Debits, 1, "one debit");
            ctx.AssertEqual(trace.Refunds, 0, "no refund");
            ctx.Assert(trace.Outcomes.Select(o => o.Kind).SequenceEqual(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }),
                "exactly Committed then Ended");
        }

        private static IEnumerator Sleep(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            Fixture fixture = null;
            yield return Spawn(ctx, found => fixture = found);
            if (fixture == null) yield break;

            var bedObject = ctx.SpawnPrefab("piece_bed02", Creatures.Beside(ctx, 4f));
            if (!bedObject) yield break;
            FixtureScenery.Track(ctx, bedObject, "piece_bed02");
            var bed = bedObject.GetComponent<Bed>();
            if (!bed || !bed.m_spawnPoint)
            {
                ctx.Fail("bed prefab has no sleep attachment");
                yield break;
            }
            var player = ctx.Player;
            var net = ZNet.instance;
            double before = net.GetTimeSeconds();
            double real = Time.realtimeSinceStartupAsDouble;
            // The harness locks mid-morning. Sleep uses the smoothed fraction and actual net clock
            // (EnvMan.cs:353-361, 955-1001; Game.cs:945-983). Restore time and the last-sleep cooldown.
            var game = Traverse.Create(ValheimGame.instance);
            var sleepCooldown = game.Field("m_lastSleepTime");
            var gameSleeping = game.Field("m_sleeping");
            var skip = Traverse.Create(EnvMan.instance).Field("m_skipTime");
            double savedCooldown = sleepCooldown.GetValue<double>();
            bool savedSleeping = gameSleeping.GetValue<bool>();
            bool savedSkip = skip.GetValue<bool>();
            scope.Undo("sleep time, cooldown and attachment", () =>
            {
                if (player && player.InBed())
                {
                    player.SetSleeping(false);
                    player.AttachStop();
                }
                sleepCooldown.SetValue(savedCooldown);
                gameSleeping.SetValue(savedSleeping);
                skip.SetValue(savedSkip);
                ctx.SetTimeOfDay(.375f);
                // SetWorldTime throws with no hosted world: the world this scenario moved is gone, nothing to put back.
                if (net && ZNet.instance == net) ctx.SetWorldTime(before + (Time.realtimeSinceStartupAsDouble - real));
            });
            var env = EnvMan.instance;
            double day = env.m_dayLengthSec;
            ctx.SetWorldTime((env.GetDay() + 1.9) * day);
            ctx.SetTimeOfDay(.9f);
            // The harness's plans are a bounded buffer and their ids restart with each world: a new plan is one past the
            // last record's cursor, in this world.
            long planned = SkipPlanCursor();

            var trace = Watch(scope, fixture);
            trace.Request(30);
            yield return Committed(ctx, trace);
            if (ctx.Failed) yield break;
            // Bed.Interact ends in this same attachment after its shelter/spawn checks (Bed.cs:63-110).
            // Attach directly so the fixture needs no edits to the player's saved spawn point.
            player.AttachStart(bed.m_spawnPoint, bedObject, false, true, false, "attach_bed", new Vector3(0, .5f, 0));
            TimeObservations.SkipPlan plan = default;
            yield return Waits.Until(ctx, () => NewSkipPlan(planned, out plan), 5, "the game began a sleep skip");
            if (ctx.Failed) yield break;
            ctx.Assert(plan.OriginalRan && plan.Target > trace.Deadline, "the game planned a skip past the deadline");
            yield return Waits.Until(ctx, () => Observe.WorldTime >= trace.Deadline, 10, "sleep crossed the hold deadline");
            int crossing = Time.frameCount;
            yield return Waits.Until(ctx, () => trace.Finished && !env.IsTimeSkipping(), 20, "hold ended and the native sleep skip finished");
            int writes = trace.Writes.Count;
            yield return Waits.Never(ctx, () => trace.Writes.Count != writes || trace.Restores.Count != 0, 2,
                "no later Step or OwnerRestore for the hold");
            ctx.Assert(trace.Writes.Count > 0 && trace.Writes.All(w => w.Frame <= crossing && w.World < trace.Deadline),
                "no write at or after the skipped deadline");
            EndedAtDeadline(ctx, trace);
            ctx.AssertEqual(Holds.Read(fixture.Key, new List<HoldObservation>()), 0, "no observation after sleep");
        }

        private static long SkipPlanCursor()
        {
            var plans = TimeObservations.SkipPlans();
            return plans.Length == 0 ? 0 : plans[plans.Length - 1].Seq;
        }

        /// <summary>The first skip plan of this world recorded after <paramref name="cursor"/>.</summary>
        private static bool NewSkipPlan(long cursor, out TimeObservations.SkipPlan plan)
        {
            int generation = TimeObservations.CurrentGeneration;
            foreach (var p in TimeObservations.SkipPlans())
                if (p.Seq > cursor && p.Generation == generation) { plan = p; return true; }
            plan = default;
            return false;
        }

        private static IEnumerator Rebuild(TestContext ctx, bool dedicated)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            var unobservable = new List<string>();
            foreach (int seconds in new[] { 4, 15 })
            {
                using var attempt = Scope.Open(ctx);
                Fixture fixture = null;
                yield return Spawn(ctx, got => fixture = got, seconds == 4 ? 90 : 270);
                if (fixture == null) yield break;
                var trace = Watch(attempt, fixture);
                Character original = fixture.Body;
                trace.Request(seconds);
                yield return Committed(ctx, trace);
                if (ctx.Failed) yield break;
                yield return Waits.Until(ctx, () => trace.Writes.Count > 0, 1, "original instance wrote");
                if (ctx.Failed) yield break;
                HoldSnapshot originalTerms = trace.Writes[0].Terms;
                yield return Unload(ctx, fixture);
                if (ctx.Failed) yield break;
                if (Observe.WorldTime >= trace.Deadline)
                {
                    // The trip outlasted the hold: nothing is left to restore, which says nothing about restoring.
                    unobservable.Add($"{seconds} s hold: back at world {Observe.WorldTime:F3} after its deadline {trace.Deadline:F3}");
                    ctx.Log($"not observable: {unobservable[unobservable.Count - 1]}");
                    continue;
                }

                // ZSyncTransform.Awake seeds m_wasOwner from the ZDO, and OwnerSync updates it
                // when acquiring the transform (ZSyncTransform.cs:73-89, 123-158).
                if (Observe.WorldTime == null)
                {
                    ctx.Fail("this machine has no world clock reading, so the hold's deadline cannot be compared");
                    yield break;
                }
                Character rebuilt = null;
                bool ready = false;
                double returned = Time.realtimeSinceStartupAsDouble, rebuiltAt = double.NaN;
                // Ends on readiness or on the hold running out; only neither within the limit is a failure. The scene
                // rebuilds the area's whole backlog in a bounded number per tick (ZNetScene.cs:197-239, 349-357), so the
                // rebuild has no fixed bound of its own: the hold's world-time deadline ends the wait. The real-time limit
                // is only a watchdog, kept above the hold's length since world time moves in fixed steps and corrections.
                yield return Waits.Until(ctx, () =>
                {
                    rebuilt = fixture.Body;
                    if (rebuilt && !ReferenceEquals(rebuilt, original))
                    {
                        if (double.IsNaN(rebuiltAt))
                        {
                            rebuiltAt = Time.realtimeSinceStartupAsDouble;
                            ctx.Log(FormattableString.Invariant($"{seconds} s hold: new incarnation {rebuiltAt - returned:0.###} s after the return"));
                        }
                        Quiet(rebuilt);
                        ready = CreatureBodies.HandoffReady(rebuilt, out _);
                    }
                    return ready || !(Observe.WorldTime < trace.Deadline);
                }, seconds + 5, "the new incarnation is ready and locally owned, or the hold ran out");
                if (double.IsNaN(rebuiltAt)) ctx.Log($"{seconds} s hold: no new incarnation before the wait ended");
                double readyAt = Time.realtimeSinceStartupAsDouble;
                // On a server the owner asks for the full terms only in reply to a renewal, sent every resend interval; one
                // that lands before the rebuilt body exists is ignored. The guide sizes one rebuild at one resend interval
                // plus ceil(N / 50) s plus transit and local updates; a fixed step covers the first write.
                double roundTrip = dedicated ? RoundTripSeconds() : 0;
                if (double.IsNaN(roundTrip))
                {
                    ctx.Fail("no round-trip reading from the server connection, so the rebuilt write's bound cannot be set");
                    yield break;
                }
                double allowed = dedicated
                    ? HoldRules.ResendSeconds + Math.Ceiling(1 / 50.0) + roundTrip + Time.fixedDeltaTime
                    : .5 + Time.unscaledDeltaTime;
                if (ctx.Failed) yield break;
                // A clock that vanished during the wait also ends it; that is neither readiness nor the hold running out.
                if (Observe.WorldTime == null)
                {
                    ctx.Fail("the world clock reading disappeared while waiting for the rebuilt creature");
                    yield break;
                }
                if (!ready)
                {
                    unobservable.Add($"{seconds} s hold: ran out at world {Observe.WorldTime:F3} (deadline {trace.Deadline:F3}) before the rebuilt creature was ready");
                    ctx.Log($"not observable: {unobservable[unobservable.Count - 1]}");
                    continue;
                }
                // The restore is observable only if the hold still has the time the bound allows, plus a fixed step to write.
                double now = Observe.WorldTime ?? double.NaN;
                double left = trace.Deadline - now, needed = allowed + Time.fixedDeltaTime;
                if (!(left >= needed))
                {
                    unobservable.Add($"{seconds} s hold: ready with {left:F3} s left (world {now:F3}, deadline " +
                        $"{trace.Deadline:F3}), {needed:F3} s needed to see the first rebuilt write");
                    ctx.Log($"not observable: {unobservable[unobservable.Count - 1]}");
                    continue;
                }
                ctx.Log($"rebuilt {seconds} s hold ready with {left:F3} s left; first write allowed within {allowed:F3} s");
                // Wait past the bound, so a late write is measured and reported against it rather than timing out.
                yield return Waits.Until(ctx, () => trace.Writes.Any(w => ReferenceEquals(w.Body, rebuilt)), (float)Math.Max(2, allowed + 1),
                    "a write on the rebuilt incarnation");
                if (ctx.Failed) yield break;
                var first = trace.Writes.First(w => ReferenceEquals(w.Body, rebuilt));
                double delay = first.Real - readyAt;
                ctx.Log(FormattableString.Invariant($"{seconds} s hold: first rebuilt write {delay:0.###} s after readiness (allowed {allowed:0.###} s)"));
                ctx.Assert(delay <= allowed,
                    FormattableString.Invariant($"{seconds} s hold: first rebuilt write {delay:0.###} s after readiness, within {allowed:0.###} s"));

                yield return Waits.Until(ctx, () => trace.Finished && Observe.WorldTime >= trace.Deadline, seconds + 5,
                    "ticket ended and owner's clock reached the deadline");
                yield return Waits.FixedSteps(2);
                ctx.AssertEqual(trace.Restores.Count, 1, "OwnerRestore ran once");
                if (trace.Restores.Count == 1)
                {
                    var restore = trace.Restores[0];
                    ctx.Assert(ReferenceEquals(restore.Body, rebuilt), "OwnerRestore ran on the rebuilt creature");
                    ctx.AssertEqual(restore.Terms.HoldId, originalTerms.HoldId, "original hold ID restored");
                    ctx.AssertEqual(restore.Terms.Start, originalTerms.Start, "original start restored");
                    ctx.AssertEqual(restore.Terms.Deadline, originalTerms.Deadline, "original deadline restored");
                    ctx.Assert(restore.Terms.Payload.SequenceEqual(Contact), "original payload restored");
                    ctx.Assert(trace.Prepared != null && restore.Terms.OwnerData.SequenceEqual(trace.Prepared),
                        "original preparation bytes restored");
                    ctx.Assert(restore.Error <= .1f, "restored contact is within 0.1 m");
                }

                ctx.Assert(trace.Writes.All(w => w.Terms.HoldId == trace.Ticket.Id), "all writes used the original hold ID");
                if (dedicated) AssertConsecutiveWrites(ctx, trace.Writes.Where(w => ReferenceEquals(w.Body, rebuilt)));
                LastWrite(ctx, trace, trace.Deadline, dedicated ? .001 : 0);
                EndedAtDeadline(ctx, trace);
                if (ctx.Failed) yield break;
            }
            if (dedicated) yield return s_query.Ask(ctx, new[] { "diagnostics" }, _ => { });
            // A variant the trip made unobservable is not a pass: report it as such, with its figures.
            if (!ctx.Failed && unobservable.Count > 0) ctx.Skip("not observable: " + string.Join("; ", unobservable));
        }

        private static IEnumerator Unload(TestContext ctx, Fixture fixture)
        {
            var player = ctx.Player;
            var net = ZNet.instance;
            var body = player.GetComponent<Rigidbody>();
            Vector3 position = player.transform.position;
            Vector3 reference = net.GetReferencePosition();
            Vector3 velocity = body.linearVelocity;
            Vector3 spin = body.angularVelocity;
            bool gravity = body.useGravity;
            // The load set follows the local player's reference position (Player.cs:1663,
            // ZNetScene.cs:349-367). Move past the near and distant sets, then return as
            // soon as the scene removes the instance. No need to wait for a distant landing.
            float distance = (net.GetSyncedSimulationDistance().TotalSimulationDistance + 2) * ZoneSystem.instance.m_zoneSize;
            try
            {
                Vector3 away = position + new Vector3(distance, 10, 0);
                body.useGravity = false;
                body.linearVelocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
                body.position = player.transform.position = away;
                net.SetReferencePosition(away);
                Physics.SyncTransforms();
                yield return Waits.Until(ctx, () => !fixture.Body && fixture.Data != null, 1f,
                    "original creature unloaded and its persistent ZDO survived");
            }
            finally
            {
                if (player && net && body)
                {
                    body.position = player.transform.position = position;
                    body.linearVelocity = velocity;
                    body.angularVelocity = spin;
                    body.useGravity = gravity;
                    net.SetReferencePosition(reference);
                    // Character.m_maxAirAltitude is protected (Character.cs:432); reset it so landing takes no fall damage.
                    MaxAirAltitude?.SetValue(player, position.y);
                    Physics.SyncTransforms();
                }
            }
        }

        private static readonly System.Reflection.FieldInfo MaxAirAltitude = AccessTools.Field(typeof(Character), "m_maxAirAltitude");

        private static void AssertConsecutiveWrites(TestContext ctx, IEnumerable<Write> writes)
        {
            var times = writes.Select(w => w.Fixed).ToArray();
            ctx.Assert(times.Length > 1 && times.Skip(1).Select((now, i) => now - times[i])
                .All(delta => Math.Abs(delta - Time.fixedDeltaTime) < .000001),
                "wrote exactly once on each fixed step after rebuilding");
        }

        // The connected client's ready peer is the server (client ZNet.cs:2870-2895,
        // dedicated ZNet.cs:2784-2809). A host routes to its own local peer.
        private static long ServerPeer() => Observe.IsServer ? Peers.Local : ZNet.instance?.GetServerPeer()?.m_uid ?? 0;

        private static bool ServerReady()
        {
            long server = ServerPeer();
            return server != 0 && (Observe.IsServer || Peers.Ready.Contains(server));
        }

        private static double RoundTripSeconds()
        {
            // ISocket.GetConnectionQuality reports the connection's ping in milliseconds
            // (client ISocket.cs:27, ZSteamSocket.GetConnectionQuality).
            var socket = ZNet.instance.GetServerRPC()?.GetSocket();
            if (socket == null) return double.NaN;
            socket.GetConnectionQuality(out _, out _, out int ping, out _, out _);
            return ping >= 0 ? ping / 1000.0 : double.NaN;
        }

        private static string[] Args(string verb, ObjectKey key) => new[]
        {
            verb, key.User.ToString(CultureInfo.InvariantCulture), key.Id.ToString(CultureInfo.InvariantCulture)
        };

        private static bool ReadKey(string[] args, int offset, out ObjectKey key)
        {
            key = default;
            if (offset + 1 >= args.Length || !long.TryParse(args[offset], out long user) ||
                !uint.TryParse(args[offset + 1], out uint id)) return false;
            key = new ObjectKey(user, id);
            return key.IsValid;
        }

        private static ZDO Record(ObjectKey key) => ZDOMan.instance.GetZDO(new ZDOID(key.User, key.Id));

        private static string State(long sender, string[] args, ServerAnswer answer)
        {
            if (args.Length == 1 && args[0] == "diagnostics") return ProcessProblem();
            if (args.Length == 1 && args[0] == "identity")
            {
                bool known = Peers.TryIdentify(sender, out var who);
                answer.Put("known", known).Put("player", known ? who.ReportedPlayerId : 0L).Put("peer", known ? who.Peer : 0L)
                    .Put("charUser", known ? who.ReportedCharacter.User : 0L).Put("charId", known ? (long)who.ReportedCharacter.Id : 0L);
                return null;
            }
            if (args.Length == 1 && args[0] == "open")
            {
                string problem = ProcessProblem();
                if (problem != null) return problem;
                _ = Holds;
                answer.Put("version", global::Version.GetVersionString());
                return null;
            }
            if (args.Length == 2 && args[0] == "loaded")
            {
                var record = FindFixture(args[1]);
                if (record == null) return "persistent hold fixture did not survive the load";
                answer.Put("user", record.m_uid.UserID).Put("id", (long)record.m_uid.ID)
                    .Put("hasNote", Note(record) != null).Put("notesAtLoad", s_notesAtLoad)
                    .Put("stopTicks", record.GetLong(StopKey)).Put("savedLiveNote", record.GetBool(StopKey + ".live"));
                return ProcessProblem();
            }
            if (args.Length >= 3 && args[0] == "admission")
                return ReadKey(args, 1, out var sampled) ? AdmissionState(sender, sampled, args.Skip(3).ToArray(), answer)
                    : "usage: admission <user> <id> <hold>...";
            if (args.Length != 3 || (args[0] != "record" && args[0] != "wire") || !ReadKey(args, 1, out var key))
                return "usage: open | diagnostics | loaded <fixture> | record/wire <user> <id>";
            ZDO data = Record(key);
            answer.Put("owner", data?.GetOwner() ?? 0);
            if (data == null) return null;
            answer.Put("hasNote", Note(data) != null).Put("revision", (long)data.DataRevision);
            if (args[0] == "wire")
            {
                var package = new ZPackage();
                data.Serialize(package);
                answer.Put("size", package.Size());

                // ZDOExtraData.RemoveByteArray and Set edit only the field store, without
                // marking the object dirty (both builds, ZDOExtraData.cs:214-217, 419-422).
                // Restore synchronously so no outbound update can see this comparison edit.
                byte[] note = Note(data);
                if (note != null) ZDOExtraData.RemoveByteArray(data.m_uid, NoteKey);
                try
                {
                    var without = new ZPackage();
                    data.Serialize(without);
                    answer.Put("withoutSize", without.Size()).Put("otherArrays", OtherByteArrays(data));
                }
                finally
                {
                    if (note != null) ZDOExtraData.Set(data.m_uid, NoteKey, note);
                }
            }
            return null;
        }

        private sealed class ServerTickets : IDisposable
        {
            private readonly List<Trace> traces;
            internal ServerTickets(List<Trace> traces) => this.traces = traces;

            public void Dispose()
            {
                foreach (var trace in traces)
                {
                    Traces.Remove(trace.Key);
                    if (trace.Ticket != null && !trace.Finished) Holds.Release(trace.Ticket.Id);
                }
                if (ReferenceEquals(s_serverRequests, traces)) s_serverRequests = null;
            }
        }

        private static string Answer(long sender, string[] args, ServerAnswer answer)
        {
            if (args.Length == 0) return "missing hold command";
            switch (args[0])
            {
                case "start":
                    if (args.Length != 11 || s_serverRequests != null) return "expected five new server-request targets";
                    var traces = new List<Trace>();
                    for (int i = 1; i < args.Length; i += 2)
                    {
                        if (!ReadKey(args, i, out var key) || Record(key)?.GetOwner() != sender ||
                            traces.Any(trace => trace.Key == key)) return "every target must be distinct and owned by the asking client";
                        traces.Add(new Trace(key));
                    }
                    s_serverRequests = traces;
                    answer.Put("fixture", ServerFixtures.Hold("dedicated hold requests", new ServerTickets(traces)));
                    foreach (var trace in traces) Traces.Add(trace.Key, trace);
                    foreach (var trace in traces.Take(4)) trace.Request(8);
                    break;
                case "fifth":
                    if (s_serverRequests == null || s_serverRequests.Take(4).Any(trace => !trace.Committed || trace.Finished))
                        return "four committed server holds must still be live";
                    if (s_serverRequests[4].Ticket != null) return "fifth request already sent";
                    s_serverRequests[4].Request(8);
                    break;
                case "result":
                    if (s_serverRequests == null) return "no server tickets";
                    answer.Put("local", Peers.Local);
                    for (int i = 0; i < s_serverRequests.Count; i++)
                    {
                        Trace trace = s_serverRequests[i];
                        string n = i.ToString(CultureInfo.InvariantCulture);
                        answer.Put("id" + n, trace.Ticket?.Id.ToString())
                            .Put("debits" + n, trace.Debits).Put("refunds" + n, trace.Refunds)
                            .Put("admissions" + n, trace.Admissions.Count)
                            .Put("from" + n, trace.Admissions.FirstOrDefault()?.From.Peer ?? 0)
                            .Put("player" + n, trace.Admissions.FirstOrDefault()?.From.ReportedPlayerId ?? -1)
                            .Put("outcomes" + n, string.Join(",", trace.Outcomes.Select(o => o.Kind)))
                            .Put("deadline" + n, trace.Committed ? trace.Deadline : 0)
                            .Put("reason" + n, trace.Outcomes.LastOrDefault().Reason);
                    }
                    break;
                case "clean":
                    return CleanFixtures(args.Length == 2 ? args[1] : null, answer);
                default: return "unknown hold command";
            }
            return null;
        }

        private static IEnumerator FromServer(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            var traces = new List<Trace>();
            for (int i = 0; i < 5; i++)
            {
                Fixture fixture = null;
                yield return Spawn(ctx, got => fixture = got, i * 72);
                if (fixture == null) yield break;
                traces.Add(Watch(scope, fixture));
            }

            // A dedicated server can address the owner's ZDO without a Character (dedicated Game.cs:667-675).
            var args = new[] { "start" }.Concat(traces.SelectMany(t => Args("", t.Key).Skip(1))).ToArray();
            ServerReply began = null;
            yield return RequestQuery(ctx, args, reply => began = reply);
            if (began == null) yield break;
            string registration = began.Text("fixture");
            ServerReply state = null;
            yield return UntilServer(ctx, reply => Enumerable.Range(0, 4).All(i => reply.Text("outcomes" + i) == "Committed"),
                5, "four server-requested holds committed", reply => state = reply);
            if (!ctx.Failed)
                yield return RequestQuery(ctx, new[] { "fifth" }, _ => { });
            if (!ctx.Failed)
                yield return UntilServer(ctx, reply => Enumerable.Range(0, 4).All(i => reply.Text("outcomes" + i).Contains("Ended")) &&
                    reply.Text("outcomes4").Length > 0, 12, "all four holds ended and the fifth decided", reply => state = reply);
            if (state != null && !ctx.Failed)
            {
                long? local = state.Long("local");
                ctx.Assert(local.HasValue && local.Value != 0, "server has a peer ID");
                for (int i = 0; i < 4; i++)
                {
                    ctx.AssertEqual(state.Long("admissions" + i), (long?)1, $"request {i + 1} reached ServerAdmit once");
                    ctx.AssertEqual(state.Long("from" + i), local, $"request {i + 1} comes from the local server peer");
                    ctx.AssertEqual(state.Long("player" + i), (long?)0, $"request {i + 1} reports player ID zero");
                    ctx.AssertEqual(state.Long("debits" + i), (long?)1, $"request {i + 1} debited on server once");
                    ctx.AssertEqual(state.Long("refunds" + i), (long?)0, $"request {i + 1} never refunded");
                    ctx.AssertEqual(state.Text("outcomes" + i), "Committed,Ended", $"request {i + 1} committed then ended");
                    ctx.AssertEqual(state.Text("reason" + i), DeadlineReached, $"request {i + 1} ended at its deadline");
                    string id = state.Text("id" + i);
                    ctx.Assert(traces[i].Writes.All(w => w.Terms.HoldId.ToString() == id), "client drove the server's ticket");
                    AssertConsecutiveWrites(ctx, traces[i].Writes);
                    LastWrite(ctx, traces[i], state.Double("deadline" + i) ?? double.NaN, .001);
                }
                ctx.AssertEqual(state.Text("outcomes4"), "Aborted", "fifth request aborted");
                ctx.AssertEqual(state.Text("reason4"), "Invalid request, occupied body or capacity reached", "capacity refusal");
                ctx.AssertEqual(state.Long("debits4"), (long?)0, "fifth request refused before payment");
            }
            yield return ServerFixtures.Release(ctx, registration);
            yield return s_query.Ask(ctx, new[] { "diagnostics" }, _ => { });
        }

        private static ServerQuery s_requests;
        private static IEnumerator RequestQuery(TestContext ctx, string[] args, Action<ServerReply> got) =>
            s_requests.Ask(ctx, args, got);

        private static IEnumerator UntilServer(TestContext ctx, Func<ServerReply, bool> condition,
            double timeout, string description, Action<ServerReply> got)
        {
            double end = Time.realtimeSinceStartupAsDouble + timeout;
            do
            {
                ServerReply reply = null;
                yield return RequestQuery(ctx, new[] { "result" }, value => reply = value);
                if (reply == null) yield break;
                if (condition(reply))
                {
                    got(reply);
                    yield break;
                }
                yield return null;
            } while (Time.realtimeSinceStartupAsDouble < end);
            ctx.Fail(description + " was not observed");
        }

        private static void FreezeTransform(Scope scope, Character body)
        {
            // Leave unrelated transform fields as they were at the readiness check. Disabling the sync
            // component removes it from its update list (ZSyncTransform.cs:91-100), while Character still
            // reaches its walking callback (Character.cs:1416-1438).
            var sync = body.GetComponent<ZSyncTransform>();
            bool enabled = sync.enabled;
            sync.enabled = false;
            scope.Undo("fixture transform updates", () => { if (sync) sync.enabled = enabled; });
        }

        private static IEnumerator NoteWire(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            Fixture fixture = null;
            yield return Spawn(ctx, got => fixture = got);
            if (fixture == null) yield break;

            FreezeTransform(scope, fixture.Body);

            ServerReply sample = null;
            string[] args = Args("wire", fixture.Key);
            // The creature keeps writing its own fields (velocity, noise, animator), so the server's copy trails the owner's
            // revision by a few and rarely equals it at a sample. It has the settled fields once it reaches the revision
            // the owner had when they were settled.
            long settled = fixture.Data.DataRevision;
            double until = Time.realtimeSinceStartupAsDouble + 5;
            do
            {
                yield return s_query.Ask(ctx, args, got => sample = got);
                if (sample == null || ctx.Failed) yield break;
                if (sample.Long("revision") >= settled) break;
                yield return null;
            } while (Time.realtimeSinceStartupAsDouble < until);
            ctx.Assert(sample.Long("revision") >= settled,
                $"server received the settled fixture fields (server revision {sample.Long("revision")}, settled at {settled})");
            if (ctx.Failed) yield break;
            // The creature's own fields change with its life (velocity, noise, animator); the note's cost is measured
            // against the same sample without it, and the library's other byte-array fields against the baseline.
            string baselineArrays = sample.Text("otherArrays");
            ctx.AssertEqual(sample.Bool("hasNote"), (bool?)false, "server baseline has no note");

            var trace = Watch(scope, fixture);
            trace.Request(8);
            yield return Committed(ctx, trace);
            if (ctx.Failed) yield break;
            double start = trace.Deadline - 8;
            for (int second = 1; second < 8; second++)
            {
                int at = second;
                yield return Waits.Until(ctx, () => Observe.WorldTime >= start + at, 3, "next live serialization sample");
                yield return s_query.Ask(ctx, args, got => sample = got);
                if (sample == null || ctx.Failed) yield break;
                ctx.AssertEqual(sample.Bool("hasNote"), (bool?)true, $"live sample {second} has the note");
                ctx.AssertEqual(sample.Text("otherArrays"), baselineArrays, $"live sample {second} kept the other byte-array fields unchanged");
                long? extra = sample.Long("size") - sample.Long("withoutSize");
                ctx.Assert(extra == 80 || extra == 81, $"live sample {second} grew by {extra} bytes (80 or 81 expected)");
            }

            yield return Waits.Until(ctx, () => trace.Finished && Observe.WorldTime >= trace.Deadline + 1, 4,
                "one world second after the end");
            yield return s_query.Ask(ctx, args, got => sample = got);
            if (sample == null) yield break;
            ctx.AssertEqual(sample.Bool("hasNote"), (bool?)false, "the server's copy has no note one world second after the end");
            ctx.AssertEqual(sample.Long("size"), sample.Long("withoutSize"), "the note adds nothing to the serialization after the end");
            ctx.AssertEqual(sample.Text("otherArrays"), baselineArrays, "post-hold byte-array fields match the baseline");
            yield return s_query.Ask(ctx, new[] { "diagnostics" }, _ => { });
        }

        private static string CleanFixtures(string marker, ServerAnswer answer)
        {
            if (marker != null && !Guid.TryParseExact(marker, "N", out _)) return "invalid hold fixture marker";
            // Only remove the scenario's own persistent fixtures. DestroyZDO queues deletion on
            // the owner (client ZDOMan.cs:981-1000, dedicated ZDOMan.cs:964-983).
            var fixtures = ZDOExtraData.GetAllZDOIDsWithHash(ZDOExtraData.Type.String, FixtureKey.GetStableHashCode())
                .Select(id => ZDOMan.instance.GetZDO(id))
                .Where(zdo => zdo != null && (marker == null || zdo.GetString(FixtureKey) == marker)).ToArray();
            foreach (ZDO record in fixtures)
            {
                record.SetOwner(ZDOMan.GetSessionID());
                ZDOMan.instance.DestroyZDO(record);
            }
            answer.Put("remaining", fixtures.Length);
            return null;
        }

        private static IEnumerator Clean(TestContext ctx, string marker)
        {
            double until = Time.realtimeSinceStartupAsDouble + 5;
            do
            {
                ServerReply result = null;
                yield return RequestQuery(ctx, new[] { "clean", marker }, reply => result = reply);
                if (result == null || result.Long("remaining") == 0) yield break;
                yield return null;
            } while (Time.realtimeSinceStartupAsDouble < until);
            ctx.Fail("persistent hold fixture survived cleanup");
        }

        private static IEnumerator Recover(List<string> actions, Action<string> fatal)
        {
            if (ZDOMan.instance == null || !Observe.IsServer && !ServerLink.Connected) yield break;
            if (!Observe.IsServer && VolundFreeServer.SkipServerCleanup(actions)) yield break;
            ServerReply result = null;
            yield return s_requests.Send(new[] { "clean" }, reply => result = reply);
            if (result.Error != null) actions.Add("hold fixture recovery: " + result.Error);
            else if (result.Values.TryGetValue("remaining", out string count) && count != "0")
                actions.Add($"removed {count} persistent hold fixtures from an interrupted scenario");
        }

        private sealed class RejoinProbe
        {
            internal readonly Fixture Fixture;
            internal double ServerReady = double.NaN;
            internal double BodyReady = double.NaN;
            internal double WorldAtBodyReady = double.NaN;
            internal double RoundTrip = double.NaN;
            internal bool Disconnected;

            internal RejoinProbe(Fixture fixture) => Fixture = fixture;

            internal void Sample()
            {
                if (!BodyHoldScenarios.ServerReady())
                {
                    Disconnected = true;
                    return;
                }
                if (!Disconnected) return;
                if (double.IsNaN(ServerReady)) ServerReady = Time.realtimeSinceStartupAsDouble;
                if (double.IsNaN(RoundTrip)) RoundTrip = RoundTripSeconds();
                var body = Fixture.Body;
                if (body) Quiet(body);
                if (double.IsNaN(BodyReady) && body && CreatureBodies.HandoffReady(body, out _))
                {
                    BodyReady = Time.realtimeSinceStartupAsDouble;
                    WorldAtBodyReady = ZNet.instance.GetTimeSeconds();
                }
            }
        }

        private static RejoinProbe WatchRejoin(Scope scope, Fixture fixture)
        {
            var probe = new RejoinProbe(fixture);
            s_rejoin = probe;
            void Left(PeerConnection connection) => probe.Disconnected = true;
            void Joined(PeerConnection connection)
            {
                if (connection.Peer == ServerPeer()) probe.Sample();
            }
            scope.Subscribe("peer loss and readiness",
                () => { Peers.Left += Left; Peers.Joined += Joined; },
                () => { Peers.Left -= Left; Peers.Joined -= Joined; });
            scope.Undo("rejoin probe", () => s_rejoin = null);
            return probe;
        }

        // A rejoining client's world sync can hold back the server's frames to it that are not kept: the answers to a
        // payer's repeated queries, and a hold's grants and renewals to its owner. The kit's model of the game puts that
        // wait at up to 1.7 s for 1 MB of join sync with 20 ms of acknowledgement jitter, and up to 17.8 s for the same
        // 1 MB with perfectly regular acknowledgements (guide, "The library's own services handle queue congestion").
        // The relog rows assume at most 1 MB of world sync to the rejoining client and allow the regular-acknowledgement
        // figure.
        private const double JoinSyncWait = 17.8;

        private static IEnumerator RelogPayer(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            Fixture fixture = null;
            yield return Spawn(ctx, got => fixture = got, survivesSession: true);
            if (fixture == null) yield break;
            var probe = WatchRejoin(scope, fixture);
            var trace = Watch(scope, fixture);
            int paidFrame = -1;
            int logoutFrame = -1;
            IEnumerator rejoin = null;
            bool started = false;
            trace.Request(4, () =>
            {
                paidFrame = Time.frameCount;
                rejoin = AutoLoader.Rejoin(ctx.Fail);
                // Rejoin calls Game.Logout before its first yield (AutoLoader.cs:98-111).
                // Game.Logout normally closes this connection synchronously (Game.cs:355-420).
                started = rejoin.MoveNext();
                logoutFrame = Time.frameCount;
            });
            scope.Undo("pending rejoin", () => (rejoin as IDisposable)?.Dispose());
            yield return Waits.Until(ctx, () => rejoin != null || trace.Finished, 5, "payer reached tryPay");
            if (rejoin != null && started)
            {
                yield return rejoin.Current;
                yield return rejoin;
                rejoin = null;
            }
            if (!ctx.Failed)
            {
                ctx.Assert(paidFrame >= 0 && logoutFrame == paidFrame && probe.Disconnected,
                    "logout began in the paying frame and the original connection went away");
                // The decision answers a query the payer repeats every 0.25 s; that answer is not kept, so it can wait
                // out the join's world sync (JoinSyncWait, assuming at most 1 MB of sync).
                double allowed = .25 + probe.RoundTrip + JoinSyncWait;
                yield return Waits.Until(ctx, () => !double.IsNaN(probe.ServerReady) && trace.Finished, (float)(allowed + 5),
                    "peer became ready and original ticket ended");
                ctx.Log($"decision {trace.DecidedAt - probe.ServerReady:R} s after peer readiness (allowed {allowed:R} s)");
                ctx.Assert(trace.DecidedAt >= probe.ServerReady &&
                    trace.DecidedAt - probe.ServerReady <= allowed,
                    $"payer received its decision within 0.25 s plus one round trip plus {JoinSyncWait:R} s of join sync after peer readiness");
                ctx.AssertEqual(trace.Debits, 1, "tryPay ran once");
                var kinds = trace.Outcomes.Select(o => o.Kind);
                bool committed = kinds.SequenceEqual(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended });
                bool aborted = kinds.SequenceEqual(new[] { HoldOutcomeKind.Aborted });
                ctx.Assert(committed || aborted, "one decision and an Ended only if committed");
                ctx.AssertEqual(trace.Refunds, aborted ? 1 : 0, "only an abort refunds the one debit");
                ctx.Assert(trace.Outcomes.All(o => o.HoldId == trace.Ticket.Id), "every outcome is for the original ticket");
            }
            if (ServerLink.Connected)
            {
                yield return Clean(ctx, fixture.Marker);
                yield return s_query.Ask(ctx, new[] { "diagnostics" }, _ => { });
            }
        }

        // A payer's slots follow its player across a relog. The server reads the player ID from the client's character, so
        // the four holds started before the relog, still live on the server, count when the same player asks from its new
        // connection, and the fifth is refused (MaxPerPayer 4, BodyHold.cs:55; BodyHoldScope.Server.cs:187). The old
        // tickets' queries are held back, so the four stay on the old connection: the server's own admission sample at the
        // refusal shows them counted by the player-ID key alone, with the target free and the scope and service below their
        // caps. Ask once the server has the new character: before then the new connection pays under its own peer ID.
        private static IEnumerator RelogSlots(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            long player = Player.m_localPlayer.GetPlayerID();
            var fixtures = new List<Fixture>();
            var traces = new List<Trace>();
            for (int i = 0; i < 5; i++)
            {
                Fixture fixture = null;
                yield return Spawn(ctx, got => fixture = got, i * 72, survivesSession: true);
                if (fixture == null) break;
                fixtures.Add(fixture);
                traces.Add(Watch(scope, fixture));
            }
            var four = traces.Take(4).ToList();
            Seen first = default, second = default;
            if (!ctx.Failed)
            {
                yield return Identified(ctx, player, "before the relog", seen: s => first = s);
                foreach (var trace in four) trace.Request(60);
                foreach (var trace in four) yield return Committed(ctx, trace);
            }
            if (!ctx.Failed && HoldQueries(ctx, four, true))
            {
                scope.Undo("let the old tickets query again", () => HoldQueries(ctx, four, false));
                var clock = new HoldClock(ctx, four);
                yield return AutoLoader.Rejoin(ctx.Fail);
                if (!ctx.Failed && clock.Allow(10 + JoinSyncWait, "the identity after the relog", out float seconds))
                    yield return Identified(ctx, player, "after the relog", seconds, s => second = s);
                if (!ctx.Failed && clock.Still("the identity after the relog"))
                {
                    ctx.Assert(second.Peer != 0 && second.Peer != first.Peer,
                        $"the relog gave the client a new connection (peer {first.Peer} before, {second.Peer} after)");
                    if (!second.SawZero)
                        ctx.Log("the new character reached the server before the first identity sample after the relog: " +
                            "this row did not observe the player-ID-0 window (the kit tests cover it)");
                    ctx.Assert(four.All(t => !t.Finished), "the four holds from before the relog are still live on the client");
                }
                var fifth = traces[4];
                Admission before = null, at = null;
                if (!ctx.Failed)
                    yield return Eligible(ctx, clock, fifth, four, second.Peer, "the fifth request", a => before = a);
                if (!ctx.Failed)
                {
                    fifth.Request(20);
                    yield return Within(ctx, clock, () => fifth.Outcomes.Count != 0, 5, "the fifth request's decision");
                }
                if (!ctx.Failed)
                    yield return Sample(ctx, clock, fifth, four, "at the fifth refusal", a => at = a);
                if (!ctx.Failed)
                {
                    Refused(ctx, fifth, "after the relog");
                    foreach (var (sample, when) in new[] { (before, "before the fifth request"), (at, "at the fifth refusal") })
                        Capacity(ctx, sample, player, byKey: 4, byConnection: 0, when);
                }
                HoldQueries(ctx, four, false);
            }
            if (ServerLink.Connected)
            {
                foreach (var fixture in fixtures) yield return Clean(ctx, fixture.Marker);
                yield return s_query.Ask(ctx, new[] { "diagnostics" }, _ => { });
            }
        }

        private static bool s_holdRespawn;

        // Prefix on Game.FindSpawnPoint: no spawn point while a row holds the respawn screen (Game.cs:728-733).
        private static bool HoldSpawnPoint(ref bool __result)
        {
            if (!s_holdRespawn) return true;
            __result = false;
            return false;
        }

        // The payer's player ID is read once, at admission; later messages match the payer's connection and receipt. A
        // death leaves the dead character, with the player's ID, for 10 s (Player.cs:3448), then takes the ID to 0 on the
        // server once that character is gone (Game._RequestRespawn, Game.cs:626-634) and back after the respawn, all on
        // one connection. The four live holds run to their deadlines and their slots stay on the connection: a fifth hold
        // is refused in the 0 window, counted by the connection, and again after the respawn, counted by both. The
        // server's admission sample at each refusal shows the four live, the target free and the scope and service below
        // their caps. A control releases one of the four, the other three stay live, and the target is admitted.
        private static IEnumerator PayerDeath(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            var player = Player.m_localPlayer;
            long playerId = player.GetPlayerID();
            ObjectKey character = Peers.KeyOf(player);
            var traces = new List<Trace>();
            for (int i = 0; i < 6; i++)
            {
                Fixture fixture = null;
                yield return Spawn(ctx, got => fixture = got, i * 60);
                if (fixture == null) yield break;
                traces.Add(Watch(scope, fixture));
            }
            var four = traces.Take(4).ToList();
            Seen alive = default;
            yield return Identified(ctx, playerId, "before the death", seen: s => alive = s);
            if (ctx.Failed) yield break;
            ctx.Assert(character.IsValid && alive.Character == character, "before the death the server reads this client's character");
            foreach (var trace in four) trace.Request(60);
            foreach (var trace in four) yield return Committed(ctx, trace);
            if (ctx.Failed) yield break;
            var clock = new HoldClock(ctx, four);

            // Player.OnDeath leaves a ragdoll and a death pin, and a tombstone unless the inventory is empty
            // (OwnerRequestScenarios, loopback). Remove them and restore skills on every path.
            var ragdollsBefore = new HashSet<Ragdoll>(UnityEngine.Object.FindObjectsByType<Ragdoll>(FindObjectsSortMode.None));
            var tombsBefore = new HashSet<TombStone>(UnityEngine.Object.FindObjectsByType<TombStone>(FindObjectsSortMode.None));
            var savedSkills = player.GetSkills().GetSkillList().Select(k => (k.m_info.m_skill, k.m_level, k.m_accumulator)).ToList();
            Vector3? deathPoint = null;
            scope.Undo("restore skills, death pin, ragdoll and tombstones after the payer's death", () =>
            {
                foreach (var r in UnityEngine.Object.FindObjectsByType<Ragdoll>(FindObjectsSortMode.None))
                {
                    var rv = r ? r.GetComponent<ZNetView>() : null;
                    if (r && !ragdollsBefore.Contains(r) && rv && rv.IsValid() && rv.IsOwner()) ZNetScene.instance.Destroy(r.gameObject);
                }
                foreach (var t in UnityEngine.Object.FindObjectsByType<TombStone>(FindObjectsSortMode.None))
                {
                    var tv = t ? t.GetComponent<ZNetView>() : null;
                    if (t && !tombsBefore.Contains(t) && tv && tv.IsValid() && tv.IsOwner()) ZNetScene.instance.Destroy(t.gameObject);
                }
                if (Minimap.instance && deathPoint.HasValue) Minimap.instance.RemovePin(deathPoint.Value, 1f);
                var now = Player.m_localPlayer;
                if (now == null) return;
                foreach (var k in now.GetSkills().GetSkillList())
                {
                    var old = savedSkills.FirstOrDefault(x => x.m_skill == k.m_info.m_skill);
                    if (old.m_skill == k.m_info.m_skill) { k.m_level = old.m_level; k.m_accumulator = old.m_accumulator; }
                }
            });
            var respawnHold = new Harmony(ScenarioPlugin.Guid + ".holds-respawn");
            scope.Undo("release the respawn screen", () =>
            {
                s_holdRespawn = false;
                respawnHold.UnpatchSelf();
            });
            s_holdRespawn = true;
            respawnHold.Patch(AccessTools.DeclaredMethod(typeof(ValheimGame), "FindSpawnPoint"),
                prefix: new HarmonyMethod(typeof(BodyHoldScenarios), nameof(HoldSpawnPoint)));

            ctx.ClearInventory();
            deathPoint = player.transform.position;
            Hits.Land(player, Hits.Melee(traces[0].Fixture.Body, player, new HitData.DamageTypes { m_blunt = 100000f }));
            yield return Within(ctx, clock, () => !player || player.IsDead(), 10, "the payer's death");
            if (ctx.Failed) yield break;
            if (!player)
            {
                ctx.Fail("the payer's character was gone before it was seen dead");
                yield break;
            }

            // The dead character still exists and still carries the player's ID on the same connection.
            Seen dead = default;
            if (!clock.Allow(3, "the old-ID sample", out float seconds)) yield break;
            yield return Identified(ctx, playerId, "while the dead character remains", seconds, s => dead = s);
            if (ctx.Failed || !clock.Still("the old-ID sample")) yield break;
            ctx.Assert(player != null && player.IsDead(), "the old ID was read while the dead character still existed");
            ctx.Assert(dead.Peer == alive.Peer && dead.Character == character,
                "while the dead character remains the server reads it on the same connection");
            yield return Within(ctx, clock, () => Player.m_localPlayer == null, 20, "the dead character's removal");
            if (ctx.Failed) yield break;

            // The respawn is held, so the window lasts until the row releases it: a run that never reads 0 fails here.
            Seen gone = default;
            if (!clock.Allow(10, "the zero-ID sample", out seconds)) yield break;
            yield return Identified(ctx, 0, "while it has no character", seconds, s => gone = s);
            if (ctx.Failed || !clock.Still("the zero-ID sample")) yield break;
            ctx.Assert(gone.Peer == alive.Peer && !gone.Character.IsValid, "without a character it is the same connection, with no character");

            var inWindow = traces[4];
            Admission before = null, at = null;
            yield return Eligible(ctx, clock, inWindow, four, alive.Peer, "the request without a character", a => before = a);
            if (ctx.Failed) yield break;
            inWindow.Request(20);
            yield return Within(ctx, clock, () => inWindow.Outcomes.Count != 0, 5, "the decision without a character");
            if (ctx.Failed) yield break;
            yield return Sample(ctx, clock, inWindow, four, "at the refusal without a character", a => at = a);
            if (ctx.Failed) yield break;
            Seen still = default;
            if (!clock.Allow(2, "the zero-ID recheck", out seconds)) yield break;
            yield return Identified(ctx, 0, "when the request without a character was decided", seconds, s => still = s);
            if (ctx.Failed || !clock.Still("the zero-ID recheck")) yield break;
            ctx.Assert(still.Peer == alive.Peer, "the request without a character was decided on the same connection");
            Refused(ctx, inWindow, "without a character");
            Capacity(ctx, before, 0, byKey: 0, byConnection: 4, "before the request without a character");
            Capacity(ctx, at, 0, byKey: 0, byConnection: 4, "at the refusal without a character");

            s_holdRespawn = false;
            yield return Within(ctx, clock, () => Player.m_localPlayer != null && !Player.m_localPlayer.IsDead(), 20, "the respawn");
            if (ctx.Failed) yield break;
            Seen back = default;
            if (!clock.Allow(10, "the identity after the respawn", out seconds)) yield break;
            yield return Identified(ctx, playerId, "after the respawn", seconds, s => back = s);
            if (ctx.Failed || !clock.Still("the identity after the respawn")) yield break;
            var respawned = Peers.KeyOf(Player.m_localPlayer);
            ctx.Assert(back.Peer == alive.Peer && back.Character == respawned && respawned != character,
                "after the respawn the server reads the new character on the same connection");
            ctx.Assert(four.All(t => !t.Finished), "the four holds outlived the death");

            var after = traces[5];
            yield return Eligible(ctx, clock, after, four, alive.Peer, "the request after the respawn", a => before = a);
            if (ctx.Failed) yield break;
            after.Request(20);
            yield return Within(ctx, clock, () => after.Outcomes.Count != 0, 5, "the decision after the respawn");
            if (ctx.Failed) yield break;
            yield return Sample(ctx, clock, after, four, "at the refusal after the respawn", a => at = a);
            if (ctx.Failed) yield break;
            Refused(ctx, after, "after the respawn");
            Capacity(ctx, before, playerId, byKey: 4, byConnection: 4, "before the request after the respawn");
            Capacity(ctx, at, playerId, byKey: 4, byConnection: 4, "at the refusal after the respawn");
            if (ctx.Failed) yield break;

            // Control: release one of the four, by the payer; the other three stay live and the same target is admitted.
            var released = four[3];
            var running = four.Take(3).ToList();
            var control = new HoldClock(ctx, running);
            ctx.Assert(Holds.Release(released.Ticket.Id), "the control releases one of the four holds");
            yield return Within(ctx, control, () => released.Finished, 5, "the released hold's end");
            if (ctx.Failed) yield break;
            var end = released.Outcomes.Last();
            ctx.Assert(end.Kind == HoldOutcomeKind.Ended && end.Reason == "Released" && Observe.WorldTime < released.Deadline,
                $"the control's hold ended by its release, before its deadline ({end.Kind}: {end.Reason})");
            yield return Eligible(ctx, control, after, running, alive.Peer, "the control request", a => before = a,
                a => a.Counted == 3 && a.ReceiptsCounted == 0);
            if (ctx.Failed) yield break;
            Capacity(ctx, before, playerId, byKey: 3, byConnection: 3, "before the control request", holds: 3);
            int decided = after.Outcomes.Count;
            after.Request(20);
            yield return Within(ctx, control, () => after.Outcomes.Count > decided, 5, "the control request's decision");
            if (ctx.Failed) yield break;
            var decision = after.Outcomes[decided];
            ctx.Assert(decision.Kind == HoldOutcomeKind.Committed,
                $"with one of the four released the same target is admitted ({decision.Kind}: {decision.Reason})");
            ctx.AssertEqual(after.Debits, 1, "the control hold is paid once");
            yield return Sample(ctx, control, after, running, "after the control", a => at = a);
            if (!ctx.Failed)
                ctx.Assert(at.Live.All(live => live), "the other three holds are still live on the server after the control");
            if (after.Ticket != null) Holds.Release(after.Ticket.Id);

            double last = running.Max(t => t.Deadline);
            yield return Waits.Until(ctx, () => running.All(t => t.Finished), (float)Math.Max(5, last - (Observe.WorldTime ?? last) + 5),
                "the three remaining holds end");
            foreach (var trace in running) EndedAtDeadline(ctx, trace);
            ctx.AssertEqual(released.Debits, 1, "the released hold was paid once");
            ctx.AssertEqual(released.Refunds, 0, "the released hold was not refunded");
        }

        // The server gives one reason for every admission refusal it checks first (BodyHoldScope.Server.cs:185-188):
        // invalid terms, an occupied target, and the service, scope and payer counts. Capacity tells them apart.
        private static void Refused(TestContext ctx, Trace trace, string when)
        {
            ctx.Assert(trace.Outcomes.Select(o => o.Kind).SequenceEqual(new[] { HoldOutcomeKind.Aborted }) &&
                trace.Outcomes[0].Reason == "Invalid request, occupied body or capacity reached",
                "a fifth hold is refused for capacity " + when);
            ctx.AssertEqual(trace.Debits, 0, "the refused hold is never paid " + when);
        }

        // The server's own admission state for this client and target: what Admit checks at BodyHoldScope.Server.cs:185-189.
        // The target is not reserved, the service holds fewer than 512 targets, the scope fewer than MaxLiveHolds
        // operations, the payer's slots are full by exactly the given key and connection counts, and each listed hold is
        // live with the payer it was admitted for. Only the payer count is left to refuse.
        private static void Capacity(TestContext ctx, Admission a, long player, int byKey, int byConnection, string when, int holds = 4)
        {
            if (a == null) { ctx.Fail("no admission sample " + when); return; }
            ctx.Assert(!a.Reserved, $"the target holds no reservation on the server {when} ({a})");
            ctx.Assert(a.ServiceTargets < 512 && a.ScopeOperations < a.MaxLive,
                $"the service and scope are below their caps {when} ({a})");
            ctx.AssertEqual(a.Player, player, "the server's player ID for this client " + when);
            ctx.Assert(a.ByKey == byKey && a.ByConnection == byConnection && a.Counted == holds && a.ServiceCounted == holds &&
                a.ReceiptsCounted == 0, $"the payer's {holds} slots count by key {byKey} and by connection {byConnection} {when} ({a})");
            ctx.Assert(a.Counted >= a.PerPayer || holds < a.PerPayer, $"the payer's slots are full {when} ({a})");
            ctx.Assert(a.Live.Length == holds && a.Live.All(live => live), $"the {holds} holds are live on the server {when} ({a})");
        }

        // Waits, within the hold time, until the target is a body this client owns, the server sees that owner, the target
        // is free there and every listed hold is live on the server.
        private static IEnumerator Eligible(TestContext ctx, HoldClock clock, Trace target, IList<Trace> holds, long peer, string what,
            Action<Admission> got, Func<Admission, bool> also = null)
        {
            Admission last = null;
            bool Local()
            {
                var body = target.Fixture?.Body;
                var view = body ? body.GetComponent<ZNetView>() : null;
                return view && view.IsValid() && view.IsOwner();
            }
            yield return Within(ctx, clock, Local, 10, $"a locally owned body for {what}");
            if (ctx.Failed) yield break;
            while (true)
            {
                yield return Sample(ctx, clock, target, holds, "for " + what, a => last = a);
                if (ctx.Failed) yield break;
                if (Local() && last.Owner == peer && !last.Reserved && last.Live.All(live => live) && (also == null || also(last)))
                {
                    got(last);
                    yield break;
                }
                if (!clock.Allow(.5, what, out _)) { ctx.Log("last admission sample: " + last); yield break; }
                yield return ctx.WaitRealtime(.25f);
                if (!clock.Still(what)) { ctx.Log("last admission sample: " + last); yield break; }
            }
        }

        private static IEnumerator Sample(TestContext ctx, HoldClock clock, Trace target, IList<Trace> holds, string when, Action<Admission> got)
        {
            if (!clock.Allow(10, "the admission sample " + when, out float seconds)) yield break;
            var args = new List<string>(Args("admission", target.Key));
            args.AddRange(holds.Select(t => t.Ticket?.Id.ToString() ?? Guid.Empty.ToString()));
            Admission sample = null;
            yield return s_query.Ask(ctx, args.ToArray(), reply => sample = reply == null ? null : new Admission(reply, holds.Count), seconds);
            if (ctx.Failed || !clock.Still("the admission sample " + when)) yield break;
            got(sample);
        }

        private sealed class Admission
        {
            internal readonly bool Reserved;
            internal readonly long Owner, Player, ServiceTargets, ScopeOperations, MaxLive, PerPayer;
            internal readonly long ByKey, ByConnection, Counted, ReceiptsCounted, ServiceCounted;
            internal readonly bool[] Live;
            private readonly string text;

            internal Admission(ServerReply reply, int holds)
            {
                Reserved = reply.Bool("reserved") == true;
                Owner = reply.Long("owner") ?? 0; Player = reply.Long("player") ?? -1;
                ServiceTargets = reply.Long("serviceTargets") ?? -1; ScopeOperations = reply.Long("scopeOperations") ?? -1;
                MaxLive = reply.Long("maxLive") ?? -1; PerPayer = reply.Long("perPayer") ?? -1;
                ByKey = reply.Long("byKey") ?? -1; ByConnection = reply.Long("byConnection") ?? -1;
                Counted = reply.Long("counted") ?? -1; ReceiptsCounted = reply.Long("receiptsCounted") ?? -1;
                ServiceCounted = reply.Long("serviceCounted") ?? -1;
                Live = Enumerable.Range(0, holds).Select(i => reply.Bool("live" + i.ToString(CultureInfo.InvariantCulture)) == true).ToArray();
                text = string.Join(", ", reply.Values.Select(v => v.Key + "=" + v.Value));
            }

            public override string ToString() => text;
        }

        // Server side of the admission sample. Admit's counters are internal, so they are read by reflection from this
        // scenario's own scope; a field that moved fails the row instead of guessing.
        private static string AdmissionState(long sender, ObjectKey target, string[] holds, ServerAnswer answer)
        {
            const System.Reflection.BindingFlags Fields = System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            object Read(object from, string name) => from?.GetType().GetField(name, Fields)?.GetValue(from);
            var scope = Holds;
            var service = Read(scope, "service");
            var operations = Read(scope, "operations") as IDictionary;
            var receipts = Read(scope, "receipts") as IDictionary;
            var targets = Read(service, "Targets") as IDictionary;
            var perPayer = Read(scope, "perPayer") as int?;
            var maxLive = Read(scope, "maxLive") as int?;
            var count = service?.GetType().GetMethod("Count", Fields, null,
                new[] { typeof((bool, long)), typeof(PeerConnection) }, null);
            if (operations == null || receipts == null || targets == null || perPayer == null || maxLive == null || count == null)
                return "body hold internals moved: the admission sample cannot read them";
            if (!Peers.TryIdentify(sender, out var who) || !Peers.TryConnection(sender, out var from))
                return "the asking client is not identified on the server";
            (bool, long) payer = who.ReportedPlayerId == 0 ? (false, sender) : (true, who.ReportedPlayerId);
            int byKey = 0, byConnection = 0, counted = 0, receiptsCounted = 0;
            foreach (var op in operations.Values)
            {
                bool key = Equals(Read(op, "Identity"), payer), connection = Equals(Read(op, "Payer"), from);
                if (key) byKey++;
                if (connection) byConnection++;
                if (key || connection) counted++;
            }
            foreach (var receipt in receipts.Values)
                if (Equals(Read(receipt, "Identity"), payer) || Equals(Read(receipt, "Destination"), from)) receiptsCounted++;
            answer.Put("now", ZNet.instance.GetTimeSeconds()).Put("reserved", targets.Contains(target))
                .Put("owner", Record(target)?.GetOwner() ?? 0).Put("player", who.ReportedPlayerId)
                .Put("serviceTargets", targets.Count).Put("scopeOperations", operations.Count)
                .Put("maxLive", (long)maxLive.Value).Put("perPayer", (long)perPayer.Value)
                .Put("byKey", byKey).Put("byConnection", byConnection).Put("counted", counted + receiptsCounted)
                .Put("receiptsCounted", receiptsCounted)
                .Put("serviceCounted", (long)(int)count.Invoke(service, new object[] { payer, from }));
            for (int i = 0; i < holds.Length; i++)
            {
                object op = Guid.TryParse(holds[i], out var id) && operations.Contains(id) ? operations[id] : null;
                string n = i.ToString(CultureInfo.InvariantCulture);
                answer.Put("live" + n, op != null && Read(op, "Phase")?.ToString() == "Running")
                    .Put("phase" + n, Read(op, "Phase")?.ToString() ?? "none")
                    .Put("payer" + n, op == null ? 0L : ((PeerConnection)Read(op, "Payer")).Peer)
                    .Put("key" + n, op == null ? "" : Read(op, "Identity")?.ToString());
            }
            return null;
        }

        // Committed tickets query the server once a second (BodyHoldScope.cs:296-297), and a query moves its operation onto
        // the asking connection (BodyHoldScope.Server.cs:112-117). Pushing the next query back keeps an operation on the
        // connection that started it. HoldTicket.Next is internal: if it is missing the row fails rather than guess.
        private static readonly System.Reflection.FieldInfo TicketNext = typeof(HoldTicket).GetField("Next",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private static bool HoldQueries(TestContext ctx, IEnumerable<Trace> traces, bool hold)
        {
            if (TicketNext == null || TicketNext.FieldType != typeof(double))
            {
                ctx.Fail("HoldTicket.Next is missing: the row cannot hold the old tickets' queries back");
                return false;
            }
            foreach (var trace in traces)
                if (trace.Ticket != null) TicketNext.SetValue(trace.Ticket, hold ? double.PositiveInfinity : 0d);
            return true;
        }

        // The time left before the earliest of these holds ends, less a margin for the server to answer. Every probe and
        // wait in the rows is bounded by it and rechecked after each yield; when it runs out the row fails with "setup used
        // the hold time", not with a passed deadline.
        private sealed class HoldClock
        {
            private const double Margin = 3;
            private readonly TestContext ctx;
            private readonly List<Trace> holds;

            internal HoldClock(TestContext ctx, IEnumerable<Trace> holds) { this.ctx = ctx; this.holds = holds.ToList(); }

            internal double Left => holds.Min(t => t.Deadline) - Margin - (Observe.WorldTime ?? double.PositiveInfinity);

            internal bool Allow(double nominal, string step, out float seconds)
            {
                double left = Left;
                seconds = (float)Math.Max(0, Math.Min(nominal, left));
                if (left > .25) return true;
                Used(step);
                return false;
            }

            internal bool Still(string step)
            {
                if (Left > 0) return true;
                Used(step);
                return false;
            }

            internal void Used(string step) => ctx.Fail(
                $"setup used the hold time: {Left + Margin:F1} s left before the earliest hold deadline at {step}");
        }

        private static IEnumerator Within(TestContext ctx, HoldClock clock, Func<bool> done, double nominal, string what)
        {
            if (!clock.Allow(nominal, what, out float seconds)) yield break;
            bool limited = seconds < nominal;
            double end = Time.realtimeSinceStartupAsDouble + seconds;
            while (!done())
            {
                if (Time.realtimeSinceStartupAsDouble >= end || clock.Left <= 0)
                {
                    if (limited || clock.Left <= 0) clock.Used(what);
                    else ctx.Fail($"timed out after {nominal:F0} s waiting for {what}");
                    yield break;
                }
                yield return ctx.WaitRealtime(.1f);
            }
        }

        private struct Seen
        {
            internal long Peer;
            internal ObjectKey Character;
            internal bool SawZero;
        }

        // Polls until the server reads this client's player ID as expected. A connection the server cannot identify fails
        // the row: it is not read as player 0. The last sample's peer and character, and whether any sample read 0, go to
        // seen.
        private static IEnumerator Identified(TestContext ctx, long player, string when, float seconds = 10f, Action<Seen> seen = null)
        {
            double end = Time.realtimeSinceStartupAsDouble + seconds;
            long id = -1;
            var last = default(Seen);
            do
            {
                bool known = false;
                float ask = (float)Math.Max(.5, Math.Min(10, end - Time.realtimeSinceStartupAsDouble));
                yield return s_query.Ask(ctx, new[] { "identity" }, reply =>
                {
                    known = reply?.Bool("known") == true;
                    if (!known) return;
                    id = reply.Long("player") ?? -1;
                    last.Peer = reply.Long("peer") ?? 0;
                    last.Character = new ObjectKey(reply.Long("charUser") ?? 0, (uint)(reply.Long("charId") ?? 0));
                }, ask);
                if (ctx.Failed) yield break;
                if (!known)
                {
                    ctx.Fail("the server identifies this client's connection " + when);
                    yield break;
                }
                last.SawZero |= id == 0;
                if (id == player) break;
                yield return ctx.WaitRealtime(.25f);
            } while (Time.realtimeSinceStartupAsDouble < end);
            ctx.AssertEqual(id, player, "the server reads this client's player ID from its character " + when);
            seen?.Invoke(last);
        }

        private static IEnumerator RelogOwner(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            Fixture fixture = null;
            yield return Spawn(ctx, got => fixture = got, survivesSession: true);
            if (fixture == null) yield break;
            var probe = WatchRejoin(scope, fixture);
            var trace = Watch(scope, fixture);
            var original = fixture.Body;
            trace.Request(15);
            yield return Committed(ctx, trace);
            if (!ctx.Failed)
            {
                int leftFrame = Time.frameCount;
                double left = Time.realtimeSinceStartupAsDouble;
                yield return AutoLoader.Rejoin(ctx.Fail);
                if (!ctx.Failed)
                {
                    yield return Waits.Until(ctx, () => !double.IsNaN(probe.ServerReady), 5, "server peer ready again");
                    // A full logout and rejoin on 1.0.32 takes about 12 s to peer readiness (3 s to reconnect, then the
                    // join's world sync and spawn), so the time is logged, not bounded; the hold's own checks below decide.
                    ctx.Log($"rejoined {probe.ServerReady - left:R} s after leaving");
                    ctx.Assert(probe.Disconnected, "client left the server before rejoining");
                    yield return Waits.Until(ctx, () => trace.Finished, (float)(22 + JoinSyncWait), "the original ticket ended");
                    ctx.Assert(trace.Writes.All(w => w.Frame <= leftFrame ||
                        !ReferenceEquals(w.Body, original) && w.Real >= probe.ServerReady),
                        "no writes on the departed instance or while disconnected");
                    // The resumed grant and renewals are not kept, so they can wait out the join's world sync
                    // (JoinSyncWait, assuming at most 1 MB of sync). A hold whose deadline comes first ends without a write.
                    var resumed = trace.Writes.FirstOrDefault(w => w.Frame > leftFrame);
                    double allowed = .5 + probe.RoundTrip + JoinSyncWait;
                    if (resumed != null)
                    {
                        ctx.Log($"resumed {resumed.Real - probe.BodyReady:R} s after the body was ready (allowed {allowed:R} s)");
                        ctx.Assert(resumed.Real - probe.BodyReady <= allowed,
                            $"the ready and owned incarnation resumed within 0.5 s plus one round trip plus {JoinSyncWait:R} s of join sync");
                    }
                    else
                    {
                        ctx.Assert(probe.WorldAtBodyReady >= trace.Deadline || trace.Deadline - probe.WorldAtBodyReady <= allowed,
                            "no resumed write, and the deadline came before the resume bound ran out");
                    }
                    EndedAtDeadline(ctx, trace);
                }
            }
            if (ServerLink.Connected)
            {
                yield return Clean(ctx, fixture.Marker);
                yield return s_query.Ask(ctx, new[] { "diagnostics" }, _ => { });
            }
        }

        private const string RestartVerb = "volund-hold-restart";

        private static string ArmShutdownProbe(long sender, string[] args)
        {
            if (args.Length == 0 || args[0] != RestartVerb) return null;
            if (args.Length != 2 || !Guid.TryParseExact(args[1], "N", out _)) return "invalid hold restart marker";
            var fixture = FindFixture(args[1]);
            if (fixture == null || fixture.GetOwner() != sender || Note(fixture) == null)
                return "the requesting client must own a live hold fixture";
            string problem = ProcessProblem();
            if (problem != null) return problem;
            RemoveShutdownProbe();
            s_restartFixture = args[1];
            s_shutdownProbe = new Harmony(ScenarioPlugin.Guid + ".hold-stop");
            try
            {
                // Game.OnApplicationQuit calls ZNet.Shutdown, which saves synchronously before disconnecting
                // (dedicated Game.cs:387-411; dedicated ZNet.cs:639-651).
                s_shutdownProbe.Patch(AccessTools.Method(typeof(ZNet), nameof(ZNet.Shutdown)),
                    prefix: new HarmonyMethod(typeof(BodyHoldScenarios), nameof(StampShutdown)));
            }
            catch
            {
                RemoveShutdownProbe();
                throw;
            }
            return null;
        }

        private static void StampShutdown()
        {
            string marker = s_restartFixture;
            try
            {
                if (FindFixture(marker) is ZDO fixture)
                {
                    // Timestamp the beginning of normal shutdown in the fixture's save record. The local
                    // client and server share the system clock. The fixture is deleted after the scenario.
                    fixture.Set(StopKey, DateTime.UtcNow.Ticks);
                    fixture.Set(StopKey + ".live", Note(fixture) != null);
                }
            }
            finally
            {
                RemoveShutdownProbe();
            }
        }

        private static void RemoveShutdownProbe()
        {
            s_shutdownProbe?.UnpatchSelf();
            s_shutdownProbe = null;
            s_restartFixture = null;
        }

        private static IEnumerator Restart(TestContext ctx, bool sweep)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            Fixture fixture = null;
            yield return Spawn(ctx, got => fixture = got, survivesSession: true);
            if (fixture == null) yield break;
            var trace = Watch(scope, fixture);
            trace.Request(50);
            var record = Args("record", fixture.Key);
            bool note = false;
            double limit = Time.realtimeSinceStartupAsDouble + 4;
            do
            {
                yield return s_query.Ask(ctx, record, reply => note = reply?.Bool("hasNote") == true);
                if (note || ctx.Failed) break;
                yield return null;
            } while (Time.realtimeSinceStartupAsDouble < limit);
            ctx.Assert(note, "dedicated server received the live note before restart");
            if (ctx.Failed) yield break;

            long originalServer = ServerPeer();
            Run.ExpectDisconnect();
            ServerLink.Reply restart = null;
            yield return ServerLink.Query("restart", new[] { RestartVerb, fixture.Marker }, reply => restart = reply);
            ctx.Assert(restart?.Ok == true, "normal server restart accepted (" + restart?.Error + ")");
            if (ctx.Failed) yield break;
            yield return AutoLoader.RejoinAfterLoss(ctx.Fail, 180);
            if (ctx.Failed) yield break;
            yield return Waits.Until(ctx, () => ServerReady(), 5,
                "restarted server is peer-ready");
            ctx.Assert(ServerPeer() != originalServer, "a new server session loaded the saved world");
            ServerReply loaded = null;
            yield return s_query.Ask(ctx, new[] { "loaded", fixture.Marker }, reply => loaded = reply);
            if (loaded == null) yield break;
            ctx.AssertEqual(loaded.Bool("savedLiveNote"), (bool?)true, "the normal shutdown save started with a live note");
            ctx.AssertEqual(loaded.Bool("hasNote"), (bool?)false, "the server's matching record has no note");

            if (sweep)
                ctx.AssertEqual(loaded.Long("notesAtLoad"), (long?)0, "no loaded ZDO had the note at the server's load event");
            else
            {
                long stop = loaded.Long("stopTicks") ?? 0;
                ctx.Assert(stop > 0 && trace.Writes.Count > 0 && trace.Writes.All(w => w.Utc <= stop + 2 * TimeSpan.TicksPerSecond),
                    "no writes more than two seconds after the server started normal shutdown");
                yield return Waits.Until(ctx, () => trace.Finished, 5, "original ticket ended after restart");
                bool committedOnOldServer = trace.Committed && trace.DecisionServer == originalServer;
                var expected = committedOnOldServer
                    ? new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended } : new[] { HoldOutcomeKind.Aborted };
                ctx.Assert(trace.Outcomes.Select(o => o.Kind).SequenceEqual(expected),
                    "original ticket ended once if committed on the old server, otherwise aborted");
                ctx.AssertEqual(trace.Debits, 1, "the live ticket had one debit");
                ctx.AssertEqual(trace.Refunds, committedOnOldServer ? 0 : 1, "only an aborted restart ticket refunded");
                ctx.Assert(trace.Outcomes.All(o => o.HoldId == trace.Ticket.Id), "restart outcomes kept the original ID");

                if (loaded.Long("user") is long user && loaded.Long("id") is long id && id > 0 && id <= uint.MaxValue)
                {
                    fixture.Id = new ZDOID(user, (uint)id);
                    yield return ctx.TeleportTo(fixture.Position);
                    // The scene's backlog after the rejoin (ZNetScene.cs:197-239, 349-357), then the server's ownership pass
                    // every 2 s on a position reported every 2 s (ZDOMan.cs:907-915, ZNet.cs:1504-1511).
                    yield return Waits.Until(ctx, () =>
                    {
                        if (fixture.Body) Quiet(fixture.Body);
                        return Ready(fixture.Body);
                    }, 30, "reloaded creature became owned and ready");
                    if (!ctx.Failed)
                    {
                        ctx.Assert(Note(fixture.Data) == null, "client's matching record has no note");
                        ctx.AssertEqual(Holds.Read(fixture.Key, new List<HoldObservation>()), 0, "client scope reads no note");
                        // A loader can retain the ID. Detach the first trace before recording the new ticket.
                        Traces.Remove(trace.Key);
                        yield return s_query.Ask(ctx, new[] { "open" }, _ => { });
                        if (!ctx.Failed)
                        {
                            var fresh = Watch(scope, fixture);
                            fresh.Request(4);
                            yield return Committed(ctx, fresh);
                            if (fresh.Committed)
                            {
                                Holds.Release(fresh.Ticket.Id);
                                yield return Waits.Until(ctx, () => fresh.Finished, 5, "new ticket released before fixture cleanup");
                            }
                        }
                    }
                }
            }
            yield return Clean(ctx, fixture.Marker);
            yield return s_query.Ask(ctx, new[] { "diagnostics" }, _ => { });
        }

        private static IEnumerator ReloadHost(TestContext ctx, bool sweep)
        {
            using var scope = Scope.Open(ctx);
            yield return Open(ctx, scope);
            if (ctx.Failed) yield break;
            Fixture fixture = null;
            yield return Spawn(ctx, got => fixture = got, survivesSession: true);
            if (fixture == null) yield break;
            var trace = Watch(scope, fixture);
            trace.Request(60);
            yield return Committed(ctx, trace);
            if (ctx.Failed) yield break;
            ctx.Assert(Note(fixture.Data) != null, "live fixture carries a note before saving");
            var oldNet = ZNet.instance;
            long uid = oldNet.GetWorldUID();
            var world = ZNet.World;
            ctx.Assert(world.m_name == HarnessMode.WorldName && world.m_fileSource == FileHelpers.FileSource.Local &&
                ValheimGame.instance.GetPlayerProfile().GetFilename() == HarnessMode.CharacterName,
                "save and reload only the harness's local test character and world");
            if (ctx.Failed) yield break;
            // Game.Logout saves before transitioning to the menu (Game.cs:355-420). The save is
            // deliberate and cannot be undone; the fixture is removed and only the test world is used.
            oldNet.Save(sync: true);
            Run.ExpectDisconnect();
            s_notesAtLoad = -1;
            ValheimGame.instance.Logout();
            yield return Waits.Until(ctx, () => !ValheimGame.instance && FejdStartup.instance, 60, "returned to the menu");
            if (ctx.Failed) yield break;

            // Reload the existing local world header, then enter the menu's actual main scene
            // (World.cs:184-206, FejdStartup.cs:1739-1743, 2977-2983).
            if (!SaveSystem.TryGetSaveByName(world.m_name, SaveDataType.World, out var save) || save.IsDeleted)
            {
                ctx.Fail("the existing test world could not be found after logout");
                yield break;
            }
            world = World.LoadWorld(save);
            ctx.Assert(world != null && world.m_uid == uid && world.m_fileSource == FileHelpers.FileSource.Local,
                "reload resolved the same local test world");
            if (ctx.Failed) yield break;
            var menu = FejdStartup.instance;
            ValheimGame.SetProfile(HarnessMode.CharacterName, FileHelpers.FileSource.Local);
            ZNet.SetServer(server: true, openServer: false, publicServer: false, world.m_name, "", world);
            ZNet.ResetServerHost();
            var startup = Traverse.Create(menu);
            startup.Field("m_world").SetValue(world);
            startup.Field("m_startingWorld").SetValue(true);
            startup.Method("TransitionToMainScene").GetValue();
            yield return Waits.Until(ctx, () => ZNet.instance && ZNet.instance != oldNet && Player.m_localPlayer &&
                ServerReady(), 70, "loaded the same world in a new host session");
            if (ctx.Failed) yield break;
            ctx.SetTimeOfDay(.375f);
            // A fresh scene recreates SpawnSystem (SpawnSystem.cs:122, 284-287); keep the harness's no-natural-spawns setting.
            SpawnSystem.m_nospawn = true;
            ctx.AssertEqual(ZNet.instance.GetWorldUID(), uid, "same world UID after reload");
            var loaded = FindFixture(fixture.Marker);
            ctx.Assert(loaded != null, "the saved creature was loaded");
            if (loaded != null)
            {
                fixture.Id = loaded.m_uid;
                ctx.Assert(Note(loaded) == null, "saved creature has no raw note");
                if (sweep) ctx.AssertEqual(s_notesAtLoad, 0, "no loaded ZDO carried the note at the world-load event");
                else
                {
                    yield return ctx.TeleportTo(fixture.Position);
                    // The scene rebuilds the loaded area's backlog in a bounded number per tick (ZNetScene.cs:197-239, 349-357).
                    yield return Waits.Until(ctx, () => fixture.Key.IsValid, 30, "saved creature's scene object loaded");
                    yield return Waits.Until(ctx, () => trace.Finished, 5, "old ticket ended after the reload");
                    ctx.AssertEqual(Holds.Read(fixture.Key, new List<HoldObservation>()), 0, "scope reads no note on reloaded creature");
                    ctx.Assert(trace.Outcomes.Select(o => o.Kind).SequenceEqual(new[] { HoldOutcomeKind.Committed, HoldOutcomeKind.Ended }),
                        "requester's outcome reported Ended once");
                    ctx.AssertEqual(trace.Refunds, 0, "no refund on host reload");
                }
            }
            CheckProcess(ctx);
            yield return Clean(ctx, fixture.Marker);
        }
    }
}
