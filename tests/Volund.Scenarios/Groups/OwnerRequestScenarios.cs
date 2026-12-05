using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Bench.Harness;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Volund.Bodies;
using Volund.Contracts;
using Volund.Control;
using Volund.Game;
using Volund.Scenarios.Framework;
using NVector = System.Numerics.Vector3;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.OwnerRequestScenarios))]

namespace Volund.Scenarios.Groups
{
    /// <summary>
    /// Owner request scenarios: the single-player and one-client rows of docs/owner-requests-gates.md
    /// (rows needing a host with a remote client or a second client are not written).
    /// Every game fact a check rests on names its decompiled file and line (client build unless "server" is said).
    /// </summary>
    public sealed class OwnerRequestScenarios : ScenarioGroup
    {
        private const string LocalName = "volund.owner-request.local";
        private const string OutageName = "volund.owner-request.local-outage";
        private const string ServerName = "volund.server.owner-request.from-server";
        private const string RestartTag = "volund.test.owner.restart";
        private const string ThrowMarker = "owner gate intentional refusal";
        private const string FaultLine = "Volund: owner-requests disabled after a fault";
        private const string PeerChannelRpc = "Volund.PeerChannel";

        private static readonly Source HandlerSource = new Source("volund.test", "owner");
        private static readonly Source MissingSource = new Source("volund.test", "unregistered");
        private static readonly Source GapSource = new Source("volund.test", "owner-outage-gap");
        private static readonly byte[] Payload = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        private static readonly byte[] Reply = { 91, 24, 56, 105, 195, 7, 43, 180 };

        private static ServerQuery s_query;
        private static ServerFixture s_server;
        private static AwayHold s_awayHold;
        private static Action<ZNetView> s_resetView;
        private static Action<ZRpc, string> s_rpcInvoke;

        public override string Name => "owner-request";

        public override void Register(Registrar r)
        {
            r.Scenario(LocalName, Local, 150f);
            r.HostOnly(LocalName, "the local row uses the host's session identity");
            r.WithTestOutages(OutageName, OutageRestart, 90f);
            r.HostOnly(OutageName, "puts the local owner-request service into a test outage");
            r.Explicit(ServerName, "a dense area that fills the dedicated server's world-sync socket queue", FromServer, 240f);
            r.RestartsServer(ServerName);
            r.ServerCheck("volund.server.owner-request.unloaded", Unloaded, 90f);
            r.ServerCheck("volund.server.owner-request.rebuild", Rebuild, 90f);
            r.ServerCheck("volund.server.owner-request.loopback", Loopback, 150f);
            r.FixturePrefab(Creatures.Boar);
            s_query = r.Query("volund-owner-request", ServerCommand);
            r.RecoverStep(RecoverRestartFixtures);
            r.EveryFrame("owner request away hold", () => s_awayHold?.Tick());
        }

        // ---------------------------------------------------------------- shared types and assertions

        private sealed class Calls
        {
            internal readonly List<(OwnerRequest Request, int Frame)> Entries = new List<(OwnerRequest, int)>();
            internal readonly Queue<(OwnerRequest Request, int Frame)> QueuedClaims = new Queue<(OwnerRequest, int)>();
            internal Func<OwnerRequest, OwnerVerdict> Decide = _ => OwnerVerdict.Admit(Reply);

            internal OwnerVerdict Handle(OwnerRequest request)
            {
                Entries.Add((request, Time.frameCount));
                ScenarioPlugin.Log.LogInfo($"owner request {request.Id} from {request.From.Peer} to {request.Target}, " +
                    $"body {request.Body?.GetType().Name}, frame {Time.frameCount}");
                return Decide(request);
            }

            internal int Count(Guid id) => Entries.Count(e => e.Request.Id == id);

            internal OwnerRequest Once(TestContext ctx, Guid id, Character creature, ObjectKey key, byte[] payload)
            {
                ctx.AssertEqual(Count(id), 1, $"one handler call for {id}");
                var request = Entries.FirstOrDefault(e => e.Request.Id == id).Request;
                if (request == null) return null;
                ctx.Assert(ReferenceEquals(request.Body, creature), "handler sees the expected Character instance");
                ctx.AssertEqual(Peers.KeyOf(request.Body as Character), key, "handler body's key");
                ctx.AssertEqual(request.Target, key, "handler target");
                ctx.Assert(request.Payload.SequenceEqual(payload), "handler payload bytes");
                return request;
            }
        }

        private sealed class Submission
        {
            internal readonly List<(OwnerAnswer Answer, int Frame)> Finals = new List<(OwnerAnswer, int)>();
            internal readonly List<OwnerAnswer> Ends = new List<OwnerAnswer>();
            internal readonly OwnerRequestTicket Ticket;

            internal Submission(Source source, ObjectKey key, byte[] payload, float seconds, bool listen)
            {
                Ticket = OwnerRequests.Send(source, key, payload, seconds,
                    answer => Finals.Add((answer, Time.frameCount)), listen ? Ends.Add : null);
            }

            internal Guid Id => Ticket.Id;
        }

        private static Submission Send(Scope scope, ObjectKey key, bool listen = false,
            Source? source = null, byte[] payload = null, float seconds = 5f)
        {
            var request = new Submission(source ?? HandlerSource, key, payload ?? Payload, seconds, listen);
            scope.Undo("owner request ticket", request.Ticket.Cancel);
            return request;
        }

        private static IEnumerator Finish(TestContext ctx, Submission send, OwnerAnswerKind kind,
            long? owner = null, long? connection = null, string reason = null)
        {
            yield return Waits.Until(ctx, () => send.Finals.Count > 0, 7f, $"{send.Id} gets a final answer");
            if (send.Finals.Count == 0) yield break;
            var answer = send.Finals[0].Answer;
            ctx.AssertEqual(answer.RequestId, send.Id, "final request ID");
            ctx.AssertEqual(answer.Kind, kind, "final kind");
            if (owner.HasValue) ctx.AssertEqual(answer.OwnerSeen, owner.Value, "final OwnerSeen");
            if (connection.HasValue) ctx.AssertEqual(answer.Connection.Peer, connection.Value, "final Connection.Peer");
            if (reason != null) ctx.AssertEqual(answer.Reason, reason, "final reason");
            if (kind == OwnerAnswerKind.Admitted) ctx.Assert(answer.Reply.SequenceEqual(Reply), "admitted reply bytes");
            ctx.Assert(!send.Ticket.Pending, "answered ticket has cleared Pending");
        }

        private static void CheckEnd(TestContext ctx, OwnerAnswer answer, Guid id, string reason, long peer, long? connection = null)
        {
            ctx.AssertEqual(answer.RequestId, id, "end request ID");
            ctx.AssertEqual(answer.Kind, OwnerAnswerKind.Ended, "end kind");
            ctx.AssertEqual(answer.Reason, reason, "end reason");
            ctx.AssertEqual(answer.OwnerSeen, peer, "end OwnerSeen");
            if (connection.HasValue) ctx.AssertEqual(answer.Connection.Peer, connection.Value, "end Connection.Peer");
        }

        private static void CheckIdentity(TestContext ctx, PeerIdentity from, long peer, long player, ObjectKey character,
            string platform = "", string reportedPlatform = "", PeerBackend backend = PeerBackend.Other)
        {
            ctx.AssertEqual(from.Peer, peer, "From.Peer");
            ctx.AssertEqual(from.ReportedPlayerId, player, "From.ReportedPlayerId");
            ctx.AssertEqual(from.ReportedCharacter, character, "From.ReportedCharacter");
            ctx.AssertEqual(from.ReportedCharacter.IsValid, character.IsValid, "From.ReportedCharacter.IsValid");
            ctx.AssertEqual(from.PlatformUser, platform ?? "", "From.PlatformUser");
            ctx.AssertEqual(from.ReportedPlatformUser, reportedPlatform ?? "", "From.ReportedPlatformUser");
            ctx.AssertEqual(from.Backend, backend, "From.Backend");
        }

        private sealed class Problems : ILogListener
        {
            private readonly List<string> faults = new List<string>();
            private int intentionalWarnings;

            internal Problems() => BepInEx.Logging.Logger.Listeners.Add(this);

            internal int Faults { get { lock (faults) return faults.Count; } }
            internal int IntentionalWarnings { get { lock (faults) return intentionalWarnings; } }

            public void LogEvent(object sender, LogEventArgs e)
            {
                if (e.Source?.SourceName != "Volund") return;
                string message = e.Data?.ToString() ?? "";
                lock (faults)
                {
                    if (e.Level == LogLevel.Warning && message.Contains(ThrowMarker) && !message.Contains("disabled after a fault"))
                        intentionalWarnings++;
                    else if ((e.Level & (LogLevel.Error | LogLevel.Fatal)) != 0 ||
                        message.Contains(FaultLine) ||
                        message.Contains("Exception", StringComparison.Ordinal))
                        faults.Add($"{e.Level}: {message}");
                }
            }

            internal void AssertClean(TestContext ctx)
            {
                lock (faults)
                    ctx.AssertEqual(faults.Count, 0, $"Volund exception and owner-request fault lines ({string.Join(" | ", faults)})");
            }

