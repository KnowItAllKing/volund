using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Bench.Harness;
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
    public sealed class OwnerRequestScenarios : ScenarioGroup
    {
        private const string LocalName = "volund.owner-request.local";
        private const string ServerName = "volund.server.owner-request.from-server";
        private const string RestartTag = "volund.test.owner.restart";
        private const string ThrowMarker = "owner gate intentional refusal";
        private static readonly Source HandlerSource = new Source("volund.test", "owner");
        private static readonly Source MissingSource = new Source("volund.test", "unregistered");
        private static readonly byte[] Payload = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        private static readonly byte[] Reply = { 91, 24, 56, 105, 195, 7, 43, 180 };
        private static ServerQuery s_query;
        private static ServerFixture s_server;
        private static string s_restartTag;

        public override string Name => "owner-request";

        public override void Register(Registrar r)
        {
            r.Scenario(LocalName, Local, 150f);
            r.HostOnly(LocalName, "the local row uses the host's session identity");
            r.Explicit(ServerName, "a dense area that fills the dedicated server's world-sync socket queue", FromServer, 240f);
            r.RestartsServer(ServerName);
            r.ServerCheck("volund.server.owner-request.unloaded", Unloaded, 90f);
            r.ServerCheck("volund.server.owner-request.rebuild", Rebuild, 90f);
            r.ServerCheck("volund.server.owner-request.loopback", Loopback, 120f);
            r.FixturePrefab(Creatures.Boar);
            s_query = r.Query("volund-owner-request", ServerCommand);
            r.LateRecoverStep(RecoverRestartFixture);
        }

        private sealed class Calls
        {
            internal readonly List<(OwnerRequest Request, int Frame)> Entries = new();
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
            internal readonly List<(OwnerAnswer Answer, int Frame)> Finals = new();
            internal readonly List<OwnerAnswer> Ends = new();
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

        private static void CheckEnd(TestContext ctx, OwnerAnswer answer, Guid id, string reason, long peer)
        {
            ctx.AssertEqual(answer.RequestId, id, "end request ID");
            ctx.AssertEqual(answer.Kind, OwnerAnswerKind.Ended, "end kind");
            ctx.AssertEqual(answer.Reason, reason, "end reason");
            ctx.AssertEqual(answer.OwnerSeen, peer, "end OwnerSeen");
        }

        private sealed class Problems : ILogListener
        {
            private readonly List<string> faults = new();
            private int intentionalWarnings;

            internal Problems() => Logger.Listeners.Add(this);

            internal int Faults { get { lock (faults) return faults.Count; } }
            internal int IntentionalWarnings { get { lock (faults) return intentionalWarnings; } }

            public void LogEvent(object sender, LogEventArgs e)
            {
                if (e.Source?.SourceName != "Volund") return;
                string message = e.Data?.ToString() ?? "";
                lock (faults)
                {
                    if (e.Level == LogLevel.Warning && message.Contains(ThrowMarker) &&
                        !message.Contains("disabled after a fault"))
                        intentionalWarnings++;
                    else if (message.Contains("Volund: owner-requests disabled after a fault") ||
                        message.Contains("Exception", StringComparison.Ordinal))
                        faults.Add(message);
                }
            }

            internal void AssertClean(TestContext ctx)
            {
                lock (faults)
                    ctx.AssertEqual(faults.Count, 0, $"Volund exception and owner-request fault lines ({string.Join(" | ", faults)})");
            }

            public void Dispose() => Logger.Listeners.Remove(this);
        }

        private static bool Start(TestContext ctx)
        {
            // Version.cs:172-191 supplies the running build's game version.
            ctx.Log("game version " + global::Version.GetVersionString());
            bool usable = Api.GetStatus(ServiceNames.OwnerRequests).IsUsable;
            ctx.Assert(usable, "owner requests usable at start");
            return usable;
        }

        private static void CheckReport(TestContext ctx)
        {
            // The runner collects the profile log and report. Check that the report already exists in this process.
            ctx.Assert(SelfCheckReport.Read(out string error) != null, error ?? "Volund self-check report is readable");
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
            // Player.GetPlayerID reads the owned character's player ID (Player.cs:754-765).
            CheckIdentity(ctx, request.From, me, ctx.Player.GetPlayerID(), Peers.KeyOf(ctx.Player));

            calls.Decide = _ => OwnerVerdict.Refuse("busy");
            var busy = Send(scope, key);
            tickets.Add(busy);
            yield return Finish(ctx, busy, OwnerAnswerKind.Refused, reason: "busy");
            var missing = Send(scope, key, source: MissingSource);
            tickets.Add(missing);
            yield return Finish(ctx, missing, OwnerAnswerKind.Refused, reason: "NoHandler");

            calls.Decide = _ => throw new InvalidOperationException(ThrowMarker);
            var throws = Send(scope, key);
            tickets.Add(throws);
            yield return Finish(ctx, throws, OwnerAnswerKind.Refused, reason: "Handler failed");
            ctx.AssertEqual(log.IntentionalWarnings, 1, "one warning for the throwing handler");
            calls.Decide = _ => OwnerVerdict.Admit(Reply);

            frame = Time.frameCount;
            var invalid = new[]
            {
                Send(scope, key, payload: new byte[513]),
                Send(scope, key, seconds: 0f),
                Send(scope, key, seconds: 10.5f)
            };
            tickets.AddRange(invalid);
            foreach (var bad in invalid)
            {
                yield return Finish(ctx, bad, OwnerAnswerKind.Unavailable);
                if (bad.Finals.Count != 0) ctx.Assert(bad.Finals[0].Frame > frame, "invalid request answers on a later frame");
            }

            var burst = Enumerable.Range(0, 9).Select(_ => Send(scope, key)).ToArray();
            tickets.AddRange(burst);
            for (int i = 0; i < burst.Length; i++)
                yield return Finish(ctx, burst[i], i < 8 ? OwnerAnswerKind.Admitted : OwnerAnswerKind.RateLimited, i < 8 ? me : null);

            var cancelled = Send(scope, key);
            tickets.Add(cancelled);
            cancelled.Ticket.Cancel();
            yield return Finish(ctx, cancelled, OwnerAnswerKind.Unavailable);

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
            if (effect.Ends.Count != 0) CheckEnd(ctx, effect.Ends[0], effect.Id, "done", me);
            calls.Decide = _ => OwnerVerdict.Admit(Reply);

            var data = creature.GetComponent<ZNetView>().GetZDO();
            var id = data.m_uid;
            // Only records in the sweep's search can have their owner cleared (ZDOMan.cs:923-977).
            // First cross the ownership boundary with the record still in reach of the sweep.
            if (!FindLanding(ctx, data, forSweep: true, out var edge)) yield break;
            SavePosition(scope, ctx.Player);
            yield return ctx.TeleportTo(edge);
            yield return Waits.Until(ctx, () => Record(id)?.GetOwner() == 0, 8f, "the host's ownership sweep clears the record");
            if (ctx.Failed || !FindLanding(ctx, data, forSweep: false, out var far)) yield break;
            yield return ctx.TeleportTo(far);
            yield return Waits.Until(ctx, () => IsUnloaded(id), 5f, "the swept creature unloads and its record remains");
            if (ctx.Failed) yield break;
            ctx.AssertEqual(Record(id).GetOwner(), 0L, "the unloaded record is still unowned");
            var unloaded = Send(scope, key);
            tickets.Add(unloaded);
            yield return Finish(ctx, unloaded, OwnerAnswerKind.OwnerChanged, 0);

            foreach (var send in tickets)
            {
                bool invokes = send == first || send == busy || send == throws || send == effect || burst.Take(8).Contains(send);
                ctx.AssertEqual(calls.Count(send.Id), invokes ? 1 : 0, $"handler count for {send.Id}");
                ctx.AssertEqual(send.Finals.Count, 1, $"one final for {send.Id}");
            }
            ctx.AssertEqual(calls.Entries.Count, 12, "total handler calls");
            ctx.AssertEqual(effect.Ends.Count, 1, "one end notice");
            ctx.AssertEqual(log.IntentionalWarnings, 1, "throwing handler warning count remains one");
            log.AssertClean(ctx);
            CheckReport(ctx);
        }

        private static void CheckIdentity(TestContext ctx, PeerIdentity from, long peer, long player, ObjectKey character)
        {
            ctx.AssertEqual(from.Peer, peer, "From.Peer");
            ctx.AssertEqual(from.ReportedPlayerId, player, "From.ReportedPlayerId");
            ctx.AssertEqual(from.ReportedCharacter, character, "From.ReportedCharacter");
            ctx.AssertEqual(from.PlatformUser, "", "From.PlatformUser");
            ctx.AssertEqual(from.ReportedPlatformUser, "", "From.ReportedPlatformUser");
            ctx.AssertEqual(from.Backend, PeerBackend.Other, "From.Backend");
        }

        private static ZDO Record(ZDOID id) => ZDOMan.instance.GetZDO(id);

        // ZNetScene.RemoveObjects resets the view and drops the scene entry (ZNetScene.cs:288-318).
        // A persistent ZDO survives this even when the local machine is the owner.
        private static bool IsUnloaded(ZDOID id) => Record(id) != null && !ZNetScene.instance.FindInstance(id);

        private static bool FindLanding(TestContext ctx, ZDO target, bool forSweep, out Vector3 landing)
        {
            var zs = ZoneSystem.instance;
            Vector2s sector = ZoneSystem.GetZone(target.GetPosition());
            var distance = ZNet.instance.GetSyncedSimulationDistance();
            var near = new SimulationDistance(distance.NearSimulationDistance, 0, distance.IsClassic);
            var records = new List<ZDO>();
            // A normal creature is simulated only in the near list. The sweep and scene both use FindSectorObjects
            // (ZDOMan.cs:953-979,1194-1255 and ZNetScene.cs:360-367). Choose a real zone on the appropriate side of that list.
            int radius = forSweep ? 1 : distance.TotalSimulationDistance + 2;
            int max = forSweep ? distance.NearSimulationDistance : radius + 4;
            for (int ring = radius; ring <= max; ring++)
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
                var point = ZoneSystem.GetZonePos(zone);
                // WorldGenerator.GetHeight evaluates terrain even before the zone loads (WorldGenerator.cs:981-996).
                point.y = WorldGenerator.instance.GetHeight(point);
                if (point.y < zs.m_waterLevel + 3f) continue;
                landing = point;
                return true;
            }
            landing = default;
            ctx.Fail(forSweep ? "no dry zone outside the ownership boundary with the creature in sweep range" :
                "no dry landing outside the creature's loaded area");
            return false;
        }

        private static void SavePosition(Scope scope, Player player)
        {
            var body = player.GetComponent<Rigidbody>();
            var net = ZNet.instance;
            Vector3 at = player.transform.position;
            Vector3 reference = net.GetReferencePosition();
            Vector3 speed = body.linearVelocity;
            float fall = player.m_maxAirAltitude;
            scope.Undo("restore player and load centre", () =>
            {
                if (!player || Player.m_localPlayer != player || ZNet.instance != net) return;
                player.transform.position = at;
                body.position = at;
                body.linearVelocity = speed;
                player.m_maxAirAltitude = fall;
                // Player.LateUpdate will next follow the restored body (Player.cs:1656-1666).
                net.SetReferencePosition(reference);
            });
        }

        private static void StartTrip(TestContext ctx, Scope scope, Vector3 destination)
        {
            SavePosition(scope, ctx.Player);
            var travel = ctx.TeleportTo(destination);
            var net = ZNet.instance;
            var routine = net.StartCoroutine(travel);
            scope.Undo("stop the scoped trip", () =>
            {
                if (net) net.StopCoroutine(routine);
                (travel as IDisposable)?.Dispose();
            });
        }

        private sealed class ServerFixture : IDisposable
        {
            internal readonly long Sender;
            internal readonly Calls Calls = new();
            internal readonly Problems Log = new();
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
                        .Put("player", who.ReportedPlayerId).Put("character", who.ReportedCharacter.ToString());
                    return null;
                case "status":
                    answer.Put("handlerCalls", state.Calls.Entries.Count).Put("faults", state.Log.Faults)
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
                    // ZDOMan.GetZDO resolves a ZDOID into a record (ZDOMan.server.cs:789-795).
                    var data = Record(new ZDOID(user, index));
                    answer.Put("owner", data?.GetOwner()).Put("ready", Peers.Ready.Contains(sender)).Put("local", Peers.Local);
                    if (args[0] == "record") return null;
                    if (args.Length != 4 || (args[3] != "end" && args[3] != "final")) return "expected end or final";
                    if (data == null || !FixtureScenery.Marked(data)) return "the target record is missing or is not a test fixture";
                    if (state.Request?.Ticket.Pending == true) return "an earlier server request is pending";
                    state.Request?.Ticket.Cancel();
                    // Use the game record, not the arguments, to construct the key.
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
                ctx.Fail("requires a client of the dedicated test server");
                yield break;
            }
            if (!Start(ctx)) yield break;
            using var scope = Scope.Open(ctx);
            var log = scope.Add("Volund log", new Problems());
            string held = null;
            yield return Begin(ctx, id => held = id);
            if (held == null) yield break;
            yield return body(scope);
            log.AssertClean(ctx);
            CheckReport(ctx);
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
            ctx.AssertEqual(status.Bool("report"), true, "server self-check report readable");
            // The dedicated server's reference position prevents Character instantiation (Game.server.cs:667-675).
            ctx.AssertEqual(status.Long("handlerCalls"), 0L, "server handler calls");
        }

        private static IEnumerator WaitForServerOwner(TestContext ctx, ObjectKey key, long client)
        {
            yield return Poll(ctx, RecordArgs("record", key), r => r.Long("owner") == client && r.Bool("ready") == true,
                "the server has the creature record, names the client as owner and sees a ready peer", _ => { });
        }

        private static string[] RecordArgs(string verb, ObjectKey key, params string[] extra) =>
            new[] { verb, Observe.Text(key.User), Observe.Text(key.Id) }.Concat(extra).ToArray();

        private static IEnumerator Poll(TestContext ctx, string[] args, Func<ServerReply, bool> ready, string what,
            Action<ServerReply> got)
        {
            float deadline = Time.realtimeSinceStartup + 10f;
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

        private static IEnumerator Unloaded(TestContext ctx) => WithServer(ctx, scope => CheckUnloaded(ctx, scope));

        private static IEnumerator CheckUnloaded(TestContext ctx, Scope scope)
        {
            var calls = new Calls();
            scope.Add("client owner handler", OwnerRequests.Handle(HandlerSource, calls.Handle));
            Character creature = null;
            yield return Creatures.Spawn(ctx, Creatures.Boar, Creatures.Beside(ctx), c => creature = c);
            if (creature == null) yield break;
            var data = creature.GetComponent<ZNetView>().GetZDO();
            var key = Peers.KeyOf(creature);
            long me = Peers.Local;
            yield return WaitForServerOwner(ctx, key, me);
            if (ctx.Failed || !FindLanding(ctx, data, forSweep: false, out var far)) yield break;
            var id = data.m_uid;
            StartTrip(ctx, scope, far);
            yield return Waits.Until(ctx, () => IsUnloaded(id), 8f, "the creature's scene instance unloads");
            if (ctx.Failed) yield break;
            float unloadedAt = Time.realtimeSinceStartup;
            ctx.AssertEqual(Record(id).GetOwner(), me, "unloaded client record still names this client");
            var mine = Send(scope, key);
            Guid remote = Guid.Empty;
            // Enter both sends on the first observed unload frame. A jump beyond the sweep's scan leaves the
            // owner's record stale (ZDOMan.server.cs:907-962), even after the new ref position arrives.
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
            ctx.Assert(final.Long("final.owner") is long seen && (seen == me || seen == 0), "server final names the client or zero");
            yield return Waits.Never(ctx, () => calls.Entries.Count != 0 || mine.Finals.Count > 1, 1f,
                "neither request runs a handler, and the client final is unique");
            ctx.AssertEqual(mine.Finals.Count, 1, "one local final for the unloaded target");
            yield return s_query.Ask(ctx, new[] { "status" }, r =>
            {
                if (r != null) ctx.AssertEqual(r.Long("finals"), 1L, "one server final for the unloaded target");
            });
        }

        private sealed class ClaimRun
        {
            internal BodyLease Lease;
            internal readonly List<(MotionEnd Reason, int Frame)> Ends = new();

            internal bool Acquire(TestContext ctx, Scope scope, Character creature, OwnerRequest request, bool notify)
            {
                // Scene lookup can return a replica. Check this exact incarnation and its view again before claiming
                // (ZNetScene.cs:321-347, ZNetView.cs:227-255).
                var id = new ZDOID(request.Target.User, request.Target.Id);
                if (!creature || !ReferenceEquals(ZNetScene.instance.FindInstance(id), creature.gameObject) ||
                    !creature.GetComponent<ZNetView>().IsOwner())
                {
                    ctx.Fail("queued claim no longer has the same owned creature");
                    return false;
                }

                Lease = scope.Add("creature claim", CreatureBodies.Claim(creature, HandlerSource, (_, _) => new NVector(2, 0, 0), reason =>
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
            Action<Guid, ClaimRun> got)
        {
            var calls = new Calls();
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
            yield return Waits.Until(ctx, () => calls.Count(ticket) > 0, 7f, "dedicated server's request reaches the client handler");
            var request = calls.Once(ctx, ticket, creature, key, Payload);
            if (request == null) yield break;
            CheckIdentity(ctx, request.From, server, 0L, default);

            // Consuming the queued request on a coroutine frame after the handler has returned keeps acquisition
            // outside the handler's callback guard. The body moves via Character.UpdateWalking (Character.cs:1614).
            int handledFrame = calls.Entries[0].Frame;
            while (Time.frameCount <= handledFrame) yield return null;
            var claim = new ClaimRun();
            Vector3 before = creature.transform.position;
            if (!claim.Acquire(ctx, scope, creature, request, listen)) yield break;
            yield return Waits.Until(ctx, () => claim.Lease.CommandsApplied > 0 && creature &&
                    creature.transform.position.x > before.x + 0.12f, 5f, "the creature moves in the claim's commanded direction");

            ServerReply final = null;
            yield return Poll(ctx, new[] { "status" }, r => r.Long("finals") > 0, "server final for the loaded creature", r => final = r);
            if (final == null) yield break;
            CheckServerAnswer(ctx, final, ticket, "final", OwnerAnswerKind.Admitted, me, me);
            CheckServerClean(ctx, final);
            ctx.AssertEqual(calls.Count(ticket), 1, "one client handler call after the server receives its final");
            ctx.AssertEqual(calls.Entries.Count, 1, "all observed client handler calls belong to this request");
            if (listen) ctx.AssertEqual(final.Long("ends"), 0L, "no end before the creature unloads");
            got(ticket, claim);
        }

        private static IEnumerator FromServer(TestContext ctx)
        {
            ObjectKey original = default;
            long serverBefore = 0;
            yield return WithServer(ctx, scope => BeforeRestart(ctx, scope, (key, server) =>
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
            yield return AutoLoader.RejoinAfterLoss(error => problem = error, 90f);
            if (problem != null)
            {
                ctx.Fail("rejoin after the server restart: " + problem);
                yield break;
            }
            yield return ctx.TeleportHome();
            if (ctx.Failed) yield break;
            yield return WithServer(ctx, scope => AfterRestart(ctx, scope, original, serverBefore));
            if (!ctx.Failed)
                ctx.Fail("dense-area repeat needs a reproducible run into a dense area and evidence that its world sync fills " +
                    "the server socket queue. Admitted before the deadline or NoAnswer at it, with at most one handler call, is unchecked");
        }

        private static IEnumerator BeforeRestart(TestContext ctx, Scope scope, Action<ObjectKey, long> ready)
        {
            Character creature = null;
            yield return Creatures.Spawn(ctx, Creatures.Boar, Creatures.Beside(ctx), c => creature = c);
            if (creature == null) yield break;
            var data = creature.GetComponent<ZNetView>().GetZDO();
            ctx.Assert(data.Persistent, "the creature is saved with the world");
            if (ctx.Failed) yield break;

            // Persistent records get new IDs at load (ZDO.cs:1321-1324). The token survives in their string data.
            s_restartTag = Guid.NewGuid().ToString("N");
            data.Set(RestartTag, s_restartTag);
            ZDOMan.instance.ForceSendZDO(data.m_uid);
            yield return ServerAdmission(ctx, scope, creature, false, (_, _) => { });
            if (ctx.Failed) yield break;

            ServerReply tagged = null;
            // Wait for the token to reach the server before allowing it to save and quit.
            yield return Poll(ctx, new[] { "find-reloaded", s_restartTag }, r => r.Bool("found") == true,
                "restart fixture token is present on the server", r => tagged = r);
            if (tagged == null) yield break;
            var key = Peers.KeyOf(creature);
            ctx.AssertEqual(tagged.Text("key"), key.ToString(), "the server will save this exact fixture");
            if (tagged.Long("server") is long server) ready(key, server);
        }

        private static IEnumerator AfterRestart(TestContext ctx, Scope scope, ObjectKey original, long previousServer)
        {
            ServerReply tagged = null;
            yield return Poll(ctx, new[] { "find-reloaded", s_restartTag }, r => r.Bool("found") == true,
                "reloaded creature's persistent token", r => tagged = r);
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
                if (!instance || !instance.GetComponent<ZNetView>().IsOwner()) return false;
                reloaded = instance.GetComponent<Character>();
                return reloaded != null;
            }, 12f, "the reloaded creature is instantiated and owned by the client");
            if (reloaded == null) yield break;
            // As for Creatures.Spawn, disabling BaseAI removes it from the game update list (BaseAI.cs:259-268).
            reloaded.GetComponent<BaseAI>().enabled = false;
            ctx.AssertEqual(Peers.KeyOf(reloaded), key, "client and server use the reloaded key");
            yield return ServerAdmission(ctx, scope, reloaded, false, (_, _) => { });
            yield return RemoveRestartFixture(ctx);
        }

        private static string Reloaded(string[] args, ServerAnswer answer)
        {
            if (args.Length != 2 || !Guid.TryParseExact(args[1], "N", out _)) return "expected the fixture token";
            // Match only the tagged, tracked creature. Querying by the original ZDOID would miss the reload.
            // ZDOExtraData.cs:658-673 indexes persistent strings. ZDOMan.server.cs:624-650 adds loaded ZDOs by new ID.
            var records = ZDOExtraData.GetAllZDOIDsWithHash(ZDOExtraData.Type.String, RestartTag.GetStableHashCode())
                .Select(Record).Where(data => data != null && FixtureScenery.Marked(data) &&
                    data.GetPrefab() == Creatures.Boar.GetStableHashCode() && data.GetString(RestartTag) == args[1]).ToArray();
            if (records.Length > 1) return "more than one restart fixture has this token";
            answer.Put("found", records.Length == 1);
            if (records.Length == 0) return null;
            var data = records[0];
            var key = Key(data.m_uid);
            answer.Put("key", key.ToString()).Put("user", key.User).Put("index", (long)key.Id).Put("server", Peers.Local);
            if (args[0] == "destroy-reloaded")
            {
                // The world authority retires the tagged record through the game's destruction queue
                // (ZDOMan.server.cs:964-988).
                data.SetOwner(ZDOMan.GetSessionID());
                ZDOMan.instance.DestroyZDO(data);
            }
            return null;
        }

        private static IEnumerator RemoveRestartFixture(TestContext ctx)
        {
            ServerReply removed = null;
            yield return s_query.Ask(ctx, new[] { "destroy-reloaded", s_restartTag }, r => removed = r);
            if (removed == null) yield break;
            yield return Poll(ctx, new[] { "find-reloaded", s_restartTag }, r => r.Bool("found") == false,
                "restart fixture is gone", _ => s_restartTag = null);
        }

        private static IEnumerator RecoverRestartFixture(List<string> actions, Action<string> fatal)
        {
            if (!HarnessMode.ClientOfServer || string.IsNullOrEmpty(s_restartTag)) yield break;
            ServerReply reply = null;
            yield return s_query.Send(new[] { "destroy-reloaded", s_restartTag }, r => reply = r);
            if (reply == null || reply.Error != null)
                fatal("could not remove the tagged owner-request restart fixture: " + reply?.Error);
            else
            {
                actions.Add("checked for and removed any remaining tagged owner-request restart fixture");
                s_restartTag = null;
            }
        }

        private static IEnumerator Rebuild(TestContext ctx) => WithServer(ctx, scope => CheckRebuild(ctx, scope));

        private static Action<ZNetView> s_resetView;

        private static void BeforeResetView(ZNetView __instance) => s_resetView?.Invoke(__instance);

        private static IEnumerator CheckRebuild(TestContext ctx, Scope scope)
        {
            Character creature = null;
            yield return Creatures.Spawn(ctx, Creatures.Boar, Creatures.Beside(ctx), c => creature = c);
            if (creature == null) yield break;
            Guid ticket = Guid.Empty;
            ClaimRun claim = null;
            yield return ServerAdmission(ctx, scope, creature, true, (id, lease) => { ticket = id; claim = lease; });
            if (ctx.Failed || claim == null) yield break;
            var view = creature.GetComponent<ZNetView>();
            var data = view.GetZDO();
            var zdoid = data.m_uid;
            if (!FindLanding(ctx, data, forSweep: false, out var far)) yield break;

            // RemoveObjects resets the view before destroying it and removing the scene entry (ZNetScene.cs:308-317).
            // Sample the lease counter at that boundary, before the next frame or fixed step can write.
            long commandsAtUnload = -1;
            int unloadFrame = -1;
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
                unloadFrame = Time.frameCount;
            };
            harmony.Patch(AccessTools.Method(typeof(ZNetView), nameof(ZNetView.ResetZDO)),
                prefix: new HarmonyMethod(typeof(OwnerRequestScenarios), nameof(BeforeResetView)));
            StartTrip(ctx, scope, far);
            yield return Waits.Until(ctx, () => IsUnloaded(zdoid), 8f, "the claimed creature unloads");
            yield return Waits.Until(ctx, () => claim.Ends.Count > 0, 5f, "the claim's end callback runs");

            ServerReply ended = null;
            yield return Poll(ctx, new[] { "status" }, r => r.Long("ends") > 0, "server receives the unload notice", r => ended = r);
            if (ended == null) yield break;
            yield return Waits.Never(ctx, () => claim.Ends.Count > 1 || claim.Lease.CommandsApplied > commandsAtUnload,
                1f, "no second claim end and no writes after unload");
            ctx.Assert(unloadFrame >= 0 && commandsAtUnload > 0, "the reset observer saw the claimed view before it unloaded");
            ctx.AssertEqual(claim.Lease.CommandsApplied, commandsAtUnload, "claim writes stop at unload");
            ctx.AssertEqual(claim.Ends.Count, 1, "exactly one claim end");
            if (claim.Ends.Count > 0)
            {
                ctx.AssertEqual(claim.Ends[0].Reason, MotionEnd.OwnershipLost, "claim end reason");
                ctx.Assert(claim.Ends[0].Frame >= unloadFrame, "claim ends at or after the scene unload");
            }
            yield return s_query.Ask(ctx, new[] { "status" }, status =>
            {
                if (status == null) return;
                CheckServerAnswer(ctx, status, ticket, "final", OwnerAnswerKind.Admitted, Peers.Local, Peers.Local);
                CheckServerAnswer(ctx, status, ticket, "end", OwnerAnswerKind.Ended, Peers.Local, Peers.Local, "unloaded");
            });
        }
