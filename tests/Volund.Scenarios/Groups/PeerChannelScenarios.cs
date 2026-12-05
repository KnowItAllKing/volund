using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Bench.Harness;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Volund.Contracts;
using Volund.Scenarios.Framework;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.PeerChannelScenarios))]

namespace Volund.Scenarios.Groups
{
    /// <summary>
    /// The peer channel, identity and admin checks and the admin-list guard: the single-player and one-client rows of
    /// docs/peer-channel-gates.md (the two-client rows are not written). Every game fact a check rests on names its
    /// decompiled file and line: client build unless "server" is said (the dedicated server's build, decompiled
    /// separately); "harness" names the test tool's own source.
    /// </summary>
    /// <remarks>
    /// Timing: the harness drives a scenario from a Unity coroutine (harness TestRunner.cs:49, 265, 616-700), which Unity
    /// resumes after every MonoBehaviour Update of the frame. Volund's Update of the frame in which a scenario calls it
    /// has therefore already run, and a callback delivered "from a later Volund update" arrives on a later frame. A nested
    /// iterator is stepped in the same frame as the yield that returns it (harness TestRunner.cs:670-677).
    /// </remarks>
    public sealed class PeerChannelScenarios : ScenarioGroup
    {
        // ---------------------------------------------------------------- names and constants

        /// <summary>The gate document's test channel (peer-channel-gates.md, rules for every run).</summary>
        private static readonly Source TestSource = new Source("volund.test", "peer");
        private const int Limit = 8192;
        /// <summary>The gate's line: a frame passes only while the socket queue plus the frame stays at most 8,128 bytes.</summary>
        private const int QueueLine = 8128;
        /// <summary>A frame is the payload plus the channel key plus 11 bytes, and 8 more for a relay (the loopback row).</summary>
        private const int Header = 11, Stamp = 8;
        private const string ThrowMarker = "volund-peer scenario handler throw";
        private const string FaultPeer = "Volund: peer-channel disabled after a fault";
        private const string FaultGuard = "Volund: admin-list-guard disabled after a fault";
        private const string VolundSource = "Volund"; // Volund's BepInEx log source, as LogCapture.VolundProblems reads it

        private static ServerQuery s_peer;

        public override string Name => "peer";

        public override void Register(Registrar r)
        {
            r.Scenario("volund.channel.local", Local, 180f);
            r.HostOnly("volund.channel.local", "the host is the world's server: its own loopback, admin answer and rate limit");
            r.ServerCheck("volund.server.channel.hello", Hello, 90f);
            r.ServerCheck("volund.server.channel.loopback", Loopback, 420f);
            r.ServerCheck("volund.server.channel.admin", Admin, 100f);
            // The gate's two halves, apart. Both need a Volund server, which bench.toml's server without Volund is not.
            // Both skip at once, however selected: neither can pass on the bench's one standard client, and a
            // "volund.server.channel" group run starts explicit rows (harness TestRegistry.cs:144-152).
            r.Explicit("volund.server.channel.vanilla-peer",
                "a client without Volund on the Volund server, beside this one: the bench's test client always runs this " +
                "plugin (which needs Volund) and the plugin under test, and a run has one client", VanillaPeer, 150f);
            r.Explicit("volund.server.channel.protocol-mismatch",
                "a second protocol build: a test-only Volund that announces another peer-channel protocol (not in 0.7.1)",
                ProtocolMismatch, 150f);
            r.ServerCheck("volund.server.channel.relog", Relog, 240f);
            r.Explicit("volund.server.channel.queue-yield",
                "a second machine moving a creature near the client, and a dense area the client can run into", QueueYield, 300f);
            r.Explicit("volund.server.channel.join-queue", "send_queue query", JoinQueue, 300f);
            r.ServerCheck("volund.server.peers.identity-changed", IdentityChanged, 180f);
            // release-gates.md, server.all.peer-fault. The client's run could inject its outage with Volund.TestOutages, but
            // an injected outage logs "disabled by an injected test outage", not the row's "disabled after a fault in" line;
            // the server's run and the health floor run have no way in at all.
            const string peerFault = "a fault forced in peer-channel on the dedicated server (Volund.TestOutages refuses a " +
                "dedicated server) and in health floor selection; on the client, an outage that logs the row's fault line";
            r.Explicit("volund.server.all.peer-fault", peerFault, ctx => Missing(ctx, peerFault), 60f);
            s_peer = r.Query("volund-peer", Answer);
            r.EveryFrame("peer channel: join and leave events, the server before its first client, server fixtures", Watch);
        }

        private static IEnumerator Missing(TestContext ctx, string missing)
        {
            ctx.Fail("Cannot assert the gate without " + missing);
            yield break;
        }

        // ---------------------------------------------------------------- payloads, frames, handles

        /// <summary>
        /// The channel key as Volund encodes it: the GUID's length, a slash, the GUID and the name (PeerProtocol.cs, Open).
        /// The gate counts its UTF-8 bytes in a frame; 18 bytes for the test channel, under the loopback row's 100.
        /// </summary>
        private static int KeyBytes => System.Text.Encoding.UTF8.GetByteCount(
            TestSource.PluginGuid.Length.ToString(CultureInfo.InvariantCulture) + "/" + TestSource.PluginGuid + TestSource.Name);

        private static int Frame(int payload, bool relay) => Header + KeyBytes + payload + (relay ? Stamp : 0);

        /// <summary>A payload both ends can check byte for byte: a pattern from the tag, the tag in its first four bytes.</summary>
        private static byte[] Payload(int tag, int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++) bytes[i] = (byte)(tag * 131 + i * 7 + 1);
            if (length >= 4) Array.Copy(BitConverter.GetBytes(tag), bytes, 4);
            return bytes;
        }

        /// <summary>The tag of an intact payload of four bytes or more; -1 otherwise.</summary>
        private static int TagOf(byte[] payload)
        {
            if (payload == null || payload.Length < 4) return -1;
            int tag = BitConverter.ToInt32(payload, 0);
            return Payload(tag, payload.Length).SequenceEqual(payload) ? tag : -1;
        }

        /// <summary>Connection handles seen by this process, numbered so the client can name the server's.</summary>
        private static readonly List<PeerConnection> s_handles = new List<PeerConnection>();

        private static int HandleId(PeerConnection c)
        {
            int i = s_handles.IndexOf(c);
            if (i >= 0) return i;
            s_handles.Add(c);
            return s_handles.Count - 1;
        }

        /// <summary>One order for messages and join or leave events in this process.</summary>
        private static long s_seq;

        private sealed class Got
        {
            public long Seq;
            public int Frame;
            public float At;
            public long Sender;
            public int Handle;
            public long HandlePeer;
            public bool FromServer;
            public int Length;
            public byte[] Payload;
            public int Tag;
            public bool DuringCall;
        }

        /// <summary>One end's test channel and what its handler saw.</summary>
        private sealed class Endpoint : IDisposable
        {
            internal readonly List<Got> Received = new List<Got>();
            internal Channel Channel;
            internal bool InCall;
            internal bool ThrowAll;
            internal int ThrowTag = int.MinValue;
            internal int EchoTag = int.MinValue, EchoReply;
            internal int EchoFrame = -1;
            internal SendResult? EchoResult;
            internal bool KeepPayloads = true;

            internal static Endpoint Open()
            {
                var ep = new Endpoint();
                ep.Channel = Channels.Open(TestSource, Limit, ep.OnMessage);
                return ep;
            }

            private void OnMessage(ChannelMessage m)
            {
                var got = new Got
                {
                    Seq = ++s_seq,
                    Frame = Time.frameCount,
                    At = Time.realtimeSinceStartup,
                    Sender = m.Sender,
                    Handle = HandleId(m.Connection),
                    HandlePeer = m.Connection.Peer,
                    FromServer = m.FromServer,
                    Length = m.Payload?.Length ?? -1,
                    Payload = KeepPayloads ? m.Payload : null,
                    Tag = TagOf(m.Payload),
                    DuringCall = InCall,
                };
                if (Received.Count < 6000) Received.Add(got);
                if (got.Tag == EchoTag && EchoTag != int.MinValue)
                {
                    EchoFrame = Time.frameCount;
                    EchoResult = Channel.ToPeer(Peers.Local, PeerChannelScenarios.Payload(EchoReply, 16));
                }
                if (ThrowAll || (got.Tag == ThrowTag && ThrowTag != int.MinValue)) throw new InvalidOperationException(ThrowMarker);
            }

            internal List<Got> Since(long seq) => Received.Where(g => g.Seq > seq).ToList();

            public void Dispose() => Channel?.Dispose();
        }

        private sealed class Release : IDisposable
        {
            private Action undo;
            internal Release(Action undo) => this.undo = undo;
            public void Dispose()
            {
                var u = undo;
                undo = null;
                u?.Invoke();
            }
        }

        // ---------------------------------------------------------------- watchers (every role, from the plugin's load)

        private sealed class PeerEvent
        {
            public long Seq;
            public bool Join;
            public long Peer;
            public int Handle;
            public object Net;
        }

        private static readonly List<PeerEvent> s_events = new List<PeerEvent>();
        private static bool s_listening;
        private static string s_listenError;

        private static void Watch()
        {
            if (!s_listening)
            {
                s_listening = true;
                // Peers.Joined and Left add to the protocol of Volund's network object, which is replaced only when Volund
                // itself unloads (PeerNetwork.Stop, from VolundPlugin's teardown): one subscription serves the session.
                try
                {
                    Peers.Joined += OnJoined;
                    Peers.Left += OnLeft;
                }
                catch (Exception e) { s_listenError = $"subscribing to Peers.Joined and Left threw {e.GetType().Name}: {e.Message}"; }
            }
            WatchBeforeJoin();
            s_flood?.Tick();
            s_adminRestore?.ExpireIfDue();
            s_lines?.ExpireIfDue();
        }

        private static void OnJoined(PeerConnection c) => Note(true, c);
        private static void OnLeft(PeerConnection c) => Note(false, c);

        private static void Note(bool join, PeerConnection c)
        {
            s_events.Add(new PeerEvent { Seq = ++s_seq, Join = join, Peer = c.Peer, Handle = HandleId(c), Net = ZNet.instance });
            if (s_events.Count > 2000) s_events.RemoveRange(0, 1000);
        }

        /// <summary>The events of this process's current session (the ZNet object of this connection or server world).</summary>
        private static List<PeerEvent> SessionEvents() => s_events.Where(e => ReferenceEquals(e.Net, ZNet.instance) && ZNet.instance != null).ToList();

        // The dedicated server's reading before its first client joined, refreshed each second until then.
        private sealed class BeforeJoin
        {
            public string Role, Problem;
            public bool PeerUsable, GuardUsable;
            public int PeerLines = -1;
        }

        private static BeforeJoin s_before;
        private static bool s_joined;
        private static float s_nextReading;
        private static int s_zoneFrame = -1;

        /// <summary>
        /// On a dedicated server, once its world has started (a frame after ZoneSystem exists, as the self-check group
        /// waits) and while no peer is connected (ZNet.GetPeers, ZNet.cs:2898): the services' states, the self-check
        /// report's role and the number of peer-channel lines in the log, once a second; the first peer freezes it.
        /// </summary>
        private static void WatchBeforeJoin()
        {
            if (s_joined || !Observe.IsDedicated) return;
            if (ZoneSystem.instance == null || ZNet.World == null) return;
            if (s_zoneFrame < 0) s_zoneFrame = Time.frameCount;
            if (Time.frameCount <= s_zoneFrame) return;
            if (ZNet.instance.GetPeers().Count > 0)
            {
                s_joined = true;
                return;
            }
            if (Time.realtimeSinceStartup < s_nextReading) return;
            s_nextReading = Time.realtimeSinceStartup + 1f;
            var report = SelfCheckReport.Read(out string problem);
            var lines = LogFile.ReadLines();
            s_before = new BeforeJoin
            {
                Role = report?.Role,
                Problem = problem ?? (lines == null ? $"{LogFile.RelativePath} could not be read" : null),
                PeerUsable = Api.IsUsable(ServiceNames.PeerChannel),
                GuardUsable = Api.IsUsable(ServiceNames.AdminListGuard),
                PeerLines = lines?.Count(l => l.Contains("peer-channel:")) ?? -1,
            };
        }

        // ---------------------------------------------------------------- server side: fixtures

        private static Endpoint s_server;
        private static AdminRestore s_adminRestore;
        private static Lines s_lines;
        private static Flood s_flood;
        private static readonly System.Diagnostics.Stopwatch s_clock = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>
        /// The server's admin list, put back from a copy. On the server ZNet.GetAdminList returns m_adminListForRpc, which
        /// Awake set to the live list object of the admin SyncedList (server ZNet.cs:370, 2678-2681; SyncedList.GetList
        /// returns its m_list, assembly_utils SyncedList.cs:33-37), and ZNet.IsAdmin reads that SyncedList (server
        /// ZNet.cs:2993-2996, 1326-1340). Changing the list object changes the game's check in memory; the file is
        /// written only by SyncedList.Add and Remove, which this does not call. Restored when released, and by itself
        /// after two minutes if no recovery runs (the last scenario of a run).
        /// </summary>
        private sealed class AdminRestore : IDisposable
        {
            private readonly List<string> saved;
            private readonly double expires;
            private bool done;

            internal AdminRestore(List<string> saved)
            {
                this.saved = saved;
                expires = s_clock.Elapsed.TotalSeconds + 120;
            }

            internal void ExpireIfDue()
            {
                if (!done && s_clock.Elapsed.TotalSeconds > expires)
                {
                    ScenarioPlugin.Log?.LogWarning("peer scenarios: the admin list was left changed; restored it");
                    Dispose();
                }
            }