            public void Dispose() => BepInEx.Logging.Logger.Listeners.Remove(this);
        }

        private static List<string> ReadProcessLog() => LogFile.ReadLines();

        private static string FindLogFault()
        {
            var lines = ReadProcessLog();
            if (lines == null) return null;
            foreach (string line in lines)
            {
                // The harness's own lines carry each scenario's log, which can name an exception a scenario expects.
                if (BodyHoldScenarios.ScenarioLine(line)) continue;
                if (line.Contains(FaultLine)) return line;
                if (line.Contains("Volund") && line.Contains("Exception") && !line.Contains(ThrowMarker)) return line;
            }
            return null;
        }

        private static bool Start(TestContext ctx)
        {
            // Version.cs:172-191 supplies the running build's game version.
            ctx.Log("game version " + global::Version.GetVersionString());
            bool usable = Api.GetStatus(ServiceNames.OwnerRequests).IsUsable;
            ctx.Assert(usable, "owner requests usable at start");
            return usable;
        }

        private static void CheckLocalClean(TestContext ctx, Problems log)
        {
            log.AssertClean(ctx);
            string logFault = FindLogFault();
            ctx.Assert(logFault == null, "no Volund exception or owner-request fault in process log" + (logFault != null ? ": " + logFault : ""));
            ctx.Assert(Api.GetStatus(ServiceNames.OwnerRequests).IsUsable, "owner requests still usable at end");
            ctx.Assert(SelfCheckReport.Read(out string error) != null, error ?? "Volund self-check report is readable");
        }

        // ---------------------------------------------------------------- game helpers: unload, sweep and clean hold

        // ZDOMan.GetZDO resolves a ZDOID to its record (ZDOMan.cs:806-817, server ZDOMan.cs:789-800).
        private static ZDO Record(ZDOID id) => ZDOMan.instance?.GetZDO(id);

        // ZNetScene.RemoveObjects resets the view, destroys the object and removes the scene entry (ZNetScene.cs:288-319).
        // A persistent ZDO survives this even when the local machine is the owner.
        private static bool IsUnloaded(ZDOID id) => Record(id) != null && !ZNetScene.instance.FindInstance(id);

        private static bool FindZone(TestContext ctx, ZDO target, bool forSweep, out Vector2s chosen)
        {
            Vector2s sector = ZoneSystem.GetZone(target.GetPosition());
            var distance = ZNet.instance.GetSyncedSimulationDistance();
            var near = new SimulationDistance(distance.NearSimulationDistance, 0, distance.IsClassic);
            var records = new List<ZDO>();
            // A creature is simulated only in the near list. The ownership sweep and scene both use FindSectorObjects
            // (ZDOMan.cs:953-979, 1194-1262; ZNetScene.cs:360-368, 375-412). Pick a zone on the requested side.
            int minRing = forSweep ? 1 : distance.TotalSimulationDistance + 2;
            int maxRing = forSweep ? distance.NearSimulationDistance : minRing + 2;
            for (int ring = minRing; ring <= maxRing; ring++)
            for (int x = -ring; x <= ring; x++)
            for (int z = -ring; z <= ring; z++)
            {
                if (Math.Max(Math.Abs(x), Math.Abs(z)) != ring) continue;
                var zone = new Vector2s(sector.x + x, sector.y + z);
                if (ZNetScene.InActiveArea(target.GetPosition(), zone)) continue;
                if (forSweep)
                {
                    records.Clear();
                    ZDOMan.instance.FindSectorObjects(zone, near, records);
                    if (!records.Contains(target)) continue;
                }
                chosen = zone;
                return true;
            }
            chosen = default;
            ctx.Fail(forSweep
                ? "no zone outside the ownership boundary with the creature in sweep range"
                : "no zone outside the creature's loaded area");
            return false;
        }

        private static Vector3 AirPoint(Vector2s zone)
        {
            Vector3 point = ZoneSystem.GetZonePos(zone);
            // WorldGenerator.GetHeight evaluates terrain even before the zone loads (WorldGenerator.cs:981-996).
            float terrain = WorldGenerator.instance != null ? WorldGenerator.instance.GetHeight(point) : 0f;
            float water = ZoneSystem.instance != null ? ZoneSystem.instance.m_waterLevel : 30f;
            point.y = Mathf.Max(terrain, water) + 15f;
            return point;
        }

        private static readonly FieldInfo MaxAirAltitude = AccessTools.Field(typeof(Character), "m_maxAirAltitude");

        /// <summary>
        /// Holds the local player above terrain and water at a chosen zone so the scene load centre moves cleanly
        /// without starting a concurrent teleport or waiting on distant terrain generation. Updates the player's own
        /// ZDO position before ZNet.SetReferencePosition so ZNetScene.RemoveObjects (ZNetScene.cs:288-319) never
        /// destroys the local player before Player.LateUpdate (Player.cs:1656-1667) runs.
        /// </summary>
        private sealed class AwayHold : IDisposable
        {
            private readonly Player player;
            private readonly Rigidbody body;
            private readonly ZNet net;
            private readonly bool hadGravity;
            private readonly bool hadGod;
            private Vector3 target;
            private bool disposed;

            internal AwayHold(Player player, Vector3 target)
            {
                this.player = player;
                body = player.GetComponent<Rigidbody>();
                net = ZNet.instance;
                this.target = target;
                hadGravity = body != null && body.useGravity;
                hadGod = player.InGodMode();
                if (!hadGod) player.SetGodMode(true);
                s_awayHold = this;
                Apply();
            }

            internal void MoveTo(Vector3 next)
            {
                if (disposed) return;
                target = next;
                Apply();
            }

            internal void Tick()
            {
                if (!disposed) Apply();
            }

            private void Apply()
            {
                if (!player || Player.m_localPlayer != player || !net || ZNet.instance != net) return;
                if (body)
                {
                    body.useGravity = false;
                    body.linearVelocity = Vector3.zero;
                    body.angularVelocity = Vector3.zero;
                    body.position = target;
                }
                player.transform.position = target;
                // Character.m_maxAirAltitude is protected (Character.cs:432); reset it so landing takes no fall damage.
                MaxAirAltitude?.SetValue(player, target.y);
                var view = player.GetComponent<ZNetView>();
                var zdo = view != null && view.IsValid() ? view.GetZDO() : null;
                if (zdo != null && zdo.IsOwner()) zdo.SetPosition(target);
                net.SetReferencePosition(target);
                Physics.SyncTransforms();
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (ReferenceEquals(s_awayHold, this)) s_awayHold = null;
                if (body)
                {
                    body.useGravity = hadGravity;
                    body.linearVelocity = Vector3.zero;
                    body.angularVelocity = Vector3.zero;
                }
                if (player && Player.m_localPlayer == player)
                {
                    MaxAirAltitude?.SetValue(player, player.transform.position.y);
                    if (!hadGod && player.InGodMode()) player.SetGodMode(false);
                }
            }
        }

        private static bool ClaimReady(Character creature) =>
            creature && creature.IsOnGround() && CreatureBodies.CanClaim(creature, HandlerSource);

        // ---------------------------------------------------------------- 1. owner-request.local

        private static string Thrown(Action call)
        {
            try { call(); return null; }
            catch (Exception e) { return e.GetType().Name + ": " + e.Message; }
        }

        // docs/owner-requests-gates.md, owner-request.local-outage. The outage stops owner requests on this machine as a
        // fault would; once it ends the router starts afresh, as at plugin start: the handler from before is gone, the
        // same source registers again and answers, and a call in the gap between an outage's end and the fresh start gets
        // the documented unavailable exception, never a null reference.
        private static IEnumerator OutageRestart(TestContext ctx)
        {
            if (!Start(ctx)) yield break;
            using var scope = Scope.Open(ctx);
            var log = scope.Add("Volund log", new Problems());
            var before = new Calls();
            scope.Add("owner handler from before", OwnerRequests.Handle(HandlerSource, before.Handle));
            Character creature = null;
            yield return Creatures.Spawn(ctx, Creatures.Boar, Creatures.Beside(ctx), c => creature = c);
            if (creature == null) yield break;
            var key = Peers.KeyOf(creature);
            long me = Peers.Local;

            Submission during;
            using (TestOutages.Inject(HandlerSource, ServiceNames.OwnerRequests, "owner-request.local-outage"))
            {
                TestOutages.Deliver();
                ctx.Assert(!Api.IsUsable(ServiceNames.OwnerRequests), "owner requests unusable during the outage");
                string thrown = Thrown(() => OwnerRequests.Handle(GapSource, _ => OwnerVerdict.Admit()).Dispose());
                ctx.Assert(thrown != null && thrown.StartsWith(nameof(ServiceUnavailableException)),
                    "Handle during the outage throws ServiceUnavailableException: " + (thrown ?? "nothing thrown"));
                during = Send(scope, key);
                yield return Finish(ctx, during, OwnerAnswerKind.Unavailable);
                // A Volund update runs during the outage and closes the router.
                yield return null;
            }
            ctx.Assert(Api.IsUsable(ServiceNames.OwnerRequests), "owner requests usable once the handle is disposed");
            var after = new Calls();
            IDisposable fresh = null;
            string again = Thrown(() => fresh = OwnerRequests.Handle(HandlerSource, after.Handle));
            ctx.Assert(again == null, "the same source registers again at once after the outage: " + (again ?? "ok"));
            if (fresh == null) yield break;
            scope.Add("owner handler after", fresh);
            var answered = Send(scope, key);
            yield return Finish(ctx, answered, OwnerAnswerKind.Admitted, me, me);
            ctx.AssertEqual(after.Count(answered.Id), 1, "the handler registered after the outage answered");
            ctx.AssertEqual(before.Entries.Count, 0, "the handler from before never ran");

            // An outage that ends before any Volund update ran: until the next update the entry says unavailable.
            TestOutages.Inject(HandlerSource, ServiceNames.OwnerRequests, "owner-request.local-outage, ended at once").Dispose();
            ctx.Assert(Api.IsUsable(ServiceNames.OwnerRequests), "usable again");
            string gap = Thrown(() => OwnerRequests.Handle(GapSource, _ => OwnerVerdict.Admit()).Dispose());
            ctx.Assert(gap != null && gap.StartsWith(nameof(ServiceUnavailableException)),
                "Handle before the next update throws ServiceUnavailableException, never a null reference: " + (gap ?? "nothing thrown"));
            yield return null;
            yield return null;
            string next = Thrown(() => OwnerRequests.Handle(GapSource, _ => OwnerVerdict.Admit()).Dispose());
            ctx.Assert(next == null, "Handle after the next update succeeds: " + (next ?? "ok"));
            log.AssertClean(ctx);
        }