            public void Dispose()
            {
                if (done) return;
                done = true;
                var list = ZNet.instance?.GetAdminList();
                if (list != null)
                {
                    list.Clear();
                    list.AddRange(saved);
                }
                if (s_adminRestore == this) s_adminRestore = null;
            }
        }

        /// <summary>Volund's log lines on this process while held, with their real time; ends by itself after three minutes.</summary>
        private sealed class Lines : ILogListener
        {
            internal readonly List<(double At, LogLevel Level, string Text)> All = new List<(double, LogLevel, string)>();
            private readonly object gate = new object();
            private readonly double expires = s_clock.Elapsed.TotalSeconds + 180;
            private bool done;

            internal static Lines Start()
            {
                var lines = new Lines();
                BepInEx.Logging.Logger.Listeners.Add(lines);
                return lines;
            }

            public void LogEvent(object sender, LogEventArgs e)
            {
                if (done || e.Source?.SourceName != VolundSource) return;
                lock (gate) All.Add((s_clock.Elapsed.TotalSeconds, e.Level, e.Data?.ToString() ?? ""));
            }

            internal List<(double At, LogLevel Level, string Text)> Copy()
            {
                lock (gate) return All.ToList();
            }

            internal void ExpireIfDue()
            {
                if (!done && s_clock.Elapsed.TotalSeconds > expires) Dispose();
            }

            public void Dispose()
            {
                if (done) return;
                done = true;
                BepInEx.Logging.Logger.Listeners.Remove(this);
                if (s_lines == this) s_lines = null;
            }
        }

        /// <summary>
        /// The queue-yield flood on the server: ten seconds of world-sync bytes to the client without the flood, then
        /// ToPeer with one payload every frame for the given seconds, the socket queue read before each call. World-sync
        /// bytes are the game's ZDOData packages to that client (sent from ZDOMan.SendZDOs, server ZDOMan.cs:1043-1106),
        /// counted by an observation patch on ZRpc.Invoke that exists only while the flood measures. Stops and removes the
        /// patch by itself when its time is up, released or not.
        /// </summary>
        private sealed class Flood : IDisposable
        {
            private const float Baseline = 10f;
            internal readonly long Peer;
            internal readonly int Length, FrameBytes;
            private readonly byte[] payload;
            private readonly float start, floodFrom, end;
            private readonly ZRpc rpc;
            private Harmony harmony;
            internal bool Done;
            internal int Calls, Sent, Limited, Other, BadSent, BadLimited, FitsButLimited, NearLine;
            internal string Others = "";
            internal long BytesBefore, BytesDuring;
            internal float Sync0, Sync1;

            internal Flood(long peer, float seconds, int length)
            {
                Peer = peer;
                Length = length;
                FrameBytes = Frame(length, relay: false);
                payload = Payload(9000, length);
                rpc = ZNet.instance.GetPeer(peer)?.m_rpc ?? throw new InvalidOperationException($"no connected peer {peer}");
                start = Time.realtimeSinceStartup;
                floodFrom = start + Baseline;
                end = floodFrom + seconds;
                harmony = new Harmony(ScenarioPlugin.Guid + ".peer.flood");
                harmony.Patch(AccessTools.DeclaredMethod(typeof(ZRpc), nameof(ZRpc.Invoke), new[] { typeof(string), typeof(object[]) })
                              ?? throw new MissingMethodException(nameof(ZRpc), nameof(ZRpc.Invoke)),
                    prefix: new HarmonyMethod(typeof(PeerChannelScenarios).GetMethod(nameof(SeeInvoke), BindingFlags.Static | BindingFlags.NonPublic)));
            }

            internal void Count(ZRpc target, int bytes)
            {
                if (Done || !ReferenceEquals(target, rpc)) return;
                if (Time.realtimeSinceStartup < floodFrom) BytesBefore += bytes;
                else BytesDuring += bytes;
            }

            internal void Tick()
            {
                if (Done) return;
                float now = Time.realtimeSinceStartup;
                if (now < floodFrom) return;
                if (now >= end || s_server == null)
                {
                    if (s_server == null) Others += "the server channel closed; ";
                    Stop();
                    return;
                }
                Calls++;
                var zp = ZNet.instance?.GetPeer(Peer);
                if (zp == null)
                {
                    Other++;
                    Others += "peer gone; ";
                    return;
                }
                // The library reads ISocket.GetSendQueueSize for the same socket inside the call (PeerNetwork.QueuedBytes).
                int queue = zp.m_socket.GetSendQueueSize();
                var result = s_server.Channel.ToPeer(Peer, payload);
                bool over = queue + FrameBytes > QueueLine;
                if (Math.Abs(queue + FrameBytes - QueueLine) <= 1200) NearLine++;
                if (result == SendResult.Sent)
                {
                    Sent++;
                    if (over) BadSent++;
                }
                else if (result == SendResult.RateLimited)
                {
                    Limited++;
                    if (!over) FitsButLimited++;
                }
                else
                {
                    Other++;
                    if (Others.Length < 200) Others += result + "; ";
                }
                if (over && result != SendResult.RateLimited) BadLimited++;
            }

            private void Stop()
            {
                if (Done) return;
                Done = true;
                float now = Time.realtimeSinceStartup;
                Sync0 = Math.Max(0.001f, Math.Min(now, floodFrom) - start);
                Sync1 = Math.Max(0f, now - floodFrom);
                harmony?.UnpatchSelf();
                harmony = null;
            }

            public void Dispose()
            {
                Stop();
                if (s_flood == this) s_flood = null;
            }
        }

        /// <summary>Observation only: counts the bytes of the game's world-sync packages to the flooded client.</summary>
        private static void SeeInvoke(ZRpc __instance, string method, object[] parameters)
        {
            if (s_flood == null || method != "ZDOData" || parameters == null || parameters.Length == 0) return;
            if (parameters[0] is ZPackage pkg) s_flood.Count(__instance, pkg.Size());
        }

        // ---------------------------------------------------------------- server side: the query

        private static string Answer(long sender, string[] args, ServerAnswer a)
        {
            string verb = args.Length > 0 ? args[0] : "";
            try
            {
                switch (verb)
                {
                    case "open" when args.Length == 2: return Open(args[1], a);
                    case "got" when args.Length == 2: return GotSince(L(args[1]), a);
                    case "send" when args.Length == 4: return Send(args[1], (int)L(args[2]), (int)L(args[3]), a);
                    case "toall" when args.Length == 3: return ToAll((int)L(args[1]), (int)L(args[2]), a);
                    case "state" when args.Length == 1: return State(a);
                    case "identify" when args.Length == 2: return Identify(L(args[1]), a);
                    case "identity-watch" when args.Length == 1: return IdentityWatch(sender, a);
                    case "identity-now" when args.Length == 1: return IdentityNow(sender, a);
                    case "identity-events" when args.Length == 1: return IdentityEvents(sender, a);
                    case "identify-handle" when args.Length == 2:
                    {
                        int hid = (int)L(args[1]);
                        if (hid < 0 || hid >= s_handles.Count) return $"no handle {hid}";
                        a.Put("found", Peers.TryIdentify(s_handles[hid], out _));
                        return null;
                    }
                    case "admin" when args.Length == 2: return AdminState(L(args[1]), a);
                    case "admin-set" when args.Length == 3: return AdminSet(args[1] == "true", args[2], a);
                    case "counters" when args.Length == 1:
                    {
                        var c = ReadCounters(out string problem);
                        if (c == null) return problem;
                        a.Put("rate", c[0]).Put("relay", c[1]).Put("warn", c[2]);
                        return null;
                    }
                    case "queue-counters" when args.Length == 1:
                    {
                        var c = Peers.Counters;
                        a.Put("refusals", c.QueueRefusals).Put("keptDrops", c.KeptDrops).Put("keptSent", c.KeptSent);
                        return null;
                    }
                    case "before" when args.Length == 1:
                    {
                        var b = s_before;
                        a.Put("taken", b != null).Put("listening", s_listenError ?? (s_listening ? "yes" : "no"));
                        if (b == null) return null;
                        a.Put("role", b.Role ?? "").Put("problem", b.Problem ?? "").Put("peerUsable", b.PeerUsable)
                            .Put("guardUsable", b.GuardUsable).Put("peerLines", b.PeerLines);
                        return null;
                    }
                    case "logfile" when args.Length == 2:
                    {
                        var lines = LogFile.ReadLines();
                        if (lines == null) return $"{LogFile.RelativePath} could not be read";
                        a.Put("n", lines.Count(l => l.Contains(args[1])));
                        return null;
                    }
                    case "capture" when args.Length == 1:
                    {
                        s_lines?.Dispose();
                        var lines = Lines.Start();
                        s_lines = lines;
                        a.Put("id", ServerFixtures.Hold("Volund log capture", lines));
                        return null;
                    }
                    case "lines" when args.Length == 2:
                    {
                        if (s_lines == null) return "no log capture held";
                        var all = s_lines.Copy();
                        var match = all.Where(l => l.Text.Contains(args[1])).ToList();
                        a.Put("n", match.Count).Put("times", string.Join(",", match.Select(l => R(l.At))))
                            .Put("faults", all.Count(l => l.Text.Contains(FaultPeer) || l.Text.Contains(FaultGuard)))
                            .Put("errors", string.Join(" | ", all.Where(l => (l.Level & (LogLevel.Error | LogLevel.Fatal)) != 0).Select(l => l.Text).Take(5)))
                            .Put("repeats", all.GroupBy(l => l.Text).Select(g => g.Count()).DefaultIfEmpty(0).Max())
                            .Put("repeatText", all.GroupBy(l => l.Text).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? "");
                        return null;
                    }
                    case "flood" when args.Length == 4:
                    {
                        if (s_server == null) return "no server channel open";
                        if (s_flood != null) return "a flood is already running";
                        var flood = new Flood(L(args[1]), (float)L(args[2]), (int)L(args[3]));
                        s_flood = flood;
                        a.Put("id", ServerFixtures.Hold("queue flood and its observation patch", flood)).Put("frame", flood.FrameBytes);
                        return null;
                    }
                    case "flood-result" when args.Length == 1:
                    {
                        var f = s_flood;
                        if (f == null) return "no flood held";
                        a.Put("done", f.Done).Put("calls", f.Calls).Put("sent", f.Sent).Put("limited", f.Limited).Put("other", f.Other)
                            .Put("others", f.Others).Put("badSent", f.BadSent).Put("badLimited", f.BadLimited)
                            .Put("fitsButLimited", f.FitsButLimited).Put("nearLine", f.NearLine).Put("frame", f.FrameBytes)
                            .Put("syncBefore", f.BytesBefore / (double)Math.Max(0.001f, f.Sync0))
                            .Put("syncDuring", f.Sync1 > 0 ? f.BytesDuring / (double)f.Sync1 : 0d);
                        return null;
                    }
                }
            }
            catch (Exception e) { return $"{verb} threw {e.GetType().Name}: {e.Message}"; }
            return "usage: volund-peer open record|throw | got <seq> | send <peer|h<handle>|server> <bytes> <tag> | toall <bytes> <tag> | state" +
                   " | identify <peer> | identify-handle <handle> | identity-watch | identity-now | identity-events | admin <peer> | admin-set true|false <steam id> | counters | queue-counters | before" +
                   " | logfile <text> | capture | lines <text> | flood <peer> <seconds> <bytes> | flood-result";
        }

        private static string Open(string mode, ServerAnswer a)
        {
            if (mode != "record" && mode != "throw") return "mode record or throw";
            if (s_server != null) return "a server test channel is already open";
            var ep = Endpoint.Open();
            ep.ThrowAll = mode == "throw";
            s_server = ep;
            a.Put("id", ServerFixtures.Hold("server test channel (" + mode + ")", new Release(() =>
            {
                ep.Dispose();
                if (s_server == ep) s_server = null;
            }))).Put("seq", s_seq);
            return null;
        }

        private static string GotSince(long seq, ServerAnswer a)
        {
            if (s_server == null) return "no server test channel open";
            var list = s_server.Since(seq);
            a.Put("n", list.Count).Put("max", MaxInWindow(list.Select(g => (double)g.At), 1.0)).Put("seq", s_seq)
                .Put("intact", list.Count(g => g.Tag >= 0));
            for (int i = 0; i < list.Count && i < 100; i++)
            {
                var g = list[i];
                a.Put("r" + i, $"{g.Seq}|{g.Sender}|{g.Handle}|{(g.FromServer ? 1 : 0)}|{g.Length}|{g.Tag}|{g.HandlePeer}");
            }
            return null;
        }

        private static string Send(string target, int length, int tag, ServerAnswer a)
        {
            if (s_server == null) return "no server test channel open";
            var bytes = Payload(tag, length);
            SendResult result;
            if (target == "server") result = s_server.Channel.ToServer(bytes);
            else if (target.StartsWith("h", StringComparison.Ordinal))
            {
                int hid = (int)L(target.Substring(1));
                if (hid < 0 || hid >= s_handles.Count) return $"no handle {hid}";
                a.Put("queue", QueueOf(s_handles[hid].Peer));
                result = s_server.Channel.ToPeer(s_handles[hid], bytes);
            }
            else
            {
                long peer = L(target);
                a.Put("queue", QueueOf(peer));
                result = s_server.Channel.ToPeer(peer, bytes);
            }
            a.Put("result", result.ToString());
            return null;
        }

        /// <summary>The game's send queue to a peer (ISocket.GetSendQueueSize; ZSteamSocket.cs:342-360), or -1.</summary>
        private static long QueueOf(long peer) => ZNet.instance?.GetPeer(peer)?.m_socket?.GetSendQueueSize() ?? -1;

        private static string ToAll(int length, int tag, ServerAnswer a)
        {
            if (s_server == null) return "no server test channel open";
            var result = s_server.Channel.ToAll(Payload(tag, length), out var destinations);
            a.Put("result", result.ToString()).Put("n", destinations.Count)
                .Put("dest", string.Join(";", destinations.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}")));
            return null;
        }

        private static string State(ServerAnswer a)
        {
            var events = SessionEvents();
            a.Put("local", Peers.Local).Put("game", ZNet.GetUID()).Put("isServer", Peers.IsServer)
                .Put("ready", string.Join(",", Peers.Ready.Select(p => Observe.Text(p))))
                .Put("peerUsable", Api.IsUsable(ServiceNames.PeerChannel)).Put("guardUsable", Api.IsUsable(ServiceNames.AdminListGuard))
                .Put("listening", s_listenError ?? (s_listening ? "yes" : "no"))
                // The game's ready connections: a peer is ready once its peer info set m_uid (ZNetPeer.IsReady; ZNet.cs:1122).
                .Put("gamePeers", string.Join(",", ZNet.instance.GetPeers().Where(p => p.IsReady()).Select(p => Observe.Text(p.m_uid))))
                .Put("events", string.Join(";", events.Skip(Math.Max(0, events.Count - 80)).Select(e => $"{e.Seq}|{(e.Join ? "J" : "L")}|{e.Peer}|{e.Handle}")))
                .Put("seq", s_seq);
            return null;
        }

        private static string Identify(long peer, ServerAnswer a)
        {
            bool found = Peers.TryIdentify(peer, out var who);
            a.Put("found", found).Put("onlineBackend", ZNet.m_onlineBackend.ToString());
            if (found)
            {
                a.Put("peer", who.Peer).Put("backend", who.Backend.ToString()).Put("platform", who.PlatformUser)
                    .Put("reported", who.ReportedPlatformUser).Put("player", who.ReportedPlayerId)
                    .Put("charUser", who.ReportedCharacter.User).Put("charId", (long)who.ReportedCharacter.Id);
            }
            var joined = SessionEvents().LastOrDefault(e => e.Join && e.Peer == peer);
            a.Put("handle", joined?.Handle ?? -1);
            if (joined != null)
            {
                bool viaHandle = Peers.TryIdentify(s_handles[joined.Handle], out var byHandle);
                a.Put("hfound", viaHandle).Put("hsame", viaHandle && found && byHandle == who);
            }
            return null;
        }

        /// <summary>Peers.IdentityChanged on the server, held as a fixture: each event's connection, identity and times.</summary>
        private sealed class IdentityLog : IDisposable
        {
            internal readonly List<(long Peer, PeerIdentity Who, double At, double World)> Events = new List<(long, PeerIdentity, double, double)>();
            internal readonly double Since = Time.realtimeSinceStartupAsDouble;
            private readonly Action<PeerConnection, PeerIdentity> handler;
            internal IdentityLog()
            {
                handler = (connection, who) =>
                    Events.Add((connection.Peer, who, Time.realtimeSinceStartupAsDouble, Observe.WorldTime ?? double.NaN));
                Peers.IdentityChanged += handler;
            }
            public void Dispose()
            {
                Peers.IdentityChanged -= handler;
                if (ReferenceEquals(s_identities, this)) s_identities = null;
            }
        }

        private static IdentityLog s_identities;

        private static ServerAnswer PutIdentity(ServerAnswer a, PeerIdentity who, string suffix = "") =>
            a.Put("player" + suffix, who.ReportedPlayerId).Put("charUser" + suffix, who.ReportedCharacter.User)
                .Put("charId" + suffix, (long)who.ReportedCharacter.Id);

        /// <summary>
        /// Subscribes to Peers.IdentityChanged, then reads TryIdentify once for each ready connection, as the event's XML
        /// asks of a subscriber; answers the asking connection's reading and the server's real time.
        /// </summary>
        private static string IdentityWatch(long sender, ServerAnswer a)
        {
            if (!Peers.IsServer) return "not the server";
            s_identities?.Dispose();
            var log = new IdentityLog();
            s_identities = log;
            string id = ServerFixtures.Hold("Peers.IdentityChanged listener", log);
            int ready = 0, identified = 0;
            bool mine = false;
            PeerIdentity me = default;
            foreach (long peer in Peers.Ready)
            {
                ready++;
                if (!Peers.TryConnection(peer, out var connection) || !Peers.TryIdentify(connection, out var who)) continue;
                if (who.ReportedPlayerId != 0) identified++;
                if (peer != sender) continue;
                mine = true;
                me = who;
            }
            a.Put("id", id).Put("at", log.Since).Put("ready", ready).Put("identified", identified).Put("known", mine);
            if (mine) PutIdentity(a, me);
            return null;
        }

        /// <summary>The asking connection's identity now, with the server's real time.</summary>
        private static string IdentityNow(long sender, ServerAnswer a)
        {
            bool known = Peers.TryIdentify(sender, out var who) && who.Peer == sender;
            a.Put("at", Time.realtimeSinceStartupAsDouble).Put("known", known);
            if (known) PutIdentity(a, who);
            return null;
        }

        /// <summary>Every event the held listener recorded, in order; "mine" marks the asking connection's.</summary>
        private static string IdentityEvents(long sender, ServerAnswer a)
        {
            var log = s_identities;
            if (log == null) return "no Peers.IdentityChanged listener held";
            var events = log.Events.ToList();
            a.Put("n", events.Count).Put("since", log.Since).Put("at", Time.realtimeSinceStartupAsDouble);
            for (int i = 0; i < events.Count; i++)
            {
                var e = events[i];
                string n = Observe.Text(i);
                a.Put("peer" + n, e.Peer).Put("mine" + n, e.Peer == sender).Put("t" + n, e.At).Put("world" + n, e.World);
                PutIdentity(a, e.Who, n);
            }
            return null;
        }

        private static string AdminState(long peer, ServerAnswer a)
        {
            bool volund = Peers.IsAdmin(peer);
            if (!Peers.TryIdentify(peer, out var who)) return $"the server cannot identify peer {peer}";
            a.Put("volund", volund).Put("game", ZNet.instance.IsAdmin(who.ReportedPlatformUser)).Put("reported", who.ReportedPlatformUser)
                .Put("guard", Api.IsUsable(ServiceNames.AdminListGuard)).Put("list", string.Join("|", ZNet.instance.GetAdminList()));
            return null;
        }

        private static string AdminSet(bool listed, string steamId, ServerAnswer a)
        {
            if (!Observe.IsDedicated) return "the admin list is changed on the dedicated server only";
            var list = ZNet.instance.GetAdminList();
            if (s_adminRestore == null)
            {
                s_adminRestore = new AdminRestore(list.ToList());
                a.Put("id", ServerFixtures.Hold("admin list (put back from a copy)", s_adminRestore));
            }
            // ListContainsId accepts a Steam user as "Steam_<id>" or as the bare number (server ZNet.cs:1333).
            if (listed)
            {
                if (!list.Contains(steamId)) list.Add(steamId);
            }
            else list.RemoveAll(e => e == steamId || e == "Steam_" + steamId);
            a.Put("list", string.Join("|", list));
            return null;
        }

        // ---------------------------------------------------------------- this process's peer-channel counters

        /// <summary>The rate drops, relay drops and suppressed warnings, read live from <c>Peers.Counters</c> (the values the
        /// self-check report records; the file itself is rewritten at most once a minute when only they change).</summary>
        private static long[] ReadCounters(out string problem)
        {
            problem = null;
            var c = Peers.Counters;
            return new[] { c.RateDrops, c.RelayDrops, c.WarningsSuppressed };
        }

        private static IEnumerator Counters(TestContext ctx, bool onServer, Action<long[]> got)
        {
            if (!onServer)
            {
                var c = ReadCounters(out string problem);
                if (c == null) ctx.Fail(problem);
                got(c);
                yield break;
            }
            ServerReply reply = null;
            yield return s_peer.Ask(ctx, new[] { "counters" }, r => reply = r);
            if (reply == null) { got(null); yield break; }
            long? rate = reply.Long("rate"), relay = reply.Long("relay"), warn = reply.Long("warn");
            got(rate.HasValue && relay.HasValue && warn.HasValue ? new[] { rate.Value, relay.Value, warn.Value } : null);
        }

        /// <summary>
        /// The counters once they have stopped changing for 3 real seconds. They are read live (<c>Peers.Counters</c>), so
        /// the wait only covers frames still on the way to the machine that counts them.
        /// </summary>
        private static IEnumerator Settled(TestContext ctx, bool onServer, Action<long[]> got)
        {
            const float Quiet = 3f, Most = 60f;
            float start = Time.realtimeSinceStartup, since = start;
            long[] last = null;
            while (true)
            {
                long[] now = null;
                yield return Counters(ctx, onServer, c => now = c);
                if (now == null) { got(null); yield break; }
                float t = Time.realtimeSinceStartup;
                if (last == null || !now.SequenceEqual(last))
                {
                    last = now;
                    since = t;
                }
                else if (t - since >= Quiet)
                {
                    ctx.Log($"{(onServer ? "server" : "local")} counters: rate {last[0]}, relay {last[1]}, warnings suppressed {last[2]}");
                    got(last);
                    yield break;
                }
                if (t - start > Most)
                {
                    ctx.Fail($"the {(onServer ? "server's " : "")}self-check counters kept changing for {Most} s (last {string.Join(",", last)})");
                    got(null);
                    yield break;
                }
                yield return ctx.WaitRealtime(0.5f);
            }
        }

        // ---------------------------------------------------------------- client side: helpers

        private static IEnumerator Ask(TestContext ctx, Action<ServerReply> got, params string[] args) => s_peer.Ask(ctx, args, got);

        /// <summary>Opens the server's test channel (a held fixture) and notes its id and the server's sequence at that moment.</summary>
        private static IEnumerator OpenServer(TestContext ctx, string mode, List<string> held, Action<long?> seq)
        {
            ServerReply reply = null;
            yield return Ask(ctx, r => reply = r, "open", mode);
            if (reply == null) { seq(null); yield break; }
            held.Add(reply.Text("id"));
            seq(reply.Long("seq"));
        }

        private static IEnumerator ReleaseAll(TestContext ctx, List<string> held)
        {
            for (int i = held.Count - 1; i >= 0; i--) yield return ServerFixtures.Release(ctx, held[i]);
            held.Clear();
        }

        private static IEnumerator StartServerLines(TestContext ctx, List<string> held)
        {
            ServerReply reply = null;
            yield return Ask(ctx, r => reply = r, "capture");
            if (reply != null) held.Add(reply.Text("id"));
        }

        /// <summary>The gate's rule for every run, on the server while this scenario held its capture: no fault line, no Volund error.</summary>
        private static IEnumerator CheckServerLines(TestContext ctx)
        {
            ServerReply reply = null;
            yield return Ask(ctx, r => reply = r, "lines", "peer-channel:");
            if (reply == null) yield break;
            ctx.AssertEqual(reply.Long("faults"), 0L, "no 'disabled after a fault' line for peer-channel or admin-list-guard in the server's log");
            ctx.AssertEqual(reply.Text("errors"), "", "no Volund error in the server's log");
        }

        /// <summary>The gate's rule for every run, on this process: no fault line and no Volund error among the captured lines.</summary>
        private static void CheckLocalLines(TestContext ctx, LogCapture lines)
        {
            var all = lines.Lines;
            ctx.Assert(!all.Any(l => l.Contains(FaultPeer) || l.Contains(FaultGuard)),
                "no 'disabled after a fault' line for peer-channel or admin-list-guard in this process's log");
            var errors = all.Where(l => l.StartsWith("Error", StringComparison.Ordinal) || l.StartsWith("Fatal", StringComparison.Ordinal)).ToList();
            ctx.Assert(errors.Count == 0, $"no Volund error in this process's log ({string.Join(" | ", errors.Take(3))})");
        }

        private static LogCapture VolundLines(Scope scope) => LogCapture.Start(scope, e => e.Source?.SourceName == VolundSource);

        private static Endpoint OpenClient(Scope scope)
        {
            var ep = Endpoint.Open();
            scope.Undo("client test channel", ep.Dispose);
            return ep;
        }

        private sealed class AdminAnswer
        {
            public bool Done, DuringCall;
            public bool? Value;
            public int Frame, CallFrame;
            public float At, CallAt;
        }

        private static AdminAnswer AskAdmin()
        {
            var answer = new AdminAnswer { CallFrame = Time.frameCount, CallAt = Time.realtimeSinceStartup };
            bool inCall = true;
            Peers.AskAdmin(v =>
            {
                answer.Done = true;
                answer.Value = v;
                answer.Frame = Time.frameCount;
                answer.At = Time.realtimeSinceStartup;
                answer.DuringCall = inCall;
            });
            inCall = false;
            return answer;
        }

        /// <summary>AskAdmin answers <paramref name="expected"/>, from a later Volund update than the call (see the class remarks), within 5 s.</summary>
        private static IEnumerator ExpectAdmin(TestContext ctx, bool expected, string state)
        {
            var answer = AskAdmin();
            yield return Waits.Until(ctx, () => answer.Done, 8f, $"AskAdmin answers ({state})");
            if (!answer.Done) yield break;
            ctx.Assert(!answer.DuringCall, $"AskAdmin's callback did not run inside the call ({state})");
            ctx.Assert(answer.Frame > answer.CallFrame, $"AskAdmin's callback ran from a later Volund update: frame {answer.Frame} after the call's {answer.CallFrame} ({state})");
            ctx.Assert(answer.At - answer.CallAt <= 5f, $"AskAdmin answered within 5 s ({answer.At - answer.CallAt:0.###} s; {state})");
            ctx.AssertEqual(answer.Value, (bool?)expected, $"AskAdmin's answer ({state})");
        }

        private struct Ev
        {
            public long Seq;
            public bool Join;
            public long Peer;
            public int Handle;
        }

        private static List<Ev> Events(string text) => string.IsNullOrEmpty(text)
            ? new List<Ev>()
            : text.Split(';').Select(s => s.Split('|')).Select(p => new Ev { Seq = L(p[0]), Join = p[1] == "J", Peer = L(p[2]), Handle = (int)L(p[3]) }).ToList();

        private static List<long> Ids(string text) => string.IsNullOrEmpty(text) ? new List<long>() : text.Split(',').Select(L).ToList();

        private struct Rec
        {
            public long Seq, Sender, HandlePeer;
            public int Handle, Length, Tag;
            public bool FromServer;
        }

        private static List<Rec> Records(ServerReply reply)
        {
            var list = new List<Rec>();
            for (int i = 0; reply.Has("r" + i); i++)
            {
                var p = reply.Values["r" + i].Split('|');
                list.Add(new Rec
                {
                    Seq = L(p[0]), Sender = L(p[1]), Handle = (int)L(p[2]), FromServer = p[3] == "1", Length = (int)L(p[4]), Tag = (int)L(p[5]),
                    HandlePeer = L(p[6]),
                });
            }
            return list;
        }

        /// <summary>Polls the server's received messages after <paramref name="seq"/> until their number stops changing for <paramref name="quiet"/> s.</summary>
        private static IEnumerator ServerQuiet(TestContext ctx, long seq, float quiet, float most, Action<ServerReply> got)
        {
            float start = Time.realtimeSinceStartup, since = start;
            long last = -1;
            ServerReply reply = null;
            while (true)
            {
                ServerReply now = null;
                yield return Ask(ctx, r => now = r, "got", Observe.Text(seq));
                if (now == null) { got(null); yield break; }
                reply = now;
                long n = now.Long("n") ?? -1;
                float t = Time.realtimeSinceStartup;
                if (n != last)
                {
                    last = n;
                    since = t;
                }
                else if (t - since >= quiet) break;
                if (t - start > most) break;
                yield return ctx.WaitRealtime(0.25f);
            }
            got(reply);
        }

        /// <summary>Waits until no new message reaches the client's handler for <paramref name="quiet"/> s.</summary>
        private static IEnumerator ClientQuiet(TestContext ctx, Endpoint ep, float quiet, float most)
        {
            float start = Time.realtimeSinceStartup, since = start;
            int last = ep.Received.Count;
            while (Time.realtimeSinceStartup - since < quiet && Time.realtimeSinceStartup - start < most)
            {
                if (ep.Received.Count != last)
                {
                    last = ep.Received.Count;
                    since = Time.realtimeSinceStartup;
                }
                yield return null;
            }
        }

        private static IEnumerator ServerState(TestContext ctx, Action<ServerReply> got) => Ask(ctx, got, "state");

        /// <summary>The client's facts as the game holds them: its own peer ID and the server's.</summary>
        private static bool ClientIds(TestContext ctx, out long me, out long server)
        {
            // The ID this client sent in its peer info is its ZDOMan session ID (ZNet.SendPeerInfo, ZNet.cs:945; GetUID, 2075-2078);
            // the server's is the m_uid its peer info set on the server peer (ZNet.cs:1122; GetServerPeer, 2870-2891).
            me = ZNet.GetUID();
            server = ZNet.instance?.GetServerPeer()?.m_uid ?? 0;
            if (!HarnessMode.ClientOfServer) { ctx.Fail("runs on a client of the dedicated test server"); return false; }
            if (server == 0) { ctx.Fail("no ready server peer (ZNet.GetServerPeer)"); return false; }
            return true;
        }

        /// <summary>
        /// This client's 17-digit Steam ID, read from the game: UserInfo.GetLocalUser().UserId is the platform's local user
        /// (UserInfo.cs:9-16), printed "Steam_" plus the number (Splatform PlatformUserID.ToString and GetPlatformPrefix).
        /// Read through reflection only because its type lives in an assembly this plugin does not reference.
        /// </summary>
        private static string LocalSteamId(out string problem)
        {
            problem = null;
            try
            {
                object id = typeof(UserInfo).GetField("UserId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(UserInfo.GetLocalUser());
                string text = id?.ToString() ?? "";
                const string Prefix = "Steam_";
                string digits = text.StartsWith(Prefix, StringComparison.Ordinal) ? text.Substring(Prefix.Length) : null;
                if (digits == null || digits.Length != 17 || !digits.All(c => c >= '0' && c <= '9'))
                {
                    problem = $"this client's platform user is '{text}', not a 17-digit Steam ID";
                    return null;
                }
                return digits;
            }
            catch (Exception e)
            {
                problem = $"reading this client's platform user threw {e.GetType().Name}: {e.Message}";
                return null;
            }
        }

        private static long L(string s) => long.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture);
        private static string R(double v) => v.ToString("R", CultureInfo.InvariantCulture);

        /// <summary>The largest number of times within any window shorter than <paramref name="window"/> seconds.</summary>
        private static int MaxInWindow(IEnumerable<double> times, double window)
        {
            var t = times.OrderBy(x => x).ToList();
            int best = 0, lo = 0;
            for (int hi = 0; hi < t.Count; hi++)
            {
                while (t[hi] - t[lo] >= window) lo++;
                best = Math.Max(best, hi - lo + 1);
            }
            return best;
        }

        private static int Count(IReadOnlyList<long> list, long id) => list.Count(x => x == id);

        // ---------------------------------------------------------------- 1. channel.local (single player)

        private static IEnumerator Local(TestContext ctx)
        {
            if (HarnessMode.ClientOfServer || !Observe.IsServer) { ctx.Fail("runs in single player, where this process is the world's server"); yield break; }
            using (var scope = Scope.Open(ctx))
            {
                var lines = VolundLines(scope);
                ctx.Assert(Api.GetStatus(ServiceNames.PeerChannel).IsUsable, "peer-channel usable");
                ctx.Assert(Api.GetStatus(ServiceNames.AdminListGuard).IsUsable, "admin-list-guard usable");
                ctx.Assert(Peers.IsServer, "Peers.IsServer");
                ctx.AssertEqual(Peers.Ready.Count, 0, $"Peers.Ready is empty ({string.Join(",", Peers.Ready)})");
                if (ctx.Failed) yield break;
                long local = Peers.Local;
                var ep = OpenClient(scope);

                // ToServer and ToPeer(Local): Queued, the handler not run inside either call, each delivered once later.
                byte[] p1 = Payload(1, 16), p2 = Payload(2, 16);
                ep.InCall = true;
                var r1 = ep.Channel.ToServer(p1);
                var r2 = ep.Channel.ToPeer(local, p2);
                ep.InCall = false;
                int sendFrame = Time.frameCount;
                ctx.AssertEqual(r1, SendResult.Queued, "ToServer on the host");
                ctx.AssertEqual(r2, SendResult.Queued, "ToPeer(Peers.Local) on the host");
                ctx.Assert(ep.Received.Count == 0, "the handler did not run inside either send");
                yield return Waits.Until(ctx, () => ep.Received.Any(g => g.Tag == 1) && ep.Received.Any(g => g.Tag == 2), 5f, "both loopback messages arrive");
                yield return ctx.WaitFrames(10);
                foreach (var (tag, sent) in new[] { (1, p1), (2, p2) })
                {
                    var all = ep.Received.Where(g => g.Tag == tag).ToList();
                    ctx.AssertEqual(all.Count, 1, $"message {tag} arrives once");
                    if (all.Count == 0) continue;
                    var g = all[0];
                    ctx.Assert(!g.DuringCall && g.Frame > sendFrame, $"message {tag} arrives from a later Volund update (frame {g.Frame}, sent in {sendFrame})");
                    ctx.AssertEqual(g.Sender, local, $"message {tag}: Sender == Peers.Local");
                    ctx.AssertEqual(g.HandlePeer, local, $"message {tag}: Connection.Peer == Peers.Local");
                    ctx.Assert(g.FromServer, $"message {tag}: FromServer");
                    ctx.Assert(g.Payload != null && g.Payload.SequenceEqual(sent), $"message {tag}: payload equal byte for byte");
                }

                // A message sent from inside the handler arrives on a later frame than that handler call.
                ep.EchoTag = 3;
                ep.EchoReply = 4;
                ctx.AssertEqual(ep.Channel.ToPeer(local, Payload(3, 16)), SendResult.Queued, "ToPeer(Local) of the message whose handler sends");
                yield return Waits.Until(ctx, () => ep.Received.Any(g => g.Tag == 4), 5f, "the message sent from inside the handler arrives");
                var reply = ep.Received.FirstOrDefault(g => g.Tag == 4);
                ctx.Log($"send from inside the handler returned {ep.EchoResult}");
                if (reply != null)
                    ctx.Assert(ep.EchoFrame >= 0 && reply.Frame > ep.EchoFrame, $"it arrives on a later frame ({reply.Frame}) than the handler call ({ep.EchoFrame})");
                ep.EchoTag = int.MinValue;

                // One byte over the limit; a channel opened over 8,192.
                ctx.AssertEqual(ep.Channel.ToServer(new byte[Limit + 1]), SendResult.TooLarge, "a payload one byte over the channel's limit");
                Exception opened = null;
                Channel over = null;
                try { over = Channels.Open(new Source(TestSource.PluginGuid, TestSource.Name + "-over"), Limit + 1, _ => { }); }
                catch (Exception e) { opened = e; }
                over?.Dispose();
                ctx.Assert(opened is ArgumentOutOfRangeException, $"Channels.Open with a limit of 8193 throws ArgumentOutOfRangeException ({opened?.GetType().Name ?? "no exception"})");

                // 250 one-byte sends in one frame: 200 Queued, 50 RateLimited, peerRateDrops +50. The settle also empties
                // the loopback's trailing second of the sends above.
                long[] before = null, after = null;
                yield return Settled(ctx, onServer: false, c => before = c);
                if (before == null) yield break;
                var results = new SendResult[250];
                for (int i = 0; i < results.Length; i++) results[i] = ep.Channel.ToPeer(local, Payload(100 + i, 1));
                ctx.AssertEqual(results.Take(200).Count(x => x == SendResult.Queued), 200, "the first 200 of 250 sends return Queued");
                ctx.AssertEqual(results.Skip(200).Count(x => x == SendResult.RateLimited), 50, "the other 50 return RateLimited");
                yield return Settled(ctx, onServer: false, c => after = c);
                if (after != null) ctx.AssertEqual(after[0] - before[0], 50L, "peerRateDrops rises by 50");

                // A handler that throws on one message: one peer-channel warning; later messages still arrive.
                ep.ThrowTag = 5;
                long mark = s_seq;
                foreach (int tag in new[] { 5, 6, 7 }) ep.Channel.ToPeer(local, Payload(tag, 16));
                yield return ctx.WaitFrames(2);
                ep.Channel.ToPeer(local, Payload(8, 16));
                yield return Waits.Until(ctx, () => new[] { 6, 7, 8 }.All(t => ep.Since(mark).Any(g => g.Tag == t)), 5f,
                    "the messages after the throwing one arrive");
                yield return ctx.WaitRealtime(1.5f);
                var warnings = lines.Lines.Where(l => l.Contains("peer-channel:") && l.Contains(ThrowMarker)).ToList();
                ctx.AssertEqual(warnings.Count, 1, $"the throw is logged once with a peer-channel: warning ({string.Join(" | ", warnings)})");
                ctx.Assert(warnings.All(l => l.StartsWith("Warning", StringComparison.Ordinal)), "as a warning");
                ep.ThrowTag = int.MinValue;

                // AskAdmin on the host: true, from a later Volund update.
                yield return ExpectAdmin(ctx, true, "the host");

                CheckLocalLines(ctx, lines);
            }
        }

        // ---------------------------------------------------------------- 2. server.channel.hello

        private static IEnumerator Hello(TestContext ctx)
        {
            if (!ClientIds(ctx, out long me, out long server)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var lines = VolundLines(scope);
                ServerReply before = null;
                yield return Ask(ctx, r => before = r, "before");
                if (before == null) yield break;
                if (before.Bool("taken") != true)
                {
                    ctx.Fail("no reading of the server before its first client joined (listening " + before.Text("listening") + ")");
                    yield break;
                }
                ctx.AssertEqual(before.Text("problem"), "", "the server's reading before its first client had its report and log");
                ctx.AssertEqual(before.Text("role"), "dedicated server", "the server's self-check had run, as a dedicated server, before anyone joined");
                ctx.AssertEqual(before.Bool("peerUsable"), (bool?)true, "peer-channel usable on the headless server");
                ctx.AssertEqual(before.Bool("guardUsable"), (bool?)true, "admin-list-guard usable on the headless server");
                ctx.AssertEqual(before.Long("peerLines"), 0L, "the server's log had no peer-channel: line before anyone joined");

                // The server: the client's ID listed once in Ready; one Joined for this connection, its handle's Peer that ID.
                ServerReply state = null;
                yield return Waits.Until(ctx, () => Peers.Ready.Contains(server), 15f, "the client's Peers.Ready lists the server");
                float end = Time.realtimeSinceStartup + 15f;
                while (true)
                {
                    yield return ServerState(ctx, r => state = r);
                    if (state == null) yield break;
                    if (Ids(state.Text("ready")).Contains(me) || Time.realtimeSinceStartup > end) break;
                    yield return ctx.WaitRealtime(0.5f);
                }
                ctx.AssertEqual(state.Text("listening"), "yes", "the server listens to Peers.Joined and Left");
                var ready = Ids(state.Text("ready"));
                ctx.AssertEqual(Count(ready, me), 1, $"the server's Peers.Ready lists the client's peer ID {me} once ({state.Text("ready")})");
                var events = Events(state.Text("events"));
                long lastLeft = events.Where(e => !e.Join && e.Peer == me).Select(e => e.Seq).DefaultIfEmpty(0).Max();
                var joins = events.Where(e => e.Join && e.Peer == me && e.Seq > lastLeft).ToList();
                ctx.AssertEqual(joins.Count, 1, $"the server's Peers.Joined fired once for this connection ({state.Text("events")})");
                int handle = joins.Count == 1 ? joins[0].Handle : -1;

                // The client: Ready lists the server's ID; Joined fired once for this connection.
                var mine = SessionEvents();
                ctx.AssertEqual(Count(Peers.Ready, server), 1, $"the client's Peers.Ready lists the server's peer ID {server}");
                ctx.AssertEqual(mine.Count(e => e.Join), 1, "the client's Peers.Joined fired once for this connection");
                ctx.AssertEqual(mine.Count(e => e.Join && e.Peer == server), 1, "for the server's peer ID");
                ctx.AssertEqual(mine.Count(e => !e.Join), 0, "and no Left");

                // Neither log has an 'announced protocol' line.
                var clientLog = LogFile.ReadLines();
                ctx.Assert(clientLog != null, $"the client's {LogFile.RelativePath} is readable");
                if (clientLog != null) ctx.AssertEqual(clientLog.Count(l => l.Contains("announced protocol")), 0, "the client's log has no 'announced protocol' line");
                ServerReply serverLog = null;
                yield return Ask(ctx, r => serverLog = r, "logfile", "announced protocol");
                if (serverLog != null) ctx.AssertEqual(serverLog.Long("n"), 0L, "the server's log has no 'announced protocol' line");

                // Identity on the server, compared with what the client itself holds.
                string steam = LocalSteamId(out string problem);
                ServerReply who = null;
                var player = Player.m_localPlayer;
                long playerId = player != null ? player.GetPlayerID() : 0;
                ObjectKey key = player != null ? Peers.KeyOf(player) : default;
                // The client reports its character by RPC (ZNet.SetCharacterID, ZNet.cs:2099-2105) and writes its player ID on that
                // character (Player.SetPlayerID, Player.cs:745-751); no client sends RPC_PlayerID. The server reads the ID once the
                // character reaches it in world sync: wait for the latest.
                end = Time.realtimeSinceStartup + 10f;
                while (true)
                {
                    yield return Ask(ctx, r => who = r, "identify", Observe.Text(me));
                    if (who == null) yield break;
                    bool current = who.Has("player") && who.Values["player"] == Observe.Text(playerId) && who.Has("charId")
                                   && who.Values["charUser"] == Observe.Text(key.User) && who.Values["charId"] == Observe.Text((long)key.Id);
                    if (current || Time.realtimeSinceStartup > end) break;
                    yield return ctx.WaitRealtime(0.5f);
                }
                if (who.Text("onlineBackend") != "Steamworks") ctx.Fail($"the test server is not a Steam server (ZNet.m_onlineBackend {who.Text("onlineBackend")}); the identity clauses need one");
                else if (steam == null) ctx.Fail(problem);
                else
                {
                    ctx.AssertEqual(who.Bool("found"), (bool?)true, $"the server's Peers.TryIdentify({me})");
                    ctx.AssertEqual(who.Text("backend"), nameof(PeerBackend.Steam), "who.Backend");
                    ctx.AssertEqual(who.Text("platform"), steam, "who.PlatformUser is the client's Steam ID");
                    ctx.AssertEqual(who.Text("reported"), steam, "who.ReportedPlatformUser is the client's Steam ID");
                    ctx.AssertEqual(who.Long("player"), (long?)playerId, "who.ReportedPlayerId is the client's Player.m_localPlayer.GetPlayerID()");
                    ctx.AssertEqual(who.Long("charUser"), (long?)key.User, "who.ReportedCharacter is the client's Peers.KeyOf(Player.m_localPlayer) (user)");
                    ctx.AssertEqual(who.Long("charId"), (long?)key.Id, "who.ReportedCharacter is the client's Peers.KeyOf(Player.m_localPlayer) (id)");
                    // The character's creator is the connection's own peer ID (both are the client's session ID).
                    ctx.Log($"creator check: server peer ID {who.Text("peer")}, character creator {who.Text("charUser")}");
                    ctx.AssertEqual(who.Long("charUser"), who.Long("peer"), "the character's creator is the server's peer ID for this connection");
                    ctx.Assert(key.IsValid && playerId != 0, "the client's own player ID and key are set");
                }
                ctx.AssertEqual(who.Long("handle"), (long?)handle, "identify used the handle from the server's Joined");
                ctx.AssertEqual(who.Bool("hfound"), (bool?)true, "the server's Peers.TryIdentify(handle from Joined)");
                ctx.AssertEqual(who.Bool("hsame"), (bool?)true, "returns the same identity");

                // On the client, TryIdentify and IsAdmin return false.
                var clientJoin = mine.FirstOrDefault(e => e.Join && e.Peer == server);
                ctx.Assert(!Peers.TryIdentify(server, out _), "the client's Peers.TryIdentify(server) is false");
                ctx.Assert(!Peers.TryIdentify(me, out _), "the client's Peers.TryIdentify(itself) is false");
                ctx.Assert(!Peers.IsAdmin(server), "the client's Peers.IsAdmin(server) is false");
                ctx.Assert(!Peers.IsAdmin(me), "the client's Peers.IsAdmin(itself) is false");
                if (clientJoin != null)
                {
                    ctx.Assert(!Peers.TryIdentify(s_handles[clientJoin.Handle], out _), "the client's Peers.TryIdentify(handle) is false");
                    ctx.Assert(!Peers.IsAdmin(s_handles[clientJoin.Handle]), "the client's Peers.IsAdmin(handle) is false");
                }
                CheckLocalLines(ctx, lines);
            }
        }

        // ---------------------------------------------------------------- 3. server.channel.loopback

        private static IEnumerator Loopback(TestContext ctx)
        {
            if (!ClientIds(ctx, out long me, out long server)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var held = new List<string>();
                var lines = VolundLines(scope);
                yield return StartServerLines(ctx, held);
                long? opened = null;
                yield return OpenServer(ctx, "record", held, s => opened = s);
                if (opened == null) yield break;
                var ep = OpenClient(scope);
                yield return Waits.Until(ctx, () => Peers.Ready.Contains(server), 15f, "the client's Peers.Ready lists the server");
                ServerReply state = null;
                yield return ServerState(ctx, r => state = r);
                if (state == null || ctx.Failed) yield break;
                var events = Events(state.Text("events"));
                int joined = events.Where(e => e.Join && e.Peer == me).Select(e => e.Handle).DefaultIfEmpty(-1).Last();
                ctx.Assert(joined >= 0, "the server saw Joined for this client");
                ctx.Log($"channel key {KeyBytes} bytes (under 100)");

                // Self-relay of 0, 1 and 2048 bytes: Sent, back through the server, not from the server.
                long local = Peers.Local;
                foreach (int length in new[] { 0, 1, 2048 })
                {
                    var bytes = Payload(10 + length, length);
                    long mark = s_seq;
                    ctx.AssertEqual(ep.Channel.ToPeer(local, bytes), SendResult.Sent, $"the client's ToPeer(Peers.Local) of {length} bytes");
                    yield return Waits.Until(ctx, () => ep.Since(mark).Count > 0, 5f, $"the {length}-byte self-relay comes back");
                    var back = ep.Since(mark);
                    if (back.Count == 0) continue;
                    var g = back[0];
                    ctx.AssertEqual(back.Count, 1, $"one {length}-byte message comes back");
                    ctx.AssertEqual(g.Sender, local, $"{length} bytes: Sender == Peers.Local");
                    ctx.AssertEqual(g.HandlePeer, local, $"{length} bytes: Connection.Peer == Peers.Local");
                    ctx.Assert(!g.FromServer, $"{length} bytes: FromServer is false");
                    ctx.Assert(g.Payload != null && g.Payload.SequenceEqual(bytes), $"{length} bytes: payload equal byte for byte");
                }

                // ToServer: the server sees this client's ID, the handle from its Joined, not from the server.
                ctx.AssertEqual(ep.Channel.ToServer(Payload(20, 32)), SendResult.Sent, "the client's ToServer");
                ServerReply got = null;
                float end = Time.realtimeSinceStartup + 5f;
                while (true)
                {
                    yield return Ask(ctx, r => got = r, "got", Observe.Text(opened.Value));
                    if (got == null) yield break;
                    if (Records(got).Any(x => x.Tag == 20) || Time.realtimeSinceStartup > end) break;
                    yield return ctx.WaitRealtime(0.25f);
                }
                var atServer = Records(got).Where(x => x.Tag == 20).ToList();
                ctx.AssertEqual(atServer.Count, 1, "the server receives the client's message once");
                if (atServer.Count == 1)
                {
                    ctx.AssertEqual(atServer[0].Sender, me, "at the server, Sender is the client's ID");
                    ctx.AssertEqual(atServer[0].Handle, joined, "at the server, Connection is the handle from the server's Joined");
                    ctx.Assert(!atServer[0].FromServer, "at the server, FromServer is false");
                }

                // The server's ToPeer(client): Sent; the client sees the server's ID and FromServer.
                long before = s_seq;
                ServerReply sent = null;
                yield return Ask(ctx, r => sent = r, "send", Observe.Text(me), "32", "21");
                if (sent != null) ctx.AssertEqual(sent.Text("result"), nameof(SendResult.Sent), $"the server's ToPeer(client) (queue {sent.Text("queue")})");
                yield return Waits.Until(ctx, () => ep.Since(before).Any(g => g.Tag == 21), 5f, "the server's message reaches the client");
                var fromServer = ep.Since(before).FirstOrDefault(g => g.Tag == 21);
                if (fromServer != null)
                {
                    ctx.AssertEqual(fromServer.Sender, server, "at the client, Sender is the server's peer ID");
                    ctx.Assert(fromServer.FromServer, "at the client, FromServer is true");
                }

                // ToAll: Sent with one entry on the server; Unavailable on the client.
                ServerReply all = null;
                yield return Ask(ctx, r => all = r, "toall", "32", "22");
                if (all != null)
                {
                    ctx.AssertEqual(all.Text("result"), nameof(SendResult.Sent), "the server's ToAll");
                    ctx.AssertEqual(all.Text("dest"), $"{me}={SendResult.Sent}", "ToAll's destinations: the client's ID mapped to Sent, and nothing else");
                }
                ctx.AssertEqual(ep.Channel.ToAll(Payload(23, 8), out _), SendResult.Unavailable, "the client's ToAll");

                // A frame larger than 8,128 bytes cannot pass the server. 8,100 bytes make a relay frame of 8,137 and a direct
                // frame of 8,129. The gate row says the client's self-relay returns Sent, never arrives and adds one to
                // peerRelayDrops; the library refuses it on the client instead (PeerProtocol.Send: a relay frame over the queue
                // limit returns TooLarge) and the guide says so (volund-guide.md, "What Sent means on a relay"). This asserts the
                // library's documented answer; the contradiction is reported.
                const int Oversize = 8100;
                long[] c0 = null, c1 = null;
                yield return Settled(ctx, onServer: true, c => c0 = c);
                if (c0 == null) yield break;
                before = s_seq;
                ctx.AssertEqual(ep.Channel.ToPeer(local, Payload(24, Oversize)), SendResult.TooLarge,
                    $"the client's self-relay of a {Frame(Oversize, true)}-byte frame (gate row: Sent; library and guide: TooLarge)");
                yield return Waits.Never(ctx, () => ep.Since(before).Any(g => g.Length == Oversize), 3f, "the oversized self-relay never arrives");
                yield return Ask(ctx, r => sent = r, "send", Observe.Text(me), Observe.Text(Oversize), "25");
                if (sent != null) ctx.AssertEqual(sent.Text("result"), nameof(SendResult.RateLimited), $"the server's direct ToPeer of a {Frame(Oversize, false)}-byte frame");
                yield return Settled(ctx, onServer: true, c => c1 = c);
                if (c1 == null) yield break;
                ctx.AssertEqual(c1[1] - c0[1], 0L, "peerRelayDrops: the refused self-relay never reached the server (gate row: +1)");

                // 250 one-byte frames to the server in one frame: at most 200 in any trailing second; the rest counted.
                var burst = new SendResult[250];
                for (int i = 0; i < burst.Length; i++) burst[i] = ep.Channel.ToServer(Payload(300 + i, 1));
                ctx.AssertEqual(burst.Count(x => x == SendResult.Sent), 250, "the client's 250 ToServer calls return Sent");
                long mark250 = got?.Long("seq") ?? opened.Value;
                ServerReply quiet = null;
                yield return ServerQuiet(ctx, mark250, 2f, 15f, r => quiet = r);
                if (quiet == null) yield break;
                long delivered = quiet.Long("n") ?? -1;
                ctx.Assert(delivered > 0, $"the server's handler received some of the 250 ({delivered})");
                ctx.Assert((quiet.Long("max") ?? 999) <= 200, $"at most 200 in any trailing second ({quiet.Text("max")})");
                long[] c2 = null;
                yield return Settled(ctx, onServer: true, c => c2 = c);
                if (c2 == null) yield break;
                ctx.AssertEqual(c2[0] - c1[0], 250 - delivered, $"peerRateDrops rises by the number not delivered (250 - {delivered})");

                // Ten 8,000-byte payloads in one frame: 65,536 bytes a second admit eight (8 x 8,029 = 64,232).
                long mark10 = quiet.Long("seq") ?? mark250;
                var big = Enumerable.Range(0, 10).Select(i => ep.Channel.ToServer(Payload(600 + i, 8000))).ToList();
                ctx.AssertEqual(big.Count(x => x == SendResult.Sent), 10, "the client's ten 8,000-byte ToServer calls return Sent");
                yield return ServerQuiet(ctx, mark10, 2f, 15f, r => quiet = r);
                if (quiet == null) yield break;
                ctx.AssertEqual(quiet.Long("n"), 8L, "eight of the ten 8,000-byte payloads arrive");
                long[] c3 = null;
                yield return Settled(ctx, onServer: true, c => c3 = c);
                if (c3 == null) yield break;
                ctx.AssertEqual(c3[0] - c2[0], 2L, "peerRateDrops rises by two");

                // Later than two seconds after: 150 one-byte self-relays; at most 100 come back in any trailing second.
                before = s_seq;
                var relays = Enumerable.Range(0, 150).Select(i => ep.Channel.ToPeer(local, Payload(700 + i, 1))).ToList();
                ctx.AssertEqual(relays.Count(x => x == SendResult.Sent), 150, "the client's 150 self-relays return Sent");
                yield return ClientQuiet(ctx, ep, 2f, 15f);
                var back150 = ep.Since(before);
                ctx.Assert(back150.Count > 0, $"some self-relays come back ({back150.Count})");
                int most = MaxInWindow(back150.Select(g => (double)g.At), 1.0);
                ctx.Assert(most <= 100, $"at most 100 come back in any trailing second ({most})");
                long[] c4 = null;
                yield return Settled(ctx, onServer: true, c => c4 = c);
                if (c4 != null) ctx.AssertEqual(c4[1] - c3[1], 150L - back150.Count, $"peerRelayDrops rises by the rest (150 - {back150.Count})");

                CheckLocalLines(ctx, lines);
                yield return CheckServerLines(ctx);
                yield return ReleaseAll(ctx, held);
            }
        }

        // ---------------------------------------------------------------- 4. server.channel.admin

        private static IEnumerator Admin(TestContext ctx)
        {
            if (!ClientIds(ctx, out long me, out long server)) yield break;
            string steam = LocalSteamId(out string problem);
            if (steam == null) { ctx.Fail(problem); yield break; }
            using (var scope = Scope.Open(ctx))
            {
                var held = new List<string>();
                var lines = VolundLines(scope);
                yield return StartServerLines(ctx, held);
                yield return Waits.Until(ctx, () => Peers.Ready.Contains(server), 15f, "the client's Peers.Ready lists the server");
                if (ctx.Failed) yield break;

                foreach (bool listed in new[] { true, false })
                {
                    string what = listed ? "listed" : "not listed";
                    ServerReply set = null, state = null;
                    yield return Ask(ctx, r => set = r, "admin-set", listed ? "true" : "false", steam);
                    if (set == null) yield break;
                    if (set.Has("id")) held.Add(set.Values["id"]);
                    yield return Ask(ctx, r => state = r, "admin", Observe.Text(me));
                    if (state == null) yield break;
                    ctx.AssertEqual(state.Bool("game"), (bool?)listed, $"the game's own check while {what} (the fixture took effect)");
                    ctx.AssertEqual(state.Bool("volund"), state.Bool("game"), $"the server's Peers.IsAdmin equals ZNet.IsAdmin(ReportedPlatformUser) while {what}");
                    ctx.AssertEqual(state.Bool("guard"), (bool?)true, $"admin-list-guard usable on the server while {what}");
                    yield return ExpectAdmin(ctx, listed, what);
                }

                // Not listed: a client-sent AdminList that lists the client changes nothing on the server.
                ServerReply snapshot = null;
                yield return Ask(ctx, r => snapshot = r, "admin", Observe.Text(me));
                if (snapshot == null) yield break;
                var rpc = ZNet.instance?.GetServerRPC();
                if (rpc == null) { ctx.Fail("no server RPC (ZNet.GetServerRPC)"); yield break; }
                // The game's AdminList receiver is registered on the server's connection too (ZNet.RPC_PeerInfo, ZNet.cs:1128;
                // server 1079) and replaces the list it reads (RPC_AdminList, server ZNet.cs:2561-2570).
                var list = new ZPackage();
                list.Write(1);
                list.Write(steam);
                rpc.Invoke("AdminList", list);
                yield return ctx.WaitRealtime(2f);
                ServerReply after = null;
                yield return Ask(ctx, r => after = r, "admin", Observe.Text(me));
                if (after != null)
                {
                    ctx.AssertEqual(after.Bool("volund"), (bool?)false, "after the client's AdminList, the server's Peers.IsAdmin");
                    ctx.AssertEqual(after.Bool("game"), (bool?)false, "after the client's AdminList, the game's own check");
                    ctx.AssertEqual(after.Text("list"), snapshot.Text("list"), "the server's admin list is unchanged");
                    ctx.AssertEqual(after.Bool("guard"), (bool?)true, "admin-list-guard usable on the server after the AdminList");
                }
                yield return ExpectAdmin(ctx, false, "after the client's AdminList");

                CheckLocalLines(ctx, lines);
                yield return CheckServerLines(ctx);
                yield return ReleaseAll(ctx, held);
            }
        }

        // ---------------------------------------------------------------- 5. server.channel.vanilla-peer (two halves)

        // Half 1: a client without Volund on the Volund server. It cannot be this client (the scenario plugin depends on
        // Volund), so it is another client of the same server; the server's side of the half is checked for each such peer.
        private static IEnumerator VanillaPeer(TestContext ctx)
        {
            ctx.Skip("needs a client without the library (not run for 0.7.1)");
            yield break;
        }

        // The half's checks, kept for a run with that second client; not registered.
        private static IEnumerator VanillaPeerChecks(TestContext ctx)
        {
            if (!ClientIds(ctx, out long me, out long server)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var held = new List<string>();
                OpenClient(scope);
                yield return StartServerLines(ctx, held);
                long? opened = null;
                yield return OpenServer(ctx, "record", held, s => opened = s);
                if (opened == null) yield break;
                ServerReply state = null;
                yield return ServerState(ctx, r => state = r);
                if (state == null) yield break;
                var others = Ids(state.Text("gamePeers")).Where(p => p != me && !Ids(state.Text("ready")).Contains(p)).ToList();
                if (others.Count == 0)
                    ctx.Fail("half 1 (a client without Volund): no such client is connected. This plugin needs Volund, so that client is a second machine; the harness has one test account");
                foreach (long other in others) yield return VanillaClient(ctx, other);
                yield return ReleaseAll(ctx, held);
            }
        }

        // Half 2, not run in 0.7.1: this client on a test-only build whose Volund announces another protocol version.
        private static IEnumerator ProtocolMismatch(TestContext ctx)
        {
            ctx.Skip("needs a second protocol build (not run for 0.7.1)");
            yield break;
        }

        // The half's checks, kept for a run on that build; not registered.
        private static IEnumerator ProtocolMismatchChecks(TestContext ctx)
        {
            if (!ClientIds(ctx, out long me, out long server)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var held = new List<string>();
                var ep = OpenClient(scope);
                yield return StartServerLines(ctx, held);
                long? opened = null;
                yield return OpenServer(ctx, "record", held, s => opened = s);
                if (opened == null) yield break;
                if (Peers.Ready.Contains(server))
                {
                    ctx.Fail("half 2 (another protocol version): this client's Volund announced the server's version; run it on the test-only build that announces another");
                }
                else yield return OtherProtocol(ctx, ep, me, server);
                yield return ReleaseAll(ctx, held);
            }
        }

        private static readonly Regex Announced = new Regex(@"peer-channel: Peer (-?\d+) announced protocol (-?\d+), expected (-?\d+)\.", RegexOptions.CultureInvariant);

        private static IEnumerator OtherProtocol(TestContext ctx, Endpoint ep, long me, long server)
        {
            var peerAtStart = ZNet.instance.GetServerPeer();
            // BepInEx flushes the log every two seconds: wait for the line.
            List<string> mine = null;
            yield return Waits.Until(ctx, () => (mine = LogFile.ReadLines()?.Where(l => l.Contains("announced protocol")).ToList())?.Count > 0, 10f,
                "this client's log has an 'announced protocol' line");
            if (mine == null || mine.Count == 0) yield break;
            ctx.AssertEqual(mine.Count, 1, $"this client logs one 'announced protocol' line ({string.Join(" | ", mine)})");
            var m = Announced.Match(mine[0]);
            ctx.Assert(m.Success && L(m.Groups[1].Value) == server, $"it names the server {server} ({mine[0]})");
            if (!m.Success) yield break;
            string ours = m.Groups[3].Value;
            ServerReply n = null;
            string expectedLine = $"peer-channel: Peer {me} announced protocol {ours}, expected 2.";
            yield return Ask(ctx, r => n = r, "logfile", expectedLine);
            if (n != null) ctx.AssertEqual(n.Long("n"), 1L, $"the server logs exactly one '{expectedLine}'");

            // The connection stays open; sends return NoPeerSupport; Joined fires on neither side.
            yield return ctx.WaitRealtime(10f);
            ctx.Assert(ReferenceEquals(ZNet.instance?.GetServerPeer(), peerAtStart) && peerAtStart != null && peerAtStart.IsReady(),
                "the client's connection to the server stays open (the same ready server peer)");
            ServerReply state = null;
            yield return ServerState(ctx, r => state = r);
            if (state == null) yield break;
            ctx.Assert(Ids(state.Text("gamePeers")).Contains(me), "the server still has this client as a ready connection");
            ctx.AssertEqual(ep.Channel.ToServer(Payload(1, 8)), SendResult.NoPeerSupport, "the client's ToServer");
            ctx.AssertEqual(ep.Channel.ToPeer(server, Payload(2, 8)), SendResult.NoPeerSupport, "the client's ToPeer(server)");
            ServerReply sent = null;
            yield return Ask(ctx, r => sent = r, "send", Observe.Text(me), "8", "3");
            if (sent != null) ctx.AssertEqual(sent.Text("result"), nameof(SendResult.NoPeerSupport), "the server's ToPeer(client)");
            // The row's "ToServer on both sides": the server's ToServer addresses the server itself (a host loopback), so only
            // the client's is checked; reported.
            ctx.AssertEqual(SessionEvents().Count(e => e.Join), 0, "the client's Peers.Joined never fired");
            ctx.AssertEqual(Events(state.Text("events")).Count(e => e.Join && e.Peer == me), 0, "the server's Peers.Joined never fired for this client");
        }

        private static IEnumerator VanillaClient(TestContext ctx, long other)
        {
            float end = Time.realtimeSinceStartup + 20f;
            ServerReply state = null;
            while (Time.realtimeSinceStartup < end)
            {
                yield return ServerState(ctx, r => state = r);
                if (state == null) yield break;
                if (!Ids(state.Text("gamePeers")).Contains(other)) { ctx.Fail($"the server dropped the client without Volund ({other})"); yield break; }
                if (Ids(state.Text("ready")).Contains(other)) { ctx.Fail($"the server's Peers.Ready lists the client without Volund ({other})"); yield break; }
                yield return ctx.WaitRealtime(1f);
            }
            ctx.Assert(true, $"the client without Volund ({other}) stayed connected for 20 s and never in Peers.Ready");
            ctx.AssertEqual(Events(state.Text("events")).Count(e => e.Join && e.Peer == other), 0, "the server's Joined never fired for it");
            ServerReply sent = null, all = null, log = null, lines = null;
            yield return Ask(ctx, r => sent = r, "send", Observe.Text(other), "8", "4");
            if (sent != null) ctx.AssertEqual(sent.Text("result"), nameof(SendResult.NoPeerSupport), "the server's ToPeer(client without Volund)");
            yield return Ask(ctx, r => all = r, "toall", "8", "5");
            if (all != null) ctx.Assert(!all.Text("dest").Split(';').Any(d => d.StartsWith(other + "=", StringComparison.Ordinal)), $"ToAll has no entry for it ({all.Text("dest")})");
            yield return Ask(ctx, r => log = r, "logfile", $"Peer {other} ");
            if (log != null) ctx.AssertEqual(log.Long("n"), 0L, "the server's log has no peer-channel: line about it");
            yield return Ask(ctx, r => lines = r, "lines", "peer-channel:");
            if (lines != null)
            {
                // Twenty seconds at any frame rate: a line logged every frame repeats far more than once a second.
                ctx.Assert((lines.Long("repeats") ?? 0) <= 20, $"no Volund line repeats per frame on the server (most repeated: {lines.Text("repeats")} x '{lines.Text("repeatText")}')");
                ctx.AssertEqual(lines.Long("faults"), 0L, "no fault line on the server");
            }
        }

        // ---------------------------------------------------------------- 6. server.channel.relog

        private static IEnumerator Relog(TestContext ctx)
        {
            if (!ClientIds(ctx, out long oldId, out long server)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var held = new List<string>();
                var lines = VolundLines(scope);
                yield return StartServerLines(ctx, held);
                long? opened = null;
                yield return OpenServer(ctx, "record", held, s => opened = s);
                if (opened == null) yield break;
                var ep = OpenClient(scope);
                yield return Waits.Until(ctx, () => Peers.Ready.Contains(server), 15f, "the client's Peers.Ready lists the server");
                ServerReply state = null;
                yield return ServerState(ctx, r => state = r);
                if (state == null || ctx.Failed) yield break;
                var oldJoin = Events(state.Text("events")).LastOrDefault(e => e.Join && e.Peer == oldId);
                if (oldJoin.Seq == 0) { ctx.Fail("the server saw no Joined for this client"); yield break; }
                int kept = oldJoin.Handle;

                // Fifty messages, then out to the menu in the same frame (Rejoin logs out in its first step, harness
                // AutoLoader.cs:98-105, stepped in this frame), and back.
                for (int i = 0; i < 50; i++) ep.Channel.ToServer(Payload(100 + i, 16));
                string error = null;
                Run.ExpectDisconnect();
                yield return AutoLoader.Rejoin(e => error = e);
                if (error != null) { ctx.Fail("rejoin: " + error); yield break; }
                long newId = ZNet.GetUID();
                server = ZNet.instance?.GetServerPeer()?.m_uid ?? 0;
                ctx.Log($"rejoined as {newId} (was {oldId})");
                yield return Waits.Until(ctx, () => server != 0 && Peers.Ready.Contains(server), 20f, "after the rejoin, the client's Peers.Ready lists the server");

                List<Ev> events = null;
                Ev left = default, newJoin = default;
                float end = Time.realtimeSinceStartup + 20f;
                while (true)
                {
                    yield return ServerState(ctx, r => state = r);
                    if (state == null) yield break;
                    events = Events(state.Text("events")).Where(e => e.Seq > oldJoin.Seq).ToList();
                    left = events.FirstOrDefault(e => !e.Join && e.Peer == oldId);
                    newJoin = events.FirstOrDefault(e => e.Join && e.Peer == newId && e.Seq > left.Seq && left.Seq != 0);
                    if (newJoin.Seq != 0 || Time.realtimeSinceStartup > end) break;
                    yield return ctx.WaitRealtime(0.5f);
                }
                var lefts = events.Where(e => !e.Join && e.Peer == oldId).ToList();
                ctx.AssertEqual(lefts.Count, 1, $"the server's Left fired once for the old connection ({state.Text("events")})");
                if (lefts.Count > 0) ctx.AssertEqual(lefts[0].Handle, kept, "with a handle equal to the kept one");
                var joins = events.Where(e => e.Join && e.Peer == newId && e.Seq > left.Seq).ToList();
                ctx.AssertEqual(joins.Count, 1, "then the server's Joined fired once for the new connection");
                ctx.AssertEqual(events.Count(e => e.Join && e.Peer == newId && e.Seq < left.Seq), 0, "and not before the Left");
                if (joins.Count == 0 || lefts.Count == 0) yield break;
                int fresh = joins[0].Handle;
                ctx.Assert(fresh != kept, $"the new handle ({fresh}) is not equal to the kept one ({kept})");

                ServerReply oldSend = null, oldWho = null, newSend = null;
                yield return Ask(ctx, r => oldSend = r, "send", "h" + kept, "16", "200");
                if (oldSend != null) ctx.AssertEqual(oldSend.Text("result"), nameof(SendResult.NotConnected), "the server's ToPeer(old handle)");
                yield return Ask(ctx, r => oldWho = r, "identify-handle", Observe.Text(kept));
                if (oldWho != null) ctx.AssertEqual(oldWho.Bool("found"), (bool?)false, "the server's Peers.TryIdentify(old handle)");
                yield return Ask(ctx, r => newSend = r, "send", "h" + fresh, "16", "201");
                if (newSend != null) ctx.AssertEqual(newSend.Text("result"), nameof(SendResult.Sent), "the server's ToPeer(new handle)");

                // Messages after the rejoin carry the new handle; none with the old handle after Left.
                for (int i = 0; i < 5; i++) ep.Channel.ToServer(Payload(400 + i, 16));
                ServerReply got = null;
                end = Time.realtimeSinceStartup + 10f;
                while (true)
                {
                    yield return Ask(ctx, r => got = r, "got", Observe.Text(opened.Value));
                    if (got == null) yield break;
                    if (Records(got).Count(x => x.Tag >= 400 && x.Tag < 405) == 5 || Time.realtimeSinceStartup > end) break;
                    yield return ctx.WaitRealtime(0.25f);
                }
                var records = Records(got);
                ctx.Log($"before the Left the server received {records.Count(x => x.Handle == kept && x.Seq < left.Seq)} of the 50");
                ctx.AssertEqual(records.Count(x => x.Tag >= 400 && x.Tag < 405), 5, "the five messages sent after the rejoin arrive");
                ctx.AssertEqual(records.Count(x => x.Handle == kept && x.Seq > left.Seq), 0, "after Left, no message carries the old handle");
                var afterJoin = records.Where(x => x.Seq > joins[0].Seq).ToList();
                ctx.Assert(afterJoin.All(x => x.Handle == fresh && x.Sender == newId),
                    $"every message after the rejoin carries the new handle ({string.Join(",", afterJoin.Select(x => x.Handle).Distinct())})");

                if (newId == oldId)
                {
                    long mark = s_seq;
                    ServerReply numeric = null;
                    yield return Ask(ctx, r => numeric = r, "send", Observe.Text(newId), "16", "202");
                    if (numeric != null) ctx.AssertEqual(numeric.Text("result"), nameof(SendResult.Sent), "the numeric ToPeer(clientId) after a same-ID rejoin");
                    yield return Waits.Until(ctx, () => ep.Since(mark).Any(g => g.Tag == 202), 5f, "it reaches the new connection");
                }
                else
                    // The game draws a new session ID for each join (ZDOMan.m_sessionID, ZDOMan.cs:77), so a rejoin through the
                    // menu keeps the clause's condition false; the gate allows a fixture that reports a chosen ID, not written.
                    ctx.Log("the client rejoined under a new peer ID: the same-ID clause does not apply to this run");

                CheckLocalLines(ctx, lines);
                yield return CheckServerLines(ctx);
                yield return ReleaseAll(ctx, held);
            }
        }

        // ---------------------------------------------------------------- 7. server.channel.queue-yield (explicit)

        private static IEnumerator QueueYield(TestContext ctx)
        {
            if (!ClientIds(ctx, out long me, out long server)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var held = new List<string>();
                yield return StartServerLines(ctx, held);
                long? opened = null;
                yield return OpenServer(ctx, "record", held, s => opened = s);
                if (opened == null) yield break;
                var ep = OpenClient(scope);
                ep.KeepPayloads = false;
                yield return Waits.Until(ctx, () => Peers.Ready.Contains(server), 15f, "the client's Peers.Ready lists the server");
                if (ctx.Failed) yield break;

                // 4,096-byte ToPeer every frame for 30 s, the queue read before each call.
                ServerReply flood = null;
                yield return Ask(ctx, r => flood = r, "flood", Observe.Text(me), "30", "4096");
                if (flood == null) yield break;
                held.Add(flood.Text("id"));
                ServerReply result = null;
                float end = Time.realtimeSinceStartup + 60f;
                while (true)
                {
                    yield return ctx.WaitRealtime(1f);
                    yield return Ask(ctx, r => result = r, "flood-result");
                    if (result == null) yield break;
                    if (result.Bool("done") == true || Time.realtimeSinceStartup > end) break;
                }
                ctx.Log("flood: " + result);
                ctx.AssertEqual(result.Bool("done"), (bool?)true, "the flood ran its 30 s");
                ctx.Assert((result.Long("calls") ?? 0) > 0, "the server called ToPeer");
                ctx.AssertEqual(result.Long("other"), 0L, $"every call returned Sent or RateLimited ({result.Text("others")})");
                ctx.AssertEqual(result.Long("badSent"), 0L, "each Sent call was made while the queue plus the frame was at most 8,128 bytes");
                ctx.AssertEqual(result.Long("badLimited"), 0L, "each call that would pass 8,128 bytes returned RateLimited");
                ctx.Log($"world-sync bytes per second to this client: {result.Text("syncBefore")} without the flood, {result.Text("syncDuring")} with it");
                ctx.Fail("not checked: world sync keeps sending in every round during the flood and a creature moving near the client keeps " +
                         "updating on it. Needs a second machine moving a creature: with one client, every creature near it is that client's " +
                         "(ZDOMan.ReleaseNearbyZDOS, ZDOMan.cs:974-976), so the server sends it no world sync to compete with");
                ctx.Fail("not checked: running into a dense area (RateLimited while world sync fills the queue, Sent once it drains, self-relays " +
                         "dropped and counted). Needs a dense area the harness can take the client to");
                yield return ReleaseAll(ctx, held);

                // A server handler that throws on every message while the client sends 20 a second for 10 s.
                yield return StartServerLines(ctx, held);
                yield return OpenServer(ctx, "throw", held, s => opened = s);
                if (opened == null) yield break;
                long[] c0 = null, c1 = null;
                yield return Settled(ctx, onServer: true, c => c0 = c);
                if (c0 == null) yield break;
                float start = Time.realtimeSinceStartup;
                int sent = 0, notSent = 0;
                while (sent < 200)
                {
                    int due = Math.Min(200, (int)((Time.realtimeSinceStartup - start) * 20f) + 1);
                    for (; sent < due; sent++)
                        if (ep.Channel.ToServer(Payload(5000 + sent, 8)) != SendResult.Sent) notSent++;
                    yield return null;
                }
                ctx.AssertEqual(notSent, 0, "the client's 200 sends return Sent");
                ServerReply quiet = null;
                yield return ServerQuiet(ctx, opened.Value, 2f, 15f, r => quiet = r);
                if (quiet == null) yield break;
                ctx.AssertEqual(quiet.Long("n"), 200L, "the server's handler was called for all 200");
                yield return Settled(ctx, onServer: true, c => c1 = c);
                ServerReply warned = null;
                yield return Ask(ctx, r => warned = r, "lines", ThrowMarker);
                if (warned == null || c1 == null) yield break;
                long logged = warned.Long("n") ?? -1;
                var times = (warned.Text("times") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => double.Parse(t, CultureInfo.InvariantCulture)).ToList();
                ctx.Assert(logged >= 1 && logged <= 11, $"the server logs at most 11 handler warnings for the channel ({logged})");
                // Volund's warning clock and this capture's are both wall clocks: 20 ms of slack for when each is read.
                ctx.Assert(MaxInWindow(times, 0.98) <= 1, $"at most one per second ({warned.Text("times")})");
                ctx.AssertEqual(c1[2] - c0[2], 200L - logged, $"peerWarningsSuppressed rises by 200 minus the warnings logged ({logged})");
                yield return ReleaseAll(ctx, held);
            }
        }

        // ---------------------------------------------------------------- server.channel.join-queue

        /// <summary>
        /// The test tool's read-only server query <c>send_queue THRESHOLD PEER</c>: that peer's send queue
        /// (<c>GetSendQueueSize</c>), sampled once per server frame since the server first saw it, summarized against
        /// THRESHOLD bytes (a sample at or over it counts as over). Fails the row on a refused or incomplete reply.
        /// </summary>
        private static IEnumerator SendQueue(TestContext ctx, long peer, int threshold, Action<ServerLink.Reply> done)
        {
            ServerLink.Reply reply = null;
            yield return ServerLink.Query("send_queue", new[] { Observe.Text(threshold), Observe.Text(peer) }, r => reply = r);
            if (reply == null || !reply.Ok) { ctx.Fail($"send_queue {threshold} failed: " + (reply?.Error ?? "no reply")); yield break; }
            foreach (string field in new[] { "joinedAt", "samples", "complete", "max", "over", "runs", "underBetween", "longestOverSeconds" })
                if (reply.Get(field) == null) { ctx.Fail($"send_queue {threshold} gave no {field}"); yield break; }
            done(reply);
        }

        private static double Seconds(ServerLink.Reply r, string field) => r.GetDouble(field);

        /// <summary>
        /// The client rejoins, so world sync fills its queue on the server. From its spawn the client asks the server for a
        /// direct 64-byte frame every 0.1 s until one returns <c>Sent</c>. After 45 s it reads the server's per-frame trace of
        /// that client's send queue: when the join sync held it above 8,192 bytes, and how often and for how long it was at
        /// or over 8,128 bytes (runs, samples under between the first and last over); then the server's two queue counters.
        /// Measures, asserts only that the data came: the kit's model predicts dips between the sync's checks.
        /// </summary>
        private static IEnumerator JoinQueue(TestContext ctx)
        {
            if (!ClientIds(ctx, out long oldId, out long server)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                var held = new List<string>();
                long? opened = null;
                yield return OpenServer(ctx, "record", held, s => opened = s);
                if (opened == null) yield break;
                var ep = OpenClient(scope);
                ServerReply before = null;
                yield return Ask(ctx, r => before = r, "queue-counters");
                if (before == null) yield break;

                string error = null;
                Run.ExpectDisconnect();
                yield return AutoLoader.Rejoin(e => error = e);
                if (error != null) { ctx.Fail("rejoin: " + error); yield break; }
                // The harness's rejoin returns once the player has spawned (harness AutoLoader.cs:119).
                float spawned = Time.realtimeSinceStartup;
                long me = ZNet.GetUID();
                ctx.Log($"rejoined as {me} (was {oldId}); spawned");

                // The first direct server-to-client frame the cap lets through after the spawn.
                int attempts = 0, refused = 0;
                float firstSent = float.NaN;
                const int Tag = 7100;
                while (Time.realtimeSinceStartup - spawned < 30f)
                {
                    ServerReply sent = null;
                    yield return Ask(ctx, r => sent = r, "send", Observe.Text(me), "64", Observe.Text(Tag + attempts));
                    if (sent == null) yield break;
                    attempts++;
                    string result = sent.Text("result");
                    if (result == nameof(SendResult.Sent)) { firstSent = Time.realtimeSinceStartup; break; }
                    if (result == nameof(SendResult.RateLimited)) refused++;
                    yield return ctx.WaitRealtime(0.1f);
                }
                yield return Waits.Until(ctx, () => ep.Received.Any(g => g.Tag >= Tag && g.Tag < Tag + attempts), 10f,
                    "the first frame the server sent arrives");
                var arrived = ep.Received.FirstOrDefault(g => g.Tag >= Tag && g.Tag < Tag + attempts);
                ctx.Log(FormattableString.Invariant(
                    $"spawn to first Sent: {firstSent - spawned:0.###} s after {attempts} attempts ({refused} RateLimited); to arrival: {(arrived == null ? float.NaN : arrived.At - spawned):0.###} s"));
                ctx.Assert(!float.IsNaN(firstSent), "a direct server-to-client frame went out within 30 s of the spawn");

                while (Time.realtimeSinceStartup - spawned < 45f) yield return ctx.WaitRealtime(0.5f);
                ServerLink.Reply full = null, line = null;
                yield return SendQueue(ctx, me, 8193, r => full = r);
                if (full == null) yield break;
                yield return SendQueue(ctx, me, QueueLine, r => line = r);
                if (line == null) yield break;
                ctx.Assert(full.Get("complete") == "true", "the server kept every sample of the trace");
                ctx.Assert(full.GetLong("over") > 0, "world sync filled the queue above 8,192 bytes after the join");
                if (!(full.GetLong("over") > 0)) yield break;
                double joined = Seconds(full, "joinedAt");
                ctx.Log(FormattableString.Invariant(
                    $"join sync above 8,192 B from {Seconds(full, "firstOverAt") - joined:0.###} s to {Seconds(full, "lastOverAt") - joined:0.###} s after the server saw the peer, {full.GetLong("over")} of {full.GetLong("samples")} frames; max queue {full.GetLong("max")} B at {Seconds(full, "maxAt") - joined:0.###} s"));
                ctx.Log(FormattableString.Invariant(
                    $"at or over {QueueLine} B: {line.GetLong("over")} frames in {line.GetLong("runs")} runs, {line.GetLong("underBetween")} frames under between the first and last over, longest run {Seconds(line, "longestOverSeconds"):0.###} s ({line.GetLong("longestOverFrames")} frames, open {line.Get("longestOverOpen")})"));

                // The counters are read live (Peers.Counters); wait for the refusals the join causes.
                ServerReply after = null;
                float limit = Time.realtimeSinceStartup + 70f;
                do
                {
                    yield return ctx.WaitRealtime(2f);
                    yield return Ask(ctx, r => after = r, "queue-counters");
                    if (after == null) yield break;
                } while (after.Long("refusals") == before.Long("refusals") && Time.realtimeSinceStartup < limit);
                ctx.Log($"server peerQueueRefusals {before.Long("refusals")} -> {after.Long("refusals")}, peerKeptDrops {before.Long("keptDrops")} -> {after.Long("keptDrops")}, peerKeptSent {before.Long("keptSent")} -> {after.Long("keptSent")}");
                yield return ReleaseAll(ctx, held);
            }
        }

        // ---------------------------------------------------------------- server.peers.identity-changed

        /// <summary>One Peers.IdentityChanged event as the server recorded it; times are the server's real time.</summary>
        private struct IdentityEvent
        {
            internal long Peer;
            internal bool Mine;
            internal double At;
            internal double World;
            internal long Player;
            internal ObjectKey Character;
        }

        private static IEnumerator ReadIdentityEvents(TestContext ctx, Action<List<IdentityEvent>> got)
        {
            ServerReply reply = null;
            yield return Ask(ctx, r => reply = r, "identity-events");
            if (reply == null)
            {
                got(null);
                yield break;
            }
            var events = new List<IdentityEvent>();
            long n = reply.Long("n") ?? 0;
            for (int i = 0; i < n; i++)
            {
                string k = Observe.Text(i);
                events.Add(new IdentityEvent
                {
                    Peer = reply.Long("peer" + k) ?? 0,
                    Mine = reply.Bool("mine" + k) == true,
                    At = reply.Double("t" + k) ?? double.NaN,
                    World = reply.Double("world" + k) ?? double.NaN,
                    Player = reply.Long("player" + k) ?? -1,
                    Character = new ObjectKey(reply.Long("charUser" + k) ?? 0, (uint)(reply.Long("charId" + k) ?? 0)),
                });
            }
            got(ctx.Failed ? null : events);
        }

        /// <summary>
        /// Asks the server for this connection's identity every quarter second until <paramref name="done"/> holds or the time
        /// is up; gives the server's real time of the first reading that held, or null. A reading the server cannot make
        /// fails the row: it is not read as player 0.
        /// </summary>
        private static IEnumerator IdentityUntil(TestContext ctx, Func<long, ObjectKey, bool> done, float seconds, string what,
            Action<double?, string> got)
        {
            float end = Time.realtimeSinceStartup + seconds;
            string last = "no reading";
            while (true)
            {
                ServerReply now = null;
                yield return Ask(ctx, r => now = r, "identity-now");
                if (now == null)
                {
                    got(null, last);
                    yield break;
                }
                if (now.Bool("known") != true)
                {
                    ctx.Fail($"the server cannot identify this client's connection {what}");
                    got(null, "unknown");
                    yield break;
                }
                long player = now.Long("player") ?? -1;
                var character = new ObjectKey(now.Long("charUser") ?? 0, (uint)(now.Long("charId") ?? 0));
                last = $"player {player}, character {character.User}:{character.Id}";
                if (done(player, character))
                {
                    got(now.Double("at"), last);
                    yield break;
                }
                if (Time.realtimeSinceStartup >= end)
                {
                    got(null, last);
                    yield break;
                }
                yield return ctx.WaitRealtime(0.25f);
            }
        }

        /// <summary>
        /// Peers.IdentityChanged on a dedicated server across this client's death and respawn. The server subscribes and reads
        /// TryIdentify once at that moment, as the event's XML asks of a subscriber. The player dies with the respawn held
        /// (HeldDeath), the server is asked until it reads ID 0 for this connection, then the respawn is let through. For this
        /// connection, strictly in order: nothing before the death when the subscription read already showed the player's ID
        /// (nothing was due), else events with that ID, all before the death; then only events with ID 0, one or more (the
        /// character's key can arrive before its ID, so the 0 can be raised more than once), the first within 12 s of the
        /// death (the dead character's 10 s, Player.cs:3448, plus 2 s for the once-a-second sample), and no real ID among
        /// them; then exactly one event with the player's ID on the new character, and nothing after it. No event for any
        /// other connection.
        /// </summary>
        private static IEnumerator IdentityChanged(TestContext ctx)
        {
            const double ZeroBound = 12;
            var player = Player.m_localPlayer;
            if (!player)
            {
                ctx.Fail("not observable: no local player");
                yield break;
            }
            long playerId = player.GetPlayerID();
            ObjectKey original = Peers.KeyOf(player);
            if (playerId == 0 || !original.IsValid)
            {
                ctx.Fail($"not observable: the local player has ID {playerId} and character {original.User}:{original.Id}");
                yield break;
            }
            string Key(ObjectKey k) => $"{k.User}:{k.Id}";
            using (var scope = Scope.Open(ctx))
            {
                ServerReply sub = null;
                yield return Ask(ctx, r => sub = r, "identity-watch");
                if (sub == null) yield break;
                string listener = sub.Text("id");
                double since = sub.Double("at") ?? double.NaN;
                bool known = sub.Bool("known") == true;
                long subPlayer = known ? sub.Long("player") ?? -1 : 0;
                var subCharacter = known ? new ObjectKey(sub.Long("charUser") ?? 0, (uint)(sub.Long("charId") ?? 0)) : default;
                if (ctx.Failed) yield break;
                bool identified = known && subPlayer != 0;
                ctx.Log($"at subscription the server reads this connection: {(known ? $"player {subPlayer}, character {Key(subCharacter)}" : "not identified")}" +
                        $" ({sub.Long("ready")} ready, {sub.Long("identified")} identified); this client: player {playerId}, character {Key(original)}");
                if (identified)
                {
                    ctx.AssertEqual(subPlayer, playerId, "the subscription read gives this client's player ID");
                    ctx.Assert(subCharacter == original, "the subscription read gives this client's character");
                }
                else
                {
                    // Not identified yet: the first event is due once the server reads the ID.
                    float end = Time.realtimeSinceStartup + 10f;
                    List<IdentityEvent> early = null;
                    while (true)
                    {
                        yield return ReadIdentityEvents(ctx, e => early = e);
                        if (early == null) yield break;
                        if (early.Any(e => e.Mine) || Time.realtimeSinceStartup >= end) break;
                        yield return ctx.WaitRealtime(0.5f);
                    }
                    if (!early.Any(e => e.Mine))
                    {
                        ctx.Fail("not observable: the server did not identify this connection at subscription and raised nothing within 10 s");
                        yield break;
                    }
                }
                // At least one sample before the death, so "nothing was due" covers one.
                yield return ctx.WaitRealtime(2f);
                if (ctx.Failed) yield break;

                var death = HeldDeath.Open(ctx, scope, "identity-changed");
                if (death == null) yield break;
                death.Kill(ctx);
                yield return Waits.Until(ctx, () => !player || player.IsDead(), 10f, "the player's death");
                if (ctx.Failed) yield break;
                double? deathMark = null;
                yield return IdentityUntil(ctx, (_, __) => true, 0f, "at the death", (at, _) => deathMark = at);
                if (ctx.Failed || deathMark == null) yield break;
                yield return Waits.Until(ctx, () => Player.m_localPlayer == null, 20f, "the dead character's removal");
                if (ctx.Failed) yield break;

                // The respawn is held, so the window lasts until the row releases it: a run that never reads 0 fails here.
                double? zeroAt = null;
                string lastRead = null;
                yield return IdentityUntil(ctx, (p, _) => p == 0, 10f, "while the respawn is held", (at, last) => { zeroAt = at; lastRead = last; });
                if (ctx.Failed) yield break;
                if (zeroAt == null)
                {
                    ctx.Fail($"not observable: the server never read ID 0 for this connection with the respawn held (last read {lastRead})");
                    yield break;
                }
                // Past the next once-a-second sample: the 0 event is raised while the respawn is still held.
                yield return ctx.WaitRealtime(2.5f);
                List<IdentityEvent> held = null;
                yield return ReadIdentityEvents(ctx, e => held = e);
                if (held == null) yield break;
                ctx.Assert(held.Any(e => e.Mine && e.Player == 0), "an event with ID 0 is raised while the respawn is held");

                death.Release();
                yield return Waits.Until(ctx, () => Player.m_localPlayer != null && !Player.m_localPlayer.IsDead(), 30f, "the respawn");
                if (ctx.Failed) yield break;
                ObjectKey respawned = Peers.KeyOf(Player.m_localPlayer);
                double? backAt = null;
                yield return IdentityUntil(ctx, (p, c) => p == playerId && c == respawned, 15f, "after the respawn",
                    (at, last) => { backAt = at; lastRead = last; });
                if (ctx.Failed) yield break;
                if (backAt == null)
                {
                    ctx.Fail($"not observable: the server did not read this player's ID on the new character {Key(respawned)} within 15 s (last read {lastRead})");
                    yield break;
                }
                yield return ctx.WaitRealtime(2.5f);
                List<IdentityEvent> events = null;
                yield return ReadIdentityEvents(ctx, e => events = e);
                if (events == null) yield break;
                yield return ServerFixtures.Release(ctx, listener);

                ctx.Log(FormattableString.Invariant(
                    $"server times after subscription: death seen {deathMark.Value - since:0.000} s, first ID 0 read {zeroAt.Value - since:0.000} s, ID back read {backAt.Value - since:0.000} s; respawned as {Key(respawned)}"));
                for (int i = 0; i < events.Count; i++)
                {
                    var e = events[i];
                    ctx.Log(FormattableString.Invariant(
                        $"event {i}: {(e.Mine ? "this connection" : "connection " + e.Peer)}, {e.At - since:0.000} s after subscription (world {e.World:0.000}), player {e.Player}, character {Key(e.Character)}"));
                }

                ctx.AssertEqual(events.Count(e => !e.Mine), 0, "no event for any other connection");
                // The strict order for this connection: the real ID (or the subscription read showing it), then only events
                // with ID 0, one or more, then exactly one event with the returned real ID, and nothing after it.
                var mine = events.Where(e => e.Mine).ToList();
                int firstZero = mine.FindIndex(e => e.Player == 0);
                ctx.Assert(firstZero >= 0, "at least one event with ReportedPlayerId 0 after the death");
                if (firstZero < 0) yield break;
                var before = mine.Take(firstZero).ToList();
                if (identified)
                    ctx.AssertEqual(before.Count, 0,
                        "identified at subscription, so no event for this connection before the first event with ID 0");
                else
                    ctx.Assert(before.Count > 0, "not identified at subscription, so an event with this player's ID comes before the first event with ID 0");
                ctx.Assert(before.All(e => e.Player == playerId),
                    "every event for this connection before the first event with ID 0 carries this player's ID");
                ctx.Assert(before.All(e => e.At < deathMark.Value), "no event with a real ID between the death and the first event with ID 0");
                double after = mine[firstZero].At - deathMark.Value;
                ctx.Assert(after > 0 && after <= ZeroBound,
                    FormattableString.Invariant($"the first event with ID 0 comes {after:0.000} s after the death, within {ZeroBound:0} s"));
                int back = mine.FindIndex(firstZero, e => e.Player != 0);
                int zeros = (back < 0 ? mine.Count : back) - firstZero;
                ctx.Log($"{zeros} event(s) with ID 0 for this connection between the death and the return");
                ctx.Assert(back >= 0, "an event with a real ID follows the events with ID 0");
                if (back < 0) yield break;
                ctx.Assert(mine[back].Player == playerId && mine[back].Character == respawned,
                    $"the event after the events with ID 0 carries this player's ID on the new character {Key(respawned)}");
                ctx.AssertEqual(back, mine.Count - 1, "no event for this connection after the one with the returned ID");
                ctx.AssertEqual(mine.Count(e => e.Player == playerId && e.Character == respawned), 1,
                    "exactly one event carries the returned ID on the new character");
            }
        }
    }
}