        private static IEnumerator Local(TestContext ctx)
        {
            if (!Start(ctx)) yield break;
            using var scope = Scope.Open(ctx);
            var log = scope.Add("Volund log", new Problems());
            var calls = new Calls();
            var tickets = new List<Submission>();
            scope.Add("owner handler", OwnerRequests.Handle(HandlerSource, calls.Handle));

            Character creature = null;
            yield return Creatures.Spawn(ctx, Creatures.Boar, Creatures.Beside(ctx), c => creature = c);
            if (creature == null) yield break;
            var key = Peers.KeyOf(creature);
            long me = Peers.Local;

            // Admitted local request: deferred past Send, exact identity and reply.
            int frame = Time.frameCount;
            var first = Send(scope, key);
            tickets.Add(first);
            ctx.Assert(first.Ticket.Pending, "Send returns a pending ticket");
            ctx.AssertEqual(calls.Entries.Count, 0, "no handler inside Send");
            ctx.AssertEqual(first.Finals.Count, 0, "no answer inside Send");
            yield return Finish(ctx, first, OwnerAnswerKind.Admitted, me, me);
            var request = calls.Once(ctx, first.Id, creature, key, Payload);
            if (request == null) yield break;
            ctx.Assert(calls.Entries[0].Frame > frame, "handler runs on a later frame");
            ctx.Assert(first.Finals[0].Frame > frame, "answer runs on a later frame");
            // Player.GetPlayerID reads the owned character's player ID (Player.cs:754-761).
            CheckIdentity(ctx, request.From, me, ctx.Player.GetPlayerID(), Peers.KeyOf(ctx.Player));

            // Consumer refusal, unregistered source, and throwing handler.
            calls.Decide = _ => OwnerVerdict.Refuse("busy");
            var busy = Send(scope, key);
            tickets.Add(busy);
            yield return Finish(ctx, busy, OwnerAnswerKind.Refused, me, me, "busy");

            var missing = Send(scope, key, source: MissingSource);
            tickets.Add(missing);
            yield return Finish(ctx, missing, OwnerAnswerKind.Refused, me, me, "NoHandler");

            calls.Decide = _ => throw new InvalidOperationException(ThrowMarker);
            var throws = Send(scope, key);
            tickets.Add(throws);
            yield return Finish(ctx, throws, OwnerAnswerKind.Refused, me, me, "Handler failed");
            ctx.AssertEqual(log.IntentionalWarnings, 1, "one warning for the throwing handler");
            calls.Decide = _ => OwnerVerdict.Admit(Reply);

            // Invalid payload and timeouts each answer Unavailable on a later update without invoking the handler.
            frame = Time.frameCount;
            var invalid = new[]
            {
                Send(scope, key, payload: new byte[513]),
                Send(scope, key, seconds: 0f),
                Send(scope, key, seconds: 10.5f)
            };
            tickets.AddRange(invalid);
            foreach (var bad in invalid) ctx.AssertEqual(bad.Finals.Count, 0, "invalid request does not answer inside Send");
            foreach (var bad in invalid)
            {
                yield return Finish(ctx, bad, OwnerAnswerKind.Unavailable);
                if (bad.Finals.Count != 0) ctx.Assert(bad.Finals[0].Frame > frame, "invalid request answers on a later frame");
            }

            // Nine sends in one frame: eight answered normally, ninth RateLimited.
            var burst = Enumerable.Range(0, 9).Select(_ => Send(scope, key)).ToArray();
            tickets.AddRange(burst);
            for (int i = 0; i < burst.Length; i++)
                yield return Finish(ctx, burst[i], i < 8 ? OwnerAnswerKind.Admitted : OwnerAnswerKind.RateLimited,
                    i < 8 ? (long?)me : 0L, i < 8 ? (long?)me : 0L);

            // Cancel right after Send: Unavailable once, handler never runs.
            var cancelled = Send(scope, key);
            tickets.Add(cancelled);
            cancelled.Ticket.Cancel();
            yield return Finish(ctx, cancelled, OwnerAnswerKind.Unavailable);
            yield return null;

            // NotifyEnded inside admitting handler has no effect; later frame delivers Ended once.
            calls.Decide = r =>
            {
                OwnerRequests.NotifyEnded(r, "inside handler");
                return OwnerVerdict.Admit(Reply);
            };
            var effect = Send(scope, key, listen: true);
            tickets.Add(effect);
            yield return Finish(ctx, effect, OwnerAnswerKind.Admitted, me, me);
            var admitted = calls.Once(ctx, effect.Id, creature, key, Payload);
            yield return null;
            ctx.AssertEqual(effect.Ends.Count, 0, "NotifyEnded inside the admitting handler has no effect");
            OwnerRequests.NotifyEnded(admitted, "done");
            yield return Waits.Until(ctx, () => effect.Ends.Count > 0, 5f, "the host receives the later end");
            if (effect.Ends.Count != 0) CheckEnd(ctx, effect.Ends[0], effect.Id, "done", me, me);
            calls.Decide = _ => OwnerVerdict.Admit(Reply);

            // Sweep owner to 0, then unload the zone: OwnerChanged with OwnerSeen == 0 and handler count 0.
            var data = creature.GetComponent<ZNetView>().GetZDO();
            var id = data.m_uid;
            ctx.Assert(data.Persistent, "the creature ZDO is persistent so it survives unload (ZNetScene.cs:313)");
            if (ctx.Failed || !FindZone(ctx, data, forSweep: true, out var edgeZone) ||
                !FindZone(ctx, data, forSweep: false, out var farZone)) yield break;

            // Only records in the sweep's search have their owner cleared (ZDOMan.cs:924-979).
            // First hold in a ring-2 zone (outside InActiveArea, inside NearSimulationDistance) until the sweep clears it,
            // then move past TotalSimulationDistance so ZNetScene.RemoveObjects unloads the creature (ZNetScene.cs:288-319).
            var away = scope.Add("away hold for sweep and unload", new AwayHold(ctx.Player, AirPoint(edgeZone)));
            yield return Waits.Until(ctx, () => Record(id)?.GetOwner() == 0L, 8f, "the host's ownership sweep clears the record");
            if (ctx.Failed) yield break;
            away.MoveTo(AirPoint(farZone));
            yield return Waits.Until(ctx, () => IsUnloaded(id), 5f, "the swept creature unloads and its record remains");
            if (ctx.Failed) yield break;
            ctx.AssertEqual(Record(id).GetOwner(), 0L, "the unloaded record is still unowned");
            var unloaded = Send(scope, key);
            tickets.Add(unloaded);
            yield return Finish(ctx, unloaded, OwnerAnswerKind.OwnerChanged, 0L, 0L);

            away.Dispose();
            yield return ctx.TeleportHome();

            foreach (var send in tickets)
            {
                bool invokes = send == first || send == busy || send == throws || send == effect || burst.Take(8).Contains(send);
                ctx.AssertEqual(calls.Count(send.Id), invokes ? 1 : 0, $"handler count for {send.Id}");
                ctx.AssertEqual(send.Finals.Count, 1, $"one final for {send.Id}");
            }
            ctx.AssertEqual(calls.Entries.Count, 12, "total handler calls");
            ctx.AssertEqual(effect.Ends.Count, 1, "one end notice");
            ctx.AssertEqual(log.IntentionalWarnings, 1, "throwing handler warning count remains one");
            CheckLocalClean(ctx, log);
        }

        // ---------------------------------------------------------------- server-side fixture query

        private sealed class ServerFixture : IDisposable
        {
            internal readonly long Sender;
            internal readonly Calls Calls = new Calls();
            internal readonly Problems Log = new Problems();
            internal Submission Request;
            internal IDisposable Handler;

            internal ServerFixture(long sender) => Sender = sender;

            public void Dispose()
            {
                Request?.Ticket.Cancel();
                Handler?.Dispose();
                Log.Dispose();
                if (ReferenceEquals(s_server, this)) s_server = null;
            }
        }

        private static string ServerCommand(long sender, string[] args, ServerAnswer answer)
        {
            if (!Observe.IsDedicated || args.Length == 0) return "requires a dedicated server";
            switch (args[0])
            {
                case "begin":
                    if (s_server != null) return "owner request fixture already active";
                    bool usable = Api.GetStatus(ServiceNames.OwnerRequests).IsUsable;
                    answer.Put("usable", usable).Put("version", global::Version.GetVersionString());
                    if (!usable) return null;
                    var fixture = new ServerFixture(sender);
                    try
                    {
                        fixture.Handler = OwnerRequests.Handle(HandlerSource, fixture.Calls.Handle);
                        answer.Put("hold", ServerFixtures.Hold("owner request server fixture", fixture));
                        s_server = fixture;
                    }
                    catch
                    {
                        fixture.Dispose();
                        throw;
                    }
                    return null;
                case "find-reloaded":
                case "destroy-reloaded":
                    return Reloaded(args, answer);
            }

            var state = s_server;
            if (state == null || state.Sender != sender) return "no owner request fixture for this peer";
            switch (args[0])
            {
                case "identity":
                    bool known = Peers.TryIdentify(sender, out var who);
                    answer.Put("known", known).Put("peer", who.Peer).Put("platform", who.PlatformUser)
                        .Put("reportedPlatform", who.ReportedPlatformUser).Put("backend", who.Backend.ToString())
                        .Put("player", who.ReportedPlayerId)
                        .Put("charUser", who.ReportedCharacter.User).Put("charId", (long)who.ReportedCharacter.Id);
                    return null;
                case "status":
                    answer.Put("handlerCalls", state.Calls.Entries.Count)
                        .Put("faults", state.Log.Faults)
                        .Put("logFault", FindLogFault() ?? "")
                        .Put("usable", Api.GetStatus(ServiceNames.OwnerRequests).IsUsable)
                        .Put("report", SelfCheckReport.Read(out _) != null);
                    var request = state.Request;
                    if (request == null) return null;
                    answer.Put("finals", request.Finals.Count).Put("ends", request.Ends.Count);
                    if (request.Finals.Count > 0) Describe(answer, "final", request.Finals[0].Answer);
                    if (request.Ends.Count > 0) Describe(answer, "end", request.Ends[0]);
                    return null;
                case "record":
                case "send":
                    if (args.Length < 3 ||
                        !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long user) ||
                        !uint.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint index))
                        return "expected the record's user and object counter";
                    // ZDOMan.GetZDO resolves a ZDOID into a record (server ZDOMan.cs:789-800).
                    var data = Record(new ZDOID(user, index));
                    answer.Put("exists", data != null)
                        .Put("owner", data?.GetOwner() ?? 0L)
                        .Put("dataRevision", data != null ? (long)data.DataRevision : -1L)
                        .Put("ready", Peers.Ready.Contains(sender))
                        .Put("local", Peers.Local);
                    if (args[0] == "record") return null;
                    if (args.Length != 4 || (args[3] != "end" && args[3] != "final")) return "expected end or final";
                    bool taggedFixture = data != null && (FixtureScenery.Marked(data) || !string.IsNullOrEmpty(data.GetString(RestartTag)));
                    if (!taggedFixture) return "the target record is missing or is not a test fixture";
                    if (state.Request?.Ticket.Pending == true) return "an earlier server request is pending";
                    state.Request?.Ticket.Cancel();
                    // Build the ObjectKey from the server's own ZDOID, as the gate specifies.
                    var key = Key(data.m_uid);
                    state.Request = new Submission(HandlerSource, key, Payload, 5f, args[3] == "end");
                    answer.Put("id", state.Request.Id.ToString("D"));
                    return null;
                default:
                    return "unknown owner request fixture command";
            }
        }

        private static void Describe(ServerAnswer answer, string prefix, OwnerAnswer value)
        {
            answer.Put(prefix + ".id", value.RequestId.ToString("D")).Put(prefix + ".kind", value.Kind.ToString())
                .Put(prefix + ".owner", value.OwnerSeen).Put(prefix + ".connection", value.Connection.Peer)
                .Put(prefix + ".reason", value.Reason).Put(prefix + ".bytes", Convert.ToBase64String(value.Reply));
        }

        private static ObjectKey Key(ZDOID id) => new ObjectKey(id.UserID, id.ID);

        private static IEnumerator Begin(TestContext ctx, Action<string> held)
        {
            ServerReply reply = null;
            yield return s_query.Ask(ctx, new[] { "begin" }, r => reply = r);
            if (reply == null) yield break;
            ctx.Log("dedicated server game version " + reply.Text("version"));
            ctx.AssertEqual(reply.Bool("usable"), true, "owner requests usable at start on the server");
            if (reply.Has("hold")) held(reply.Text("hold"));
        }

        private static IEnumerator WithServer(TestContext ctx, Func<Scope, IEnumerator> body)
        {
            if (!HarnessMode.ClientOfServer)
            {
                ctx.Skip("needs a dedicated server");
                yield break;
            }
            if (!Start(ctx)) yield break;
            using var scope = Scope.Open(ctx);
            var log = scope.Add("Volund log", new Problems());
            string held = null;
            yield return Begin(ctx, id => held = id);
            if (held == null) yield break;
            yield return body(scope);
            CheckLocalClean(ctx, log);
            if (ServerLink.Connected)
            {
                ServerReply status = null;
                yield return s_query.Ask(ctx, new[] { "status" }, r => status = r);
                CheckServerClean(ctx, status);
                yield return ServerFixtures.Release(ctx, held);
            }
        }

        private static void CheckServerClean(TestContext ctx, ServerReply status)
        {
            if (status == null) return;
            ctx.AssertEqual(status.Long("faults"), 0L, "no server Volund exception or owner-request fault lines");
            string logFault = status.Text("logFault");
            ctx.AssertEqual(logFault, "", "no server Volund exception or owner-request fault in process log");
            ctx.AssertEqual(status.Bool("usable"), true, "owner requests still usable on server");
            ctx.AssertEqual(status.Bool("report"), true, "server self-check report readable");
            // The dedicated server's reference position prevents Character instantiation (server Game.cs:667-675).
            ctx.AssertEqual(status.Long("handlerCalls"), 0L, "server handler calls");
        }

        private static IEnumerator WaitForServerOwner(TestContext ctx, ObjectKey key, long client)
        {
            yield return Waits.Until(ctx, () => Peers.Ready.Count > 0, 10f, "client sees server in Peers.Ready");
            if (ctx.Failed) yield break;
            yield return Poll(ctx, RecordArgs("record", key),
                r => r.Bool("exists") == true && r.Long("owner") == client && r.Bool("ready") == true,
                "the server has the creature record, names the client as owner and sees a ready peer", _ => { });
        }

        private static string[] RecordArgs(string verb, ObjectKey key, params string[] extra) =>
            new[] { verb, Observe.Text(key.User), Observe.Text(key.Id) }.Concat(extra).ToArray();

        private static IEnumerator Poll(TestContext ctx, string[] args, Func<ServerReply, bool> ready, string what,
            Action<ServerReply> got, float timeoutSeconds = 10f)
        {
            float deadline = Time.realtimeSinceStartup + timeoutSeconds;
            do
            {
                ServerReply reply = null;
                yield return s_query.Ask(ctx, args, r => reply = r, 3f);
                if (reply == null) yield break;
                if (ready(reply))
                {
                    got(reply);
                    yield break;
                }
                yield return null;
            } while (Time.realtimeSinceStartup < deadline);
            ctx.Fail(what + " was not observed");
        }

        private static IEnumerator SubmitServer(TestContext ctx, ObjectKey key, bool listen,
            Action<Guid, long, long?> started)
        {
            ServerReply reply = null;
            yield return s_query.Ask(ctx, RecordArgs("send", key, listen ? "end" : "final"), r => reply = r);
            if (reply == null) yield break;
            if (Guid.TryParse(reply.Text("id"), out Guid id) && reply.Long("local") is long server)
                started(id, server, reply.Long("owner"));
            else ctx.Fail("server submission did not return a ticket and a server peer ID");
        }

        private static void CheckServerAnswer(TestContext ctx, ServerReply reply, Guid id, string prefix,
            OwnerAnswerKind kind, long? owner = null, long? connection = null, string reason = null)
        {
            string count = prefix == "final" ? "finals" : "ends";
            ctx.AssertEqual(reply.Long(count), 1L, "server " + count);
            if (reply.Long(count) == 0) return;
            ctx.AssertEqual(reply.Text(prefix + ".id"), id.ToString("D"), "server " + prefix + " request ID");
            ctx.AssertEqual(reply.Text(prefix + ".kind"), kind.ToString(), "server " + prefix + " kind");
            if (owner.HasValue) ctx.AssertEqual(reply.Long(prefix + ".owner"), owner, "server " + prefix + " OwnerSeen");
            if (connection.HasValue) ctx.AssertEqual(reply.Long(prefix + ".connection"), connection, "server " + prefix + " Connection.Peer");
            if (reason != null) ctx.AssertEqual(reply.Text(prefix + ".reason"), reason, "server " + prefix + " reason");
            if (kind == OwnerAnswerKind.Admitted)
                ctx.AssertEqual(reply.Text(prefix + ".bytes"), Convert.ToBase64String(Reply), "server admitted reply bytes");
        }

        // ---------------------------------------------------------------- 2. server.owner-request.from-server (explicit)

        private sealed class ClaimRun
        {
            internal BodyLease Lease;
            internal Vector3 Direction;
            internal int StepCalls;
            internal readonly List<(MotionEnd Reason, int Frame)> Ends = new List<(MotionEnd, int)>();

            internal bool Acquire(TestContext ctx, Scope scope, Character creature, OwnerRequest request, bool notify)
            {
                // Scene lookup can return a replica. Recheck exact incarnation and ownership before claiming
                // (ZNetScene.cs:321-347, ZNetView.cs:227-265).
                var id = new ZDOID(request.Target.User, request.Target.Id);
                var view = creature ? creature.GetComponent<ZNetView>() : null;
                if (!creature || !ReferenceEquals(ZNetScene.instance.FindInstance(id), creature.gameObject) ||
                    view == null || !view.IsValid() || !view.IsOwner())
                {
                    ctx.Fail("queued claim no longer has the same owned creature");
                    return false;
                }

                // Drive toward the clear home point (with +X fallback) so terrain obstacles do not block the test move.
                Vector3 toward = ctx.HomePosition - creature.transform.position;
                toward.y = 0f;
                Direction = toward.sqrMagnitude > 0.01f ? toward.normalized : Vector3.right;
                var velocity = new NVector(Direction.x * 2f, 0f, Direction.z * 2f);

                Lease = scope.Add("creature claim", CreatureBodies.Claim(creature, HandlerSource, (_, _) =>
                {
                    StepCalls++;
                    return velocity;
                }, reason =>
                {
                    Ends.Add((reason, Time.frameCount));
                    if (notify) OwnerRequests.NotifyEnded(request, "unloaded");
                }));
                bool active = Lease?.Activate() == true;
                ctx.Assert(active, "admitted request activates its queued creature claim");
                return active;
            }
        }

        private static IEnumerator ServerAdmission(TestContext ctx, Scope scope, Character creature, bool listen,
            Action<Guid, ClaimRun, Calls> got)
        {
            yield return Waits.Until(ctx, () => ClaimReady(creature), 5f, "creature is on the ground and claimable");
            if (ctx.Failed) yield break;

            var calls = new Calls();
            calls.Decide = r =>
            {
                // Queue claim acquisition rather than claiming inside the handler's callback guard.
                calls.QueuedClaims.Enqueue((r, Time.frameCount));
                return OwnerVerdict.Admit(Reply);
            };
            scope.Add("client owner handler", OwnerRequests.Handle(HandlerSource, calls.Handle));

            var key = Peers.KeyOf(creature);
            long me = Peers.Local;
            yield return WaitForServerOwner(ctx, key, me);
            if (ctx.Failed) yield break;

            Guid ticket = Guid.Empty;
            long server = 0;
            yield return SubmitServer(ctx, key, listen, (id, peer, owner) =>
            {
                ticket = id;
                server = peer;
                ctx.AssertEqual(owner, me, "server resolves the creature to this client");
            });
            if (ticket == Guid.Empty) yield break;

            yield return Waits.Until(ctx, () => calls.QueuedClaims.Count > 0, 7f, "dedicated server's request reaches the client handler");
            var request = calls.Once(ctx, ticket, creature, key, Payload);
            if (request == null) yield break;
            CheckIdentity(ctx, request.From, server, 0L, default);

            var (queuedRequest, handledFrame) = calls.QueuedClaims.Dequeue();
            ctx.Assert(ReferenceEquals(queuedRequest, request), "queued claim carries the admitted request");
            // Consume queued work on a later frame, outside the handler callback. Character.UpdateWalking drives motion (Character.cs:1614).
            while (Time.frameCount <= handledFrame) yield return null;
            var claim = new ClaimRun();
            Vector3 before = creature.transform.position;
            if (!claim.Acquire(ctx, scope, creature, queuedRequest, listen)) yield break;
            yield return Waits.Until(ctx, () => claim.Lease.CommandsApplied > 0 && creature &&
                Vector3.Dot(creature.transform.position - before, claim.Direction) > 0.12f,
                5f, "the creature moves in the claim's commanded direction");

            ServerReply final = null;
            yield return Poll(ctx, new[] { "status" }, r => r.Long("finals") > 0, "server final for the loaded creature", r => final = r);
            if (final == null) yield break;
            CheckServerAnswer(ctx, final, ticket, "final", OwnerAnswerKind.Admitted, me, me);
            CheckServerClean(ctx, final);
            ctx.AssertEqual(calls.Count(ticket), 1, "one client handler call after the server receives its final");
            ctx.AssertEqual(calls.Entries.Count, 1, "all observed client handler calls belong to this request");
            if (listen) ctx.AssertEqual(final.Long("ends"), 0L, "no end before the creature unloads");
            got(ticket, claim, calls);
        }

        private static IEnumerator FromServer(TestContext ctx)
        {
            if (!HarnessMode.ClientOfServer)
            {
                ctx.Skip("needs a dedicated server");
                yield break;
            }
            string restartTag = Guid.NewGuid().ToString("N");
            ObjectKey original = default;
            long serverBefore = 0;
            yield return WithServer(ctx, scope => BeforeRestart(ctx, scope, restartTag, (key, server) =>
            {
                original = key;
                serverBefore = server;
            }));
            if (ctx.Failed || !original.IsValid) yield break;

            Run.ExpectDisconnect();
            ServerLink.Reply restart = null;
            yield return ServerLink.Query("restart", Array.Empty<string>(), r => restart = r);
            if (restart?.Ok != true)
            {
                ctx.Fail("normal server restart was refused: " + (restart?.Error ?? "no reply"));
                yield break;
            }
            string problem = null;
            yield return AutoLoader.RejoinAfterLoss(error => problem = error, 180f);
            if (problem != null)
            {
                ctx.Fail("rejoin after the server restart: " + problem);
                yield break;
            }
            yield return ctx.TeleportHome();
            if (ctx.Failed) yield break;
            yield return WithServer(ctx, scope => AfterRestart(ctx, scope, restartTag, original, serverBefore));
            if (!ctx.Failed)
                ctx.Fail("dense-area repeat needs a reproducible run into a dense area and evidence that its world sync fills " +
                    "the server socket queue. Admitted before the deadline or NoAnswer at it, with at most one handler call, is unchecked");
        }

        private static IEnumerator BeforeRestart(TestContext ctx, Scope scope, string tag, Action<ObjectKey, long> ready)
        {
            // Spawn without FixtureScenery.Track because the client rejoins under a new peer ID after restart
            // (FixtureScenery checks creator == requester when RecoveryPlayer is absent). Cleaned by RemoveRestartFixture
            // and RecoverRestartFixtures instead.
            var go = ctx.SpawnPrefab(Creatures.Boar, Creatures.Beside(ctx));
            if (go == null) yield break;
            var creature = go.GetComponent<Character>();
            var view = go.GetComponent<ZNetView>();
            if (creature == null || view == null)
            {
                ctx.Fail("spawned Boar has no Character or ZNetView");
                yield break;
            }
            // Disabling BaseAI removes the creature from AI updates (BaseAI.cs:259-268).
            var ai = go.GetComponent<BaseAI>();
            if (ai != null) ai.enabled = false;
            yield return Waits.Until(ctx, () => creature && view && view.IsValid() && view.IsOwner(), 5f,
                "spawned restart Boar is valid and owned here");
            if (ctx.Failed) yield break;

            var data = view.GetZDO();
            ctx.Assert(data.Persistent, "the creature is saved with the world");
            if (ctx.Failed) yield break;

            // Persistent records get new IDs on world load (ZDO.cs:1318-1326, ZDOID.cs:11-17, 70-74).
            // The tag string survives in ZDOExtraData (ZDOExtraData.cs:658-675).
            data.Set(RestartTag, tag);
            ZDOMan.instance.ForceSendZDO(data.m_uid);
            yield return ServerAdmission(ctx, scope, creature, false, (_, _, _) => { });
            if (ctx.Failed) yield break;

            ServerReply tagged = null;
            // Wait for the tag to reach the server before allowing normal shutdown to save the world.
            yield return Poll(ctx, new[] { "find-reloaded", tag }, r => r.Bool("found") == true,
                "restart fixture tag is present on the server", r => tagged = r);
            if (tagged == null) yield break;
            var key = Peers.KeyOf(creature);
            ctx.AssertEqual(tagged.Text("key"), key.ToString(), "the server will save this exact fixture");
            if (tagged.Long("server") is long server) ready(key, server);
        }

        private static IEnumerator AfterRestart(TestContext ctx, Scope scope, string tag, ObjectKey original, long previousServer)
        {
            ServerReply tagged = null;
            yield return Poll(ctx, new[] { "find-reloaded", tag }, r => r.Bool("found") == true,
                "reloaded creature's persistent tag", r => tagged = r);
            if (tagged == null) yield break;
            if (tagged.Long("user") is not long user || tagged.Long("index") is not long index) yield break;
            var id = new ZDOID(user, (uint)index);
            var key = Key(id);
            ctx.Assert(key != original, "world load assigns a fresh ZDOID to the creature");
            ctx.Assert(tagged.Long("server") != previousServer, "the server is in a new session");

            Character reloaded = null;
            yield return Waits.Until(ctx, () =>
            {
                var instance = ZNetScene.instance.FindInstance(id);
                if (!instance) return false;
                var view = instance.GetComponent<ZNetView>();
                if (!view || !view.IsValid() || !view.IsOwner()) return false;
                var c = instance.GetComponent<Character>();
                if (!c) return false;
                var ai = c.GetComponent<BaseAI>();
                if (ai != null) ai.enabled = false;
                reloaded = c;
                return ClaimReady(c);
            }, 15f, "the reloaded creature is instantiated, owned by the client and claimable");
            if (reloaded == null)
            {
                yield return RemoveRestartFixture(ctx, tag);
                yield break;
            }
            ctx.AssertEqual(Peers.KeyOf(reloaded), key, "client and server use the reloaded key");
            yield return ServerAdmission(ctx, scope, reloaded, false, (_, _, _) => { });
            yield return RemoveRestartFixture(ctx, tag);
        }

        private static string Reloaded(string[] args, ServerAnswer answer)
        {
            bool destroy = args[0] == "destroy-reloaded";
            string tag = args.Length >= 2 ? args[1] : null;
            if (!destroy && (args.Length != 2 || !Guid.TryParseExact(tag, "N", out _))) return "expected the fixture token";
            if (destroy && tag != null && !Guid.TryParseExact(tag, "N", out _)) return "invalid fixture token";

            // ZDOExtraData.cs:658-675 indexes persistent strings; server ZDOMan.cs:509-541, 624-648 loads ZDOs by new ID.
            var records = ZDOExtraData.GetAllZDOIDsWithHash(ZDOExtraData.Type.String, RestartTag.GetStableHashCode())
                .Select(Record)
                .Where(data => data != null && data.GetPrefab() == Creatures.Boar.GetStableHashCode() &&
                    (tag == null ? !string.IsNullOrEmpty(data.GetString(RestartTag)) : data.GetString(RestartTag) == tag))
                .ToArray();

            if (!destroy)
            {
                if (records.Length > 1) return "more than one restart fixture has this token";
                answer.Put("found", records.Length == 1);
                if (records.Length == 0) return null;
                var data = records[0];
                var key = Key(data.m_uid);
                answer.Put("key", key.ToString()).Put("user", key.User).Put("index", (long)key.Id).Put("server", Peers.Local);
                return null;
            }

            // World authority retires tagged records through ZDOMan.DestroyZDO (server ZDOMan.cs:964-986).
            foreach (var data in records)
            {
                data.SetOwner(ZDOMan.GetSessionID());
                ZDOMan.instance.DestroyZDO(data);
            }
            answer.Put("remaining", records.Length);
            return null;
        }

        private static IEnumerator RemoveRestartFixture(TestContext ctx, string tag)
        {
            ServerReply removed = null;
            yield return s_query.Ask(ctx, new[] { "destroy-reloaded", tag }, r => removed = r);
            if (removed == null) yield break;
            yield return Poll(ctx, new[] { "find-reloaded", tag }, r => r.Bool("found") == false,
                "restart fixture is gone", _ => { });
        }

        private static IEnumerator RecoverRestartFixtures(List<string> actions, Action<string> fatal)
        {
            if (!HarnessMode.ClientOfServer || !ServerLink.Connected) yield break;
            if (VolundFreeServer.SkipServerCleanup(actions)) yield break;
            ServerReply reply = null;
            yield return s_query.Send(new[] { "destroy-reloaded" }, r => reply = r);
            if (reply == null || reply.Error != null)
                actions.Add("owner-request restart fixture recovery: " + (reply?.Error ?? "no reply"));
            else if (reply.Values.TryGetValue("remaining", out string count) && count != "0")
                actions.Add($"removed {count} owner-request restart fixture(s) left by an earlier scenario");
        }

        // ---------------------------------------------------------------- 3. server.owner-request.unloaded

        private static IEnumerator Unloaded(TestContext ctx) => WithServer(ctx, scope => CheckUnloaded(ctx, scope));

        private static IEnumerator CheckUnloaded(TestContext ctx, Scope scope)
        {
            var calls = new Calls();
            scope.Add("client owner handler", OwnerRequests.Handle(HandlerSource, calls.Handle));

            Character creature = null;
            yield return Creatures.Spawn(ctx, Creatures.Boar, Creatures.Beside(ctx), c => creature = c);
            if (creature == null) yield break;
            var data = creature.GetComponent<ZNetView>().GetZDO();
            ctx.Assert(data.Persistent, "the creature ZDO is persistent so it survives unload (ZNetScene.cs:313)");
            var key = Peers.KeyOf(creature);
            long me = Peers.Local;
            yield return WaitForServerOwner(ctx, key, me);
            if (ctx.Failed || !FindZone(ctx, data, forSweep: false, out var farZone)) yield break;

            var id = data.m_uid;
            var away = scope.Add("away hold for unload", new AwayHold(ctx.Player, AirPoint(farZone)));
            yield return Waits.Until(ctx, () => IsUnloaded(id), 8f, "the creature's scene instance unloads");
            if (ctx.Failed) yield break;

            float unloadedAt = Time.realtimeSinceStartup;
            ctx.AssertEqual(Record(id).GetOwner(), me, "unloaded client record still names this client");
            var mine = Send(scope, key);
            Guid remote = Guid.Empty;
            // Submit both on the first observed unload frame, within 2 s of unload. A jump past the sweep's scan
            // leaves the server's copy naming this client (server ZDOMan.cs:907-962).
            yield return SubmitServer(ctx, key, false, (ticket, _, owner) =>
            {
                remote = ticket;
                ctx.AssertEqual(owner, me, "server copy still names the client at submission");
            });
            ctx.Assert(Time.realtimeSinceStartup - unloadedAt <= 2f, "server submission acknowledged within 2 s of unload");
            yield return Finish(ctx, mine, OwnerAnswerKind.OwnerChanged, me);
            if (remote == Guid.Empty) yield break;

            ServerReply final = null;
            yield return Poll(ctx, new[] { "status" }, r => r.Long("finals") > 0, "server final for unloaded target", r => final = r);
            if (final == null) yield break;
            ctx.Assert(IsUnloaded(id), "the creature remains unloaded through both final answers");
            CheckServerAnswer(ctx, final, remote, "final", OwnerAnswerKind.OwnerChanged);
            ctx.Assert(final.Long("final.owner") is long seen && (seen == me || seen == 0L),
                "server final OwnerSeen names the client or zero");

            yield return Waits.Never(ctx, () => calls.Entries.Count != 0 || mine.Finals.Count > 1, 1f,
                "neither request runs a handler, and the client final is unique");
            ctx.AssertEqual(mine.Finals.Count, 1, "one local final for the unloaded target");
            yield return s_query.Ask(ctx, new[] { "status" }, r =>
            {
                if (r != null) ctx.AssertEqual(r.Long("finals"), 1L, "one server final for the unloaded target");
            });

            away.Dispose();
            yield return ctx.TeleportHome();
        }

        // ---------------------------------------------------------------- 4. server.owner-request.rebuild

        private static IEnumerator Rebuild(TestContext ctx) => WithServer(ctx, scope => CheckRebuild(ctx, scope));

        private static void BeforeResetView(ZNetView __instance) => s_resetView?.Invoke(__instance);

        private static IEnumerator CheckRebuild(TestContext ctx, Scope scope)
        {
            Character creature = null;
            yield return Creatures.Spawn(ctx, Creatures.Boar, Creatures.Beside(ctx), c => creature = c);
            if (creature == null) yield break;
            var view = creature.GetComponent<ZNetView>();
            var data = view.GetZDO();
            ctx.Assert(data.Persistent, "the creature ZDO is persistent so it survives unload (ZNetScene.cs:313)");
            if (ctx.Failed) yield break;

            Guid ticket = Guid.Empty;
            ClaimRun claim = null;
            Calls calls = null;
            yield return ServerAdmission(ctx, scope, creature, true, (id, lease, c) => { ticket = id; claim = lease; calls = c; });
            if (ctx.Failed || claim == null || calls == null) yield break;

            var zdoid = data.m_uid;
            if (!FindZone(ctx, data, forSweep: false, out var farZone)) yield break;

            // ZNetScene.RemoveObjects calls ZNetView.ResetZDO before destroying the object and removing the scene entry
            // (ZNetScene.cs:308-318, ZNetView.cs:267-271). Sample write counters at that exact boundary.
            long commandsAtUnload = -1;
            int stepsAtUnload = -1;
            int unloadFrame = -1;
            var resetMethod = AccessTools.DeclaredMethod(typeof(ZNetView), nameof(ZNetView.ResetZDO))
                ?? throw new MissingMethodException(nameof(ZNetView), nameof(ZNetView.ResetZDO));
            var harmony = new Harmony(ScenarioPlugin.Guid + ".owner-unload");
            scope.Undo("remove view reset observer", () =>
            {
                s_resetView = null;
                harmony.UnpatchSelf();
            });
            s_resetView = resetting =>
            {
                if (!ReferenceEquals(resetting, view) || unloadFrame >= 0) return;
                commandsAtUnload = claim.Lease.CommandsApplied;
                stepsAtUnload = claim.StepCalls;
                unloadFrame = Time.frameCount;
            };
            harmony.Patch(resetMethod, prefix: new HarmonyMethod(typeof(OwnerRequestScenarios), nameof(BeforeResetView)));

            var away = scope.Add("away hold for rebuild unload", new AwayHold(ctx.Player, AirPoint(farZone)));
            yield return Waits.Until(ctx, () => IsUnloaded(zdoid), 8f, "the claimed creature unloads");
            yield return Waits.Until(ctx, () => claim.Ends.Count > 0, 5f, "the claim's end callback runs");

            ServerReply ended = null;
            yield return Poll(ctx, new[] { "status" }, r => r.Long("ends") > 0, "server receives the unload notice", r => ended = r);
            if (ended == null) yield break;

            yield return Waits.Never(ctx, () => claim.Ends.Count > 1 ||
                claim.Lease.CommandsApplied > commandsAtUnload || claim.StepCalls > stepsAtUnload,
                1f, "no second claim end and no claim writes after unload");
            ctx.Assert(unloadFrame >= 0 && commandsAtUnload > 0, "the reset observer saw the claimed view before it unloaded");
            ctx.AssertEqual(claim.Lease.CommandsApplied, commandsAtUnload, "claim writes stop at unload");
            ctx.AssertEqual(claim.StepCalls, stepsAtUnload, "claim step callbacks stop at unload");
            ctx.AssertEqual(claim.Ends.Count, 1, "exactly one claim end");
            if (claim.Ends.Count > 0)
            {
                ctx.AssertEqual(claim.Ends[0].Reason, MotionEnd.OwnershipLost, "claim end reason");
                ctx.Assert(claim.Ends[0].Frame >= unloadFrame, "claim ends at or after the scene unload");
            }
            ctx.AssertEqual(calls.Count(ticket), 1, "client handler count stays one after unload");
            ctx.AssertEqual(calls.Entries.Count, 1, "total client handler calls stay one");

            yield return s_query.Ask(ctx, new[] { "status" }, status =>
            {
                if (status == null) return;
                CheckServerAnswer(ctx, status, ticket, "final", OwnerAnswerKind.Admitted, Peers.Local, Peers.Local);
                CheckServerAnswer(ctx, status, ticket, "end", OwnerAnswerKind.Ended, Peers.Local, Peers.Local, "unloaded");
                ctx.AssertEqual(status.Long("handlerCalls"), 0L, "server handler calls stay zero");
            });

            away.Dispose();
            yield return ctx.TeleportHome();
        }

        // ---------------------------------------------------------------- 5. server.owner-request.loopback

        private static IEnumerator Loopback(TestContext ctx) => WithServer(ctx, scope => CheckLoopback(ctx, scope));

        private static void BeforeRpcInvoke(ZRpc __instance, string method) => s_rpcInvoke?.Invoke(__instance, method);

        private static ZDO s_unsynced;

        // Postfix on ZDOMan.CreateSyncList: leave s_unsynced out of the list SendZDOs packs (ZDOMan.cs:1060-1126, 1264-1313).
        // SendZDOs removes from m_clientChangeQueue only what it packs (ZDOMan.cs:1104-1107), so the object stays queued.
        private static void HoldOutOfSync(List<ZDO> __1)
        {
            var held = s_unsynced;
            if (held != null && __1 != null) __1.RemoveAll(z => ReferenceEquals(z, held));
        }

        private static bool s_holdRespawn;

        // Prefix on Game.FindSpawnPoint: no spawn point while a row holds the respawn screen (Game.cs:728-733).
        private static bool HoldSpawnPoint(ref bool __result)
        {
            if (!s_holdRespawn) return true;
            __result = false;
            return false;
        }

        private static void CheckMatchesServerIdentity(TestContext ctx, PeerIdentity actual, ServerReply serverWho, string label)
        {
            ctx.AssertEqual(serverWho.Bool("known"), true, label + ": server Peers.TryIdentify found client");
            long? peer = serverWho.Long("peer");
            long? player = serverWho.Long("player");
            long? charUser = serverWho.Long("charUser");
            long? charId = serverWho.Long("charId");
            string platform = serverWho.Text("platform");
            string reportedPlatform = serverWho.Text("reportedPlatform");
            string backendText = serverWho.Text("backend");
            if (peer == null || player == null || charUser == null || charId == null ||
                !Enum.TryParse(backendText, out PeerBackend backend))
            {
                ctx.Fail($"{label}: malformed server identity reply ({serverWho})");
                return;
            }
            var expectedCharacter = new ObjectKey(charUser.Value, (uint)charId.Value);
            CheckIdentity(ctx, actual, peer.Value, player.Value, expectedCharacter, platform, reportedPlatform, backend);
        }

        private static IEnumerator CheckLoopback(TestContext ctx, Scope scope)
        {
            var calls = new Calls();
            scope.Add("client owner handler", OwnerRequests.Handle(HandlerSource, calls.Handle));

            Character creature = null;
            yield return Creatures.Spawn(ctx, Creatures.Boar, Creatures.Beside(ctx), c => creature = c);
            if (creature == null) yield break;
            var view = creature.GetComponent<ZNetView>();
            var data = view.GetZDO();
            var key = Peers.KeyOf(creature);
            long me = Peers.Local;
            yield return WaitForServerOwner(ctx, key, me);
            if (ctx.Failed) yield break;

            // ---- Part 1: local path
            // The client reports its character ZDOID by RPC (ZNet.cs:2099-2105) and writes its player ID on that character
            // (Player.cs:745-751); the server reads the ID once the character reaches it. Wait for both before comparing.
            var initialPlayer = Player.m_localPlayer;
            long initialPlayerId = initialPlayer.GetPlayerID();
            ObjectKey initialCharKey = Peers.KeyOf(initialPlayer);
            ServerReply serverIdentity = null;
            yield return Poll(ctx, new[] { "identity" }, r =>
                r.Bool("known") == true &&
                r.Long("player") == initialPlayerId &&
                r.Long("charUser") == initialCharKey.User &&
                r.Long("charId") == (long)initialCharKey.Id,
                "server Peers.TryIdentify reflects the client's current character", r => serverIdentity = r);
            if (serverIdentity == null) yield break;

            var local = Send(scope, key);
            yield return Finish(ctx, local, OwnerAnswerKind.Admitted, me, me);
            var localReq = calls.Once(ctx, local.Id, creature, key, Payload);
            if (localReq == null) yield break;
            CheckMatchesServerIdentity(ctx, localReq.From, serverIdentity, "local loopback");

            // ---- Part 2: death and respawn
            // Player.OnDeath marks dead, lowers skills, creates death ragdoll and map pin, and calls Game.RequestRespawn(10f)
            // (Player.cs:3327-3460). Game.SpawnPlayer instantiates a new Player and sends ZNet.SetCharacterID (Game.cs:484-499,
            // 623-638, 728-742; ZNet.cs:2099-2118). Clean up ragdolls, tombstones, death pin and skills on every path.
            var ragdollsBefore = new HashSet<Ragdoll>(UnityEngine.Object.FindObjectsByType<Ragdoll>(FindObjectsSortMode.None));
            var tombsBefore = new HashSet<TombStone>(UnityEngine.Object.FindObjectsByType<TombStone>(FindObjectsSortMode.None));
            var savedSkills = initialPlayer.GetSkills().GetSkillList()
                .Select(s => (s.m_info.m_skill, s.m_level, s.m_accumulator)).ToList();
            Vector3? deathPoint = null;
            scope.Undo("restore skills, death pin, ragdoll and tombstones after respawn test", () =>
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
                foreach (var s in now.GetSkills().GetSkillList())
                {
                    var old = savedSkills.FirstOrDefault(x => x.m_skill == s.m_info.m_skill);
                    if (old.m_skill == s.m_info.m_skill) { s.m_level = old.m_level; s.m_accumulator = old.m_accumulator; }
                }
            });

            // Empty inventory avoids creating a tombstone (Player.CreateTombStone returns early when empty).
            ctx.ClearInventory();
            bool died = false;
            void OnDied()
            {
                died = true;
                if (initialPlayer) deathPoint = initialPlayer.transform.position;
            }
            scope.Subscribe("player death listener",
                () => initialPlayer.m_onDeath += OnDied,
                () => { if (initialPlayer) initialPlayer.m_onDeath -= OnDied; });
            Hits.Land(initialPlayer, Hits.Melee(creature, initialPlayer, new HitData.DamageTypes { m_blunt = 100000f }));
            yield return Waits.Until(ctx, () => died || !initialPlayer || initialPlayer.IsDead(), 10f, "local player dies");
            if (ctx.Failed) yield break;

            // Gate: the server still identifies this connection once its dead character is gone and before the respawn.
            // Game._RequestRespawn destroys the character and reports none (Game.cs:626-634); hold the respawn screen
            // there until the server reads no player ID.
            var respawnHold = new Harmony(ScenarioPlugin.Guid + ".owner-respawn");
            scope.Undo("release the respawn screen", () =>
            {
                s_holdRespawn = false;
                respawnHold.UnpatchSelf();
            });
            s_holdRespawn = true;
            respawnHold.Patch(AccessTools.DeclaredMethod(typeof(global::Game), "FindSpawnPoint"),
                prefix: new HarmonyMethod(typeof(OwnerRequestScenarios), nameof(HoldSpawnPoint)));
            yield return Waits.Until(ctx, () => Player.m_localPlayer == null, 20f, "the dead character is gone");
            if (ctx.Failed) yield break;
            ServerReply characterless = null;
            yield return Poll(ctx, new[] { "identity" }, r => r.Bool("known") == true && r.Long("player") == 0L,
                "server reads no player ID while the client has no character", r => characterless = r);
            if (characterless == null) yield break;
            ctx.AssertEqual(characterless.Bool("known"), true, "server Peers.TryIdentify identifies the client with no character");
            ctx.Assert(characterless.Long("peer") == me, "the identity is this client's connection");
            yield return ctx.WaitRealtime(2f);
            ctx.Assert(Player.m_localPlayer == null, "the respawn screen was held throughout");
            characterless = null;
            yield return s_query.Ask(ctx, new[] { "identity" }, r => characterless = r);
            ctx.AssertEqual(characterless?.Bool("known"), true, "server still identifies the client 2 s later, before the respawn");
            ctx.Assert(characterless?.Long("peer") == me && characterless.Long("player") == 0L &&
                characterless.Long("charUser") == 0L && characterless.Long("charId") == 0L,
                "2 s later the identity is still this connection with no player ID and no character");
            s_holdRespawn = false;

            Player respawned = null;
            yield return Waits.Until(ctx, () =>
            {
                var p = Player.m_localPlayer;
                if (p == null || p == initialPlayer || p.IsDead()) return false;
                if (!Peers.KeyOf(p).IsValid) return false;
                respawned = p;
                return true;
            }, 60f, "local player respawns with a new character");
            if (respawned == null) yield break;
            ObjectKey newCharKey = Peers.KeyOf(respawned);
            ctx.Assert(newCharKey != initialCharKey, "respawned character has a new ObjectKey");

            // Gate: a request sent 2 s after respawn carries the new ReportedCharacter.
            yield return ctx.WaitRealtime(2f);
            ctx.Assert(creature && view && view.IsValid() && view.IsOwner(), "creature remains loaded and owned after respawn");
            if (ctx.Failed) yield break;
            var afterRespawn = Send(scope, key);
            yield return Finish(ctx, afterRespawn, OwnerAnswerKind.Admitted, me, me);
            var respawnReq = calls.Once(ctx, afterRespawn.Id, creature, key, Payload);
            if (respawnReq == null) yield break;
            ctx.AssertEqual(respawnReq.From.ReportedCharacter, newCharKey,
                "request sent 2 s after respawn carries the new ReportedCharacter");

            // Read the server's updated identity for the relay-path comparison below.
            ServerReply refreshedIdentity = null;
            yield return s_query.Ask(ctx, new[] { "identity" }, r => refreshedIdentity = r);
            if (refreshedIdentity == null) yield break;

            // ---- Part 3: relay path
            // The local owner flip below must not reach the server. A client sends a ZDO's owner only in ZDOData, packed by
            // SendZDOs from CreateSyncList's list (ZDOMan.cs:1060-1126, 1264-1313), and the server adopts that owner whenever
            // the DataRevision is newer (server ZDOMan.cs:1145-1163). The Boar writes its ZDO as it lives (tilt, body
            // velocity, noise, animator: Character.cs:2083-2087, 3987-3993, 3820-3824, 1851-1856), so its copy is nearly
            // always queued and the next sync would carry owner 0. Keep it out of every list the client builds while the
            // flip lasts; it goes out after the restore, naming this client again.
            yield return Poll(ctx, RecordArgs("record", key), r => r.Bool("exists") == true && r.Long("owner") == me,
                "server copy names client before relay test", _ => { });
            if (ctx.Failed) yield break;
            var syncHold = new Harmony(ScenarioPlugin.Guid + ".owner-loopback-sync");
            scope.Undo("release the creature's ZDO sync", () =>
            {
                s_unsynced = null;
                syncHold.UnpatchSelf();
            });
            syncHold.Patch(AccessTools.DeclaredMethod(typeof(ZDOMan), "CreateSyncList", new[] { typeof(ZDOMan.ZDOPeer), typeof(List<ZDO>) })
                    ?? throw new MissingMethodException(nameof(ZDOMan), "CreateSyncList"),
                postfix: new HarmonyMethod(typeof(OwnerRequestScenarios), nameof(HoldOutOfSync)));

            // Observe outgoing Volund.PeerChannel frames to the server to prove Dispatch took the relay path, not local.
            var serverRpc = ZNet.instance.GetServerPeer()?.m_rpc;
            ctx.Assert(serverRpc != null, "server peer RPC is available");
            if (serverRpc == null) yield break;
            int peerChannelSends = 0;
            var invokeMethod = AccessTools.DeclaredMethod(typeof(ZRpc), nameof(ZRpc.Invoke), new[] { typeof(string), typeof(object[]) })
                ?? throw new MissingMethodException(nameof(ZRpc), nameof(ZRpc.Invoke));
            var rpcHarmony = new Harmony(ScenarioPlugin.Guid + ".owner-loopback-rpc");
            scope.Undo("remove relay RPC observer", () =>
            {
                s_rpcInvoke = null;
                rpcHarmony.UnpatchSelf();
            });
            s_rpcInvoke = (rpc, method) =>
            {
                if (ReferenceEquals(rpc, serverRpc) && method == PeerChannelRpc) peerChannelSends++;
            };
            rpcHarmony.Patch(invokeMethod, prefix: new HarmonyMethod(typeof(OwnerRequestScenarios), nameof(BeforeRpcInvoke)));

            // SetOwnerInternal(0L) clears local ownership without bumping OwnerRevision or queueing a client ZDO sync
            // (ZDO.cs:1405-1420), leaving the server's copy naming this client while the client's copy names none.
            // Registered after the sync hold, so on an early exit the owner is restored before the hold is released.
            scope.Undo("restore local creature ownership after relay test", () =>
            {
                if (data != null && data.IsValid() && data.GetOwner() == 0L) data.SetOwnerInternal(me);
            });
            s_unsynced = data;
            data.SetOwnerInternal(0L);
            int sendsBefore = peerChannelSends;
            var relay = Send(scope, key, listen: true);
            // Step one frame so OwnerRouter.Dispatch runs, sees owner == 0 != me, and transmits Start to the server.
            yield return null;
            ctx.AssertEqual(calls.Count(relay.Id), 0, "relay request does not run locally in Dispatch");
            ctx.AssertEqual(relay.Finals.Count, 0, "relay request does not finish locally in Dispatch");
            ctx.Assert(relay.Ticket.Pending, "relay ticket stays pending while routed through the server");
            ctx.Assert(peerChannelSends > sendsBefore, "relay request sent a Volund.PeerChannel frame to the server");

            // Restore local ownership before the server's relayed Execute returns (Start -> Probe -> Permit -> Offer -> Check -> Execute).
            data.SetOwnerInternal(me);
            s_unsynced = null;
            yield return Finish(ctx, relay, OwnerAnswerKind.Admitted, me, me);
            var relayReq = calls.Once(ctx, relay.Id, creature, key, Payload);
            if (relayReq == null) yield break;
            CheckMatchesServerIdentity(ctx, relayReq.From, refreshedIdentity, "relay loopback");
            ctx.AssertEqual(relay.Ends.Count, 0, "no end before NotifyEnded");

            yield return null;
            OwnerRequests.NotifyEnded(relayReq, "done");
            yield return Waits.Until(ctx, () => relay.Ends.Count > 0, 5f, "client receives its own relay end");
            if (relay.Ends.Count > 0) CheckEnd(ctx, relay.Ends[0], relay.Id, "done", me, me);

            yield return Waits.Never(ctx, () => calls.Count(relay.Id) > 1 || relay.Finals.Count > 1 || relay.Ends.Count > 1,
                1f, "relay handler, final and end counts remain one");
            ctx.AssertEqual(calls.Count(relay.Id), 1, "relay handler count is one");
            ctx.AssertEqual(relay.Finals.Count, 1, "relay final count is one");
            ctx.AssertEqual(relay.Ends.Count, 1, "relay end count is one");
        }
    }
}
