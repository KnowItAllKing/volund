using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Bench.Harness;
using HarmonyLib;
using UnityEngine;
using Volund.Scenarios.Framework;
using ValheimGame = global::Game;

[assembly: ScenarioGroup(typeof(Volund.Scenarios.Groups.ClockScenarios))]

namespace Volund.Scenarios.Groups
{
    public sealed class ClockScenarios : ScenarioGroup
    {
        private const string ClockPatches = ScenarioPlugin.Guid + ".clock";
        private const string VolundPatches = Api.PluginGuid + "." + ServiceNames.WorldClock;
        private static ServerQuery s_server;
        private static int s_patchSerial;
        private static BootSample s_boot;
        private static readonly List<Session> s_sessions = new List<Session>();
        private static Session s_session;
        private static SleepTrace s_sleep;
        private static ServerRun s_run;
        private static readonly FieldInfo Target = Field<EnvMan>("m_skipToTime");
        private static readonly FieldInfo Skipping = Field<EnvMan>("m_skipTime");
        private static readonly FieldInfo SkipSpeed = Field<EnvMan>("m_timeSkipSpeed");
        private static readonly FieldInfo DayFraction = Field<EnvMan>("m_smoothDayFraction");
        private static readonly FieldInfo Sleeping = Field<ValheimGame>("m_sleeping");
        private static readonly FieldInfo LastSleep = Field<ValheimGame>("m_lastSleepTime");
        private static readonly FieldInfo PlayerSleeping = Field<Player>("m_sleeping");
        private static readonly FieldInfo Commands = typeof(Terminal).GetField("commands",
            BindingFlags.Static | BindingFlags.NonPublic);

        public override string Name => "clock";

        public override void Register(Registrar r)
        {
            r.EveryFrame("clock observations", Tick);
            r.Explicit("volund.clock.ready", "a listen host and a failed world load (the harness starts neither)", Ready, 300f);
            r.HostOnly("volund.clock.ready", "needs a local world load");
            r.Scenario("volund.clock.second-load", SecondLoad, 240f);
            r.HostOnly("volund.clock.second-load", "needs local world loads");
            r.Scenario("volund.clock.sleep-limit", SleepLimit);
            r.HostOnly("volund.clock.sleep-limit", "measures host sleep");
            r.Scenario("volund.clock.sleep-limit.edges", SleepEdges);
            r.HostOnly("volund.clock.sleep-limit.edges", "measures host sleep");
            r.ServerCheck("volund.server.clock.sleep-limit", ServerSleepLimit, 90f);
            r.ServerCheck("volund.server.clock.validity", Validity, 240f);
            r.ServerCheck("volund.server.clock.corrections", Corrections, 180f);
            r.ServerCheck("volund.server.clock.headless", Headless);
            // Against the server flavour without Volund only (VolundFreeServer); skipped on any other server.
            r.ServerCheck("volund.server.clock.vanilla", Vanilla, 120f);
            s_server = r.Query("volund-clock", Answer);
            // No patch is installed here: each scenario (and each server fixture) installs the probes it reads and removes
            // them when it ends. What happens before any scenario (the dedicated server's empty boot) is read through the
            // harness's own load records and this plugin's per-frame watcher.
        }

        private static FieldInfo Field<T>(string name) => typeof(T).GetField(name,
            BindingFlags.Instance | BindingFlags.NonPublic);

        private static T Read<T>(FieldInfo field, object owner) => (T)field.GetValue(owner);

        private static Source Owner(string name, int priority = 0) => new Source(ScenarioPlugin.Guid, "clock-" + name, priority);

        /// <summary>
        /// This group's own patches of one scenario or server fixture, under a Harmony ID of their own, removed together on
        /// dispose. They read what the harness's time observations do not record: Volund's readings at a native boundary,
        /// the game's target before Volund's postfix, the target at the first skip step, per-correction samples (the
        /// harness merges consecutive corrections), wakes and sends; or they are fixtures (a suppressed save or snow, a
        /// later shortening postfix, a cheat flag lifted for one remote command).
        /// </summary>
        private sealed class Patches : IDisposable
        {
            private readonly Harmony harmony;

            private Patches(string what) => harmony = new Harmony($"{ClockPatches}.{what}.{++s_patchSerial}");

            /// <summary>Installs what <paramref name="add"/> patches; on any failure removes what was installed and throws.</summary>
            internal static Patches Install(string what, Action<Patches> add)
            {
                var patches = new Patches(what);
                try { add(patches); }
                catch
                {
                    patches.Dispose();
                    throw;
                }
                return patches;
            }

            internal Patches Patch(Type type, string name, string prefix = null, string postfix = null,
                int priority = Priority.Normal, string after = null, string finalizer = null)
            {
                HarmonyMethod Hook(string method) => method == null ? null : new HarmonyMethod(
                    typeof(ClockScenarios).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)
                        ?? throw new MissingMethodException(nameof(ClockScenarios), method))
                {
                    priority = priority,
                    after = after == null ? Array.Empty<string>() : new[] { after },
                };
                var original = AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.Name, name);
                harmony.Patch(original, Hook(prefix), Hook(postfix), finalizer: Hook(finalizer));
                return this;
            }

            public void Dispose() => harmony.UnpatchSelf();
        }

        /// <summary>Installs a scenario's probes into <paramref name="scope"/>; a failure fails the scenario.</summary>
        private static bool Probe(TestContext ctx, Scope scope, string what, Action<Patches> add)
        {
            try
            {
                scope.Add(what, Patches.Install(what, add));
                return true;
            }
            catch (Exception e)
            {
                ctx.Fail($"native clock probes ({what}) could not be installed: {e}");
                return false;
            }
        }

        /// <summary>
        /// A client or host session's boundaries, from this scenario on: the ZNet's awake, the world load, admission, each
        /// correction and the stop, with Volund's readings at each (the harness's records hold the game's clock only). The
        /// session in progress when they are installed is recorded as it stands (<see cref="Session.Seeded"/>).
        /// </summary>
        private static bool SessionProbes(TestContext ctx, Scope scope)
        {
            s_sessions.Clear();
            s_session = null;
            scope.Undo("observed sessions", () =>
            {
                s_session = null;
                s_sessions.Clear();
            });
            if (!Probe(ctx, scope, "session", p => p
                    // ZNet.cs:333-474, server ZNet.cs:333-470. Both load paths go through ServerLoadWorld.
                    .Patch(typeof(ZNet), "Awake", postfix: nameof(NetAwake))
                    .Patch(typeof(ZNet), "ServerLoadWorld", nameof(BeforeLoad), nameof(AfterLoad), after: VolundPatches)
                    // ZNet.cs:980-1160, 1595-1609 and server ZNet.cs:931-1111, 1546-1560.
                    .Patch(typeof(ZNet), "RPC_PeerInfo", nameof(BeforePeerInfo), nameof(AfterPeerInfo))
                    .Patch(typeof(ZNet), "RPC_NetTime", nameof(BeforeCorrection), nameof(AfterCorrection))
                    // ZNet.cs:644-713 and server ZNet.cs:639-708. The native session stops before scene destruction.
                    .Patch(typeof(ZNet), "StopAll", postfix: nameof(NetStopped))))
                return false;
            scope.Subscribe("session readiness", () => WorldClock.ReadyChanged += RecordReady, () => WorldClock.ReadyChanged -= RecordReady);
            scope.Subscribe("session jumps", () => WorldClock.Jumped += SessionJump, () => WorldClock.Jumped -= SessionJump);
            var net = ZNet.instance;
            if (net)
            {
                var world = net.GetWorld();
                s_session = new Session(net)
                {
                    Seeded = true,
                    Loaded = true,
                    FileSeed = world?.m_seed,
                    FileUid = world?.m_uid,
                };
                if (WorldClock.Ready) s_session.Readiness.Add(true);
                s_sessions.Add(s_session);
            }
            return true;
        }

        /// <summary>
        /// The skip's native boundaries a sleep trace reads (the host, or the dedicated server's fixture): the game's target
        /// before Volund's postfix and the published time at the call, the target at the first skip step and Volund's
        /// Active at the terminal step, the wakes, the first time send after the skip; and the fixtures that keep a test
        /// wake from saving the world or moving snow. The postfix target is the harness's own plan record.
        /// </summary>
        private static Action<Patches> SleepProbes => p => p
            // EnvMan.cs:970-1001 in both builds. The terminal write is last in UpdateTimeSkip.
            .Patch(typeof(EnvMan), "SkipToMorning", nameof(PrepareSkip), nameof(BeforeClamp), priority: Priority.First)
            .Patch(typeof(EnvMan), "UpdateTimeSkip", nameof(BeforeSkipStep), nameof(AfterSkipStep))
            // Game.cs:994-1012, server Game.cs:970-988. Observe receipt, and suppress the sleep-triggered save.
            .Patch(typeof(ValheimGame), "SleepStop", nameof(BeforeWake), nameof(AfterWake))
            // Game.cs:1016-1022 and WearNTear.cs:1151-1162. Exclude the test wake's unrelated snow mutation.
            .Patch(typeof(WearNTear), nameof(WearNTear.OnSleep), prefix: nameof(AllowSleepSnow))
            // ZNet.cs:1595-1604 and server ZNet.cs:1546-1555: a server's outbound clock, which the harness does not record.
            .Patch(typeof(ZNet), "SendNetTime", prefix: nameof(FirstSend));

        private static void Tick()
        {
            SampleBoot();
            var session = s_session;
            if (session != null && session.Net == ZNet.instance)
            {
                if (session.Loaded && EnvMan.instance != null && session.FirstEnvironmentFrame < 0)
                    session.FirstEnvironmentFrame = Time.frameCount;
                if (session.Host && session.Loaded && Time.frameCount == session.LoadFrame + 1)
                    session.AfterLoadFrame = new Reading(session.Net);
                if (session.LoadFailed) session.FailedExposed |= !new Reading(session.Net).TimeEmpty;
                if (session.Stopped != null) ObserveDisconnect(session);
            }
            else if (session?.Stopped != null) ObserveDisconnect(session);

            s_sleep?.Sample();
            s_observeClientSleep?.Invoke();
            var run = s_run;
            if (run == null) return;
            double now = Time.realtimeSinceStartupAsDouble;
            if (now >= run.Deadline || ZNet.instance == null || ZNet.instance.GetPeer(run.Sender) == null)
                run.Dispose();
            else if (run.WatchWrites && now >= run.CommandDeadline)
                run.RestoreCommand();
        }

        /// <summary>The dedicated server's world before any client: one per world session (the harness's generation).</summary>
        private sealed class BootSample
        {
            internal readonly int Generation;
            internal readonly ZNet Net;
            internal bool Loaded, HadPlayers, Moved, Fault;
            internal int Samples;
            internal int? FileSeed;
            internal long? FileUid;
            internal Reading Empty;
            internal ServiceState Status;
            internal string Timing;

            internal BootSample(int generation, ZNet net)
            {
                Generation = generation;
                Net = net;
            }
        }

        private static void SampleBoot()
        {
            var net = ZNet.instance;
            if (!net || !net.IsDedicated()) return;
            int generation = TimeObservations.CurrentGeneration;
            if (s_boot == null || s_boot.Generation != generation || s_boot.Net != net) s_boot = new BootSample(generation, net);
            var boot = s_boot;
            if (boot.HadPlayers) return;
            // Loaded: the harness recorded this world session's load (ZNet.LoadWorld or LoadOldWorld, one of which
            // ServerLoadWorld always calls, ZNet.cs:454-470) and the game reported no load error.
            if (!boot.Loaded)
            {
                boot.Loaded = !ZNet.m_loadError && Array.Exists(TimeObservations.WorldTimeWrites(),
                    w => w.Generation == generation && (w.Source == "load" || w.Source == "load-old"));
                if (!boot.Loaded) return;
            }
            // ZNet.cs:1283-1296 and server ZNet.cs:1234-1247. The empty dedicated world does not tick.
            boot.HadPlayers = net.GetPeerConnections() != 0 || net.GetNrOfPlayers() != 0;
            if (boot.HadPlayers || EnvMan.instance == null) return;
            if (boot.Empty == null)
            {
                boot.Empty = new Reading(net);
                boot.Status = Api.GetStatus(ServiceNames.WorldClock).State;
                boot.Timing = Timing(net);
                // World.cs:303-309: the selected world's metadata, which the server's ZNet holds from before its load
                // (the load reads the save into it and never replaces it, ZNet.cs:454-470, 1999-2004).
                var world = net.GetWorld();
                boot.FileSeed = world?.m_seed;
                boot.FileUid = world?.m_uid;
            }
            boot.Samples++;
            boot.Moved |= WorldClock.RawNow != boot.Empty.Raw || net.GetTimeSeconds() != boot.Empty.Native;
            boot.Fault |= Api.GetStatus(ServiceNames.WorldClock).Failures.Count != 0;
        }

        private static void ObserveDisconnect(Session session)
        {
            if (Time.frameCount <= session.StopFrame + 1 && !session.ClearedInFrame)
                session.ClearedInFrame = new Reading(null).Empty;
            if (session.AfterEnvironment == null && EnvMan.instance == null)
                session.AfterEnvironment = new Reading(null);
        }

        private sealed class Reading
        {
            internal readonly double? Now, Raw, Native;
            internal readonly int? Seed, NativeSeed;
            internal readonly long? Uid, Day, NativeUid, NativeDay;
            internal readonly bool Ready;

            internal Reading(ZNet net)
            {
                Now = WorldClock.Now;
                Raw = WorldClock.RawNow;
                Seed = WorldClock.Seed;
                Uid = WorldClock.WorldUid;
                Day = WorldClock.DayLength;
                Ready = WorldClock.Ready;
                // ZNet.cs:2094-2097, 2814-2816 and EnvMan.cs:53. Read native sources independently.
                var world = net != null ? net.GetWorld() : null;
                Native = net != null ? net.GetTimeSeconds() : (double?)null;
                NativeSeed = world?.m_seed;
                NativeUid = world?.m_uid;
                NativeDay = EnvMan.instance != null ? EnvMan.instance.m_dayLengthSec : (long?)null;
            }

            internal bool TimeEmpty => !Ready && Now == null && Raw == null;
            internal bool Empty => TimeEmpty && Seed == null && Uid == null;
        }

        private sealed class Session
        {
            internal readonly ZNet Net;
            internal readonly bool Host, OpenHost;
            internal int? FileSeed;
            internal long? FileUid;
            /// <summary>In progress when the probes were installed: its awake, load and admission were not observed.</summary>
            internal bool Seeded;
            internal bool Loaded, LoadFailed, FailedExposed, ClearedInFrame;
            internal int FirstEnvironmentFrame = -1, ReadyFrame = -1, LoadFrame, StopFrame;
            internal Reading AtAwake, Before, AtLoad, AfterLoadFrame, AtAdmission, AtReady, Stopped, AfterEnvironment;
            internal Correction FirstCorrection;
            internal readonly List<bool> Readiness = new List<bool>();
            internal bool JumpBeforeReady;

            internal Session(ZNet net)
            {
                Net = net;
                Host = net.IsServer();
                // ZNet.cs:2273-2281, 2352-2355. Single player and a listen host both run server load.
                OpenHost = Host && !net.IsDedicated() && ZNet.IsOpenServer();
            }
        }

        private static void NetAwake(ZNet __instance)
        {
            s_session = new Session(__instance) { AtAwake = new Reading(__instance) };
            s_sessions.Add(s_session);
            if (s_sessions.Count > 8) s_sessions.RemoveAt(0);
        }

        private static void BeforeLoad(ZNet __instance)
        {
            if (s_session?.Net != __instance) return;
            var world = __instance.GetWorld();
            s_session.FileSeed = world?.m_seed;
            s_session.FileUid = world?.m_uid;
            s_session.Before = new Reading(__instance);
        }

        private static void AfterLoad(ZNet __instance)
        {
            if (s_session?.Net != __instance) return;
            // ZNet.cs:1972-1993 and server ZNet.cs:1919-1947. The loader assigns the persisted time before returning.
            s_session.LoadFailed = ZNet.m_loadError;
            s_session.AtLoad = new Reading(__instance);
            s_session.LoadFrame = Time.frameCount;
            s_session.Loaded = !s_session.LoadFailed;
        }

        private static void BeforePeerInfo(ZNet __instance)
        {
            if (s_session?.Net != __instance) return;
            if (!s_session.Host && !s_session.Loaded) s_session.Before = new Reading(__instance);
        }

        private static void AfterPeerInfo(ZNet __instance)
        {
            if (s_session?.Net != __instance || s_session.Host || s_session.Loaded || __instance.GetServerPeer() == null) return;
            s_session.Loaded = true;
            s_session.AtAdmission = new Reading(__instance);
        }

        private static void NetStopped(ZNet __instance)
        {
            if (s_session?.Net != __instance) return;
            s_session.Stopped = new Reading(__instance);
            s_session.StopFrame = Time.frameCount;
            s_session.ClearedInFrame = s_session.Stopped.Empty;
            ObserveDisconnect(s_session);
        }

        private static void RecordReady(bool ready)
        {
            if (s_session == null) return;
            s_session.Readiness.Add(ready);
            if (!ready || s_session.AtReady != null) return;
            s_session.ReadyFrame = Time.frameCount;
            s_session.AtReady = new Reading(s_session.Net);
        }

        private static void SessionJump((double Old, double New) jump)
        {
            var session = s_session;
            if (session != null && !session.Seeded && (session.Host ? session.ReadyFrame < 0 || session.ReadyFrame == Time.frameCount
                : session.FirstCorrection == null))
                session.JumpBeforeReady = true;
        }

        private static void TraceJump((double Old, double New) jump) => s_sleep?.Jumps.Add(jump);

        private static void ServerRunJump((double Old, double New) jump)
        {
            if (s_run != null && (s_run.Bed == null || s_sleep?.Starts > 0))
                s_run.Jumps.Add((Time.frameCount, jump.Old, jump.New));
        }

        private static void AssertReading(TestContext ctx, Reading reading, string when, bool comparePublished = true)
        {
            ctx.Assert(reading != null && reading.Ready && reading.Native.HasValue && reading.NativeUid.HasValue
                && reading.NativeSeed.HasValue && reading.NativeDay > 0, when + " has live native sources and is ready");
            if (reading == null) return;
            ctx.AssertEqual(reading.Raw, reading.Native, when + " raw seconds");
            if (comparePublished) ctx.AssertEqual(reading.Now, reading.Native, when + " published seconds");
            ctx.AssertEqual(reading.Seed, reading.NativeSeed, when + " seed");
            ctx.AssertEqual(reading.Uid, reading.NativeUid, when + " UID");
            ctx.AssertEqual(reading.Day, reading.NativeDay, when + " day length");
        }

        /// <summary>
        /// Single player with a second test world: switches to it and back (AutoLoader.SwitchWorld), so the probes this
        /// scenario installs see two native host loads, the second a reload of a saved world. Ends in the first world.
        /// </summary>
        private static IEnumerator SwitchAndBack(TestContext ctx)
        {
            if (HarnessMode.SecondWorldName == null) yield break;
            foreach (string to in new[] { "the second test world", "the first test world again" })
            {
                var from = s_session;
                yield return AutoLoader.SwitchWorld(ctx.Fail);
                if (ctx.Failed) yield break;
                yield return Waits.Until(ctx, () => s_session != from && s_session?.AtReady != null, 30f, "ready in " + to);
                if (ctx.Failed) yield break;
            }
        }

        private static IEnumerator Ready(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            if (!SessionProbes(ctx, scope)) yield break;
            yield return SwitchAndBack(ctx);
            if (ctx.Failed) yield break;
            // Only the loads these probes saw from the ZNet's awake; the seeded session counts as an earlier load of its world.
            var loads = s_sessions.Where(s => s.Host && s.Loaded && !s.Seeded).ToArray();
            ctx.Assert(loads.Length > 0, "observed a native host world load");
            if (loads.Length == 0) yield break;
            foreach (var load in loads)
            {
                ctx.Assert(load.Before?.TimeEmpty == true, "clock is empty at the entry to native world load");
                AssertReading(ctx, load.AtReady, "first ready update");
                ctx.Assert(load.Readiness.Count(r => r) == 1, "load announced ready once");
                ctx.Assert(load.FirstEnvironmentFrame >= 0 && load.ReadyFrame == load.FirstEnvironmentFrame,
                    "readiness arrived on the first post-load update with the environment");
            }
            LogTiming(ctx, ZNet.instance);
            if (!loads.Any(s => s.OpenHost)) ctx.Fail("missing a listen-host world load");
            if (!loads.Any(s => !s.OpenHost)) ctx.Fail("missing a single-player world load");
            var reload = loads.FirstOrDefault(s => s_sessions.TakeWhile(prior => prior != s).Any(prior => prior.Host && prior.FileUid == s.FileUid));
            if (reload == null) ctx.Fail("missing a same-process reload of a saved test world");
            else
            {
                bool atLoad = MatchesNativeTime(reload.AtLoad);
                // Native time can tick in ZNet.Update (ZNet.cs:1257, 1283-1296) before the next observed frame.
                ctx.Assert(atLoad || MatchesNativeTime(reload.AfterLoadFrame),
                    "reload matches the native persisted clock by the next frame");
            }
            var failed = s_sessions.FirstOrDefault(s => s.Host && s.LoadFailed);
            if (failed == null) ctx.Fail("missing a failed test-world load that leaves the process available for assertions");
            else ctx.Assert(failed.AtLoad?.TimeEmpty == true && !failed.FailedExposed && !failed.Readiness.Any(r => r),
                "clock stayed empty after the failed native load");
        }

        private static bool MatchesNativeTime(Reading reading) => reading?.Native.HasValue == true
            && reading.Raw == reading.Native && reading.Now == reading.Native;

        private static IEnumerator SecondLoad(TestContext ctx)
        {
            if (HarnessMode.SecondWorldName == null)
            {
                ctx.Skip("the manifest names no second test world ([names] second_world): AutoLoader.SwitchWorld needs one");
                yield break;
            }
            using var scope = Scope.Open(ctx);
            if (!SessionProbes(ctx, scope)) yield break;
            // A is the world the session is in (seeded: its readiness is its state now); B is loaded by the harness's switch.
            var a = s_session;
            if (a == null || !a.Host)
            {
                ctx.Fail("missing the host world A before the switch");
                yield break;
            }
            yield return AutoLoader.SwitchWorld(ctx.Fail);
            if (ctx.Failed) yield break;
            yield return Waits.Until(ctx, () => s_session != a && s_session?.AtReady != null, 30f, "B announced ready");
            if (ctx.Failed) yield break;
            var loads = s_sessions.Where(s => s.Host && s.Loaded).ToArray();
            if (loads.Length != 2 || loads[0].FileUid == loads[1].FileUid)
            {
                ctx.Fail("missing two distinct test host worlds loaded in sequence in this process");
                yield break;
            }
            var first = loads[0];
            var second = loads[1];
            ctx.Assert(first.Readiness.Concat(second.Readiness).SequenceEqual(new[] { true, false, true }),
                "A, logout, B readiness sequence");
            ctx.Assert(second.AtAwake?.Empty == true && second.Before?.Empty == true && second.AtReady?.Uid == second.FileUid,
                "B's load cut is empty and its first ready reading contains B's UID");
            ctx.Assert(!second.JumpBeforeReady && !first.JumpBeforeReady, "no jump crossed sessions");
            AssertReading(ctx, second.AtReady, "B's first ready reading");
            LogTiming(ctx, ZNet.instance);
        }

        private sealed class Correction
        {
            internal double Before, Sent, Native, At, Rtt;
            internal double? Raw;
        }

        private static List<Correction> s_corrections;

        // RPC_NetTime(ZRpc rpc, double time) on both builds (ZNet.cs:1606, server ZNet.cs:1557): the time is parameter 1.
        // Harmony binds __N by position without checking its type, so __0 here would hand the ZRpc to a double.
        private static void BeforeCorrection(ZNet __instance, double __1, out Correction __state)
        {
            __state = new Correction { Before = __instance.GetTimeSeconds(), Sent = __1 };
        }

        private static void AfterCorrection(ZNet __instance, Correction __state)
        {
            __state.At = Time.realtimeSinceStartupAsDouble;
            __state.Native = __instance.GetTimeSeconds();
            __state.Raw = WorldClock.RawNow;
            __state.Rtt = Rtt(__instance);
            if (s_session?.Net == __instance && s_session.Loaded)
                s_session.FirstCorrection ??= __state;
            s_corrections?.Add(__state);
        }

        private static double Rtt(ZNet net)
        {
            // ZNet.cs:2751-2795 and server ZNet.cs:2686-2730. Socket ping is round-trip milliseconds.
            net.GetNetStats(out _, out _, out int ping, out _, out _);
            return ping / 1000.0;
        }

        private static void AssertAdmission(TestContext ctx, Session session)
        {
            ctx.Assert(session.AtAwake?.Empty == true && session.Before?.Empty == true,
                "clock is empty before native PeerInfo");
            // ZNet.cs:1110-1160. Admission supplies time and identity synchronously, before channel delivery.
            var admitted = session.AtAdmission;
            ctx.Assert(admitted != null && admitted.Raw.HasValue && admitted.Seed.HasValue && admitted.Uid.HasValue &&
                admitted.Raw == admitted.Native && admitted.Seed == admitted.NativeSeed && admitted.Uid == admitted.NativeUid,
                "time and identity came from native admission");
            AssertReading(ctx, session.AtReady, "first admitted reading", comparePublished: false);
            ctx.Assert(session.Readiness.Count(ready => ready) == 1 && !session.JumpBeforeReady,
                "admission announced readiness once without an initial jump");
        }

        private static void AssertCorrection(TestContext ctx, Correction correction)
        {
            ctx.Assert(correction != null && correction.Raw.HasValue && correction.Native == correction.Sent
                && Math.Abs(correction.Raw.Value - correction.Sent) <= correction.Rtt + 0.1,
                "first correction matches the native server's time payload at send within RTT + 0.1 s");
        }

        /// <summary>
        /// Rejoins once with this scenario's probes installed so the session it checks is observed from its ZNet's awake
        /// (the session start's admission happens before any scenario), then rejoins again for the disconnect and the
        /// second admission.
        /// </summary>
        private static IEnumerator AdmittedSession(TestContext ctx, Scope scope, Action<Session> got)
        {
            if (!SessionProbes(ctx, scope)) yield break;
            Run.ExpectDisconnect();
            yield return AutoLoader.Rejoin(ctx.Fail);
            if (ctx.Failed) yield break;
            var session = s_session;
            if (session == null || session.Host || session.Seeded) yield break;
            got(session);
        }

        private static IEnumerator Validity(TestContext ctx)
        {
            using var scope = Scope.Open(ctx);
            Session first = null;
            yield return AdmittedSession(ctx, scope, s => first = s);
            if (ctx.Failed) yield break;
            if (first == null)
            {
                ctx.Fail("missing native client admission");
                yield break;
            }
            AssertAdmission(ctx, first);
            LogTiming(ctx, ZNet.instance);
            yield return Waits.Until(ctx, () => first.FirstCorrection != null, 10f, "first native time correction");
            AssertCorrection(ctx, first.FirstCorrection);
            ServerReply reply = null;
            yield return s_server.Ask(ctx, new[] { "identity" }, r => reply = r);
            if (reply == null || ctx.Failed) yield break;
            ctx.AssertEqual((long?)WorldClock.Seed, reply.Long("seed"), "client seed matches native server seed");
            ctx.AssertEqual(WorldClock.WorldUid, reply.Long("uid"), "client UID matches native server UID");
            ctx.AssertEqual(reply.Long("day"), reply.Long("nativeDay"), "server day length matches its own environment");
            ctx.AssertEqual(WorldClock.DayLength, first.AtReady.NativeDay, "client day length matches its own environment");
            ctx.Log("server " + reply.Text("timing"));

            Run.ExpectDisconnect();
            yield return AutoLoader.Rejoin(ctx.Fail);
            if (ctx.Failed) yield break;
            ctx.Assert(first.ClearedInFrame, "time and identity cleared within one frame of native disconnect");
            ctx.Assert(first.AfterEnvironment != null && first.AfterEnvironment.Day == null,
                "day length cleared after environment destruction");
            ctx.Assert(first.Readiness.SequenceEqual(new[] { true, false }), "disconnect announced readiness false");
            ctx.Assert(s_session != null && s_session != first && !s_session.Host, "rejoin created a new native client session");
            if (s_session != null && s_session != first) AssertAdmission(ctx, s_session);
        }

        private static IEnumerator Vanilla(TestContext ctx)
        {
            bool free = false;
            yield return VolundFreeServer.Require(ctx, "volund.server.clock.vanilla", f => free = f);
            if (!free) yield break;
            using var scope = Scope.Open(ctx);
            Session session = null;
            yield return AdmittedSession(ctx, scope, s => session = s);
            if (ctx.Failed) yield break;
            if (session == null)
            {
                ctx.Fail("missing native admission to the vanilla server");
                yield break;
            }
            ctx.AssertEqual(Api.GetStatus(ServiceNames.WorldClock).State, ServiceState.Available, "local world-clock available");
            // ZNet.cs:1110-1118 constructs the client's World from the vanilla server's native payload.
            AssertAdmission(ctx, session);
            LogTiming(ctx, ZNet.instance);
            yield return Waits.Until(ctx, () => session.FirstCorrection != null, 10f, "vanilla native time correction");
            AssertCorrection(ctx, session.FirstCorrection);
            ctx.AssertEqual(Peers.Ready.Count, 0, "the Volund-free server (BepInEx and the bench harness only) has no matching peer channel");
        }

        private static IEnumerator Headless(TestContext ctx)
        {
            ServerReply reply = null;
            yield return s_server.Ask(ctx, new[] { "boot" }, r => reply = r);
            if (reply == null) yield break;
            ctx.Assert(reply.Long("samples") >= 2, "dedicated clock sampled on multiple updates before any client");
            ctx.AssertEqual(reply.Text("status"), ServiceState.Available.ToString(), "headless world-clock available");
            ctx.AssertEqual(reply.Bool("fault"), false, "no headless clock fault");
            ctx.AssertEqual(reply.Bool("ready"), true, "headless world was ready before any player joined");
            ctx.AssertEqual(reply.Long("seed"), reply.Long("fileSeed"), "headless seed matches selected world metadata");
            ctx.AssertEqual(reply.Long("uid"), reply.Long("fileUid"), "headless UID matches selected world metadata");
            ctx.AssertEqual(reply.Bool("moved"), false, "empty dedicated clock stayed constant");
            ctx.Log(reply.Text("timing"));
        }

        private sealed class SleepTrace
        {
            internal int Starts, Steps, Wakes;
            internal double Start, Vanilla, Target, Speed, FirstSent, FirstSendDelay;
            internal double? Terminal, LastPublished, PublishedStart;
            internal double EndAt;
            internal bool Active, Ended, Decreased, MissingPublished, StartWithCorrection;
            internal Action<EnvMan> AfterVolund;
            internal readonly List<(double Old, double New)> Jumps = new List<(double, double)>();

            // The harness's skip plans are a bounded buffer whose ids restart with each world: this trace's plan is the
            // first of this world recorded after the cursor taken when the trace began.
            private readonly long planCursor = SkipPlanCursor();

            /// <summary>
            /// The target after every postfix of the trace's first SkipToMorning call (Volund's limit and any later
            /// postfix), as the harness's innermost postfix recorded it; NaN before the call.
            /// </summary>
            internal double PostfixTarget
            {
                get
                {
                    int generation = TimeObservations.CurrentGeneration;
                    foreach (var plan in TimeObservations.SkipPlans())
                        if (plan.Seq > planCursor && plan.Generation == generation) return plan.Target;
                    return double.NaN;
                }
            }

            internal void Sample()
            {
                if (Starts == 0) return;
                var now = WorldClock.Now;
                MissingPublished |= !now.HasValue;
                Decreased |= now < LastPublished;
                LastPublished = now;
                Active |= SleepSkip.Active == true;
            }
        }

        private static void PrepareSkip()
        {
            var trace = s_sleep;
            if (trace == null || !trace.StartWithCorrection) return;
            // ZNet.cs:2798-2801. A small correction distinguishes the raw callback argument from held time.
            trace.LastPublished = WorldClock.Now;
            var net = ZNet.instance;
            net.SetNetTime(net.GetTimeSeconds() - 2);
        }

        private static void BeforeClamp(EnvMan __instance)
        {
            var trace = s_sleep;
            if (trace == null) return;
            trace.Starts++;
            trace.Start = ZNet.instance.GetTimeSeconds();
            trace.PublishedStart = WorldClock.Now;
            trace.Vanilla = Read<double>(Target, __instance);
            trace.Speed = Read<double>(SkipSpeed, __instance);
            trace.Sample();
        }

        private static long SkipPlanCursor()
        {
            var plans = TimeObservations.SkipPlans();
            return plans.Length == 0 ? 0 : plans[plans.Length - 1].Seq;
        }

        /// <summary>A fixture: another plugin's postfix after Volund's limit (the shortened-target edge).</summary>
        private static void ShortenAfterVolund(EnvMan __instance) => s_sleep?.AfterVolund?.Invoke(__instance);

        private static void BeforeSkipStep(EnvMan __instance, out bool __state)
        {
            __state = s_sleep != null && Observe.IsServer && __instance.IsTimeSkipping();
            if (!__state) return;
            // Read the target before physics, after any deferred apply in a channel callback.
            if (s_sleep.Steps++ == 0) s_sleep.Target = Read<double>(Target, __instance);
            s_sleep.Sample();
        }

        private static void AfterSkipStep(EnvMan __instance, bool __state)
        {
            var trace = s_sleep;
            if (!__state || trace == null) return;
            trace.Sample();
            if (__instance.IsTimeSkipping()) return;
            trace.Terminal = ZNet.instance.GetTimeSeconds();
            trace.EndAt = Time.realtimeSinceStartupAsDouble;
            trace.Ended = SleepSkip.Active == false;
        }

        private static int s_clientStarts, s_clientWakes;
        private static int s_wakeGuard;

        private static bool AllowSleepSnow() => s_wakeGuard == 0 && s_sleep == null;

        private static void OnBedStart() => s_clientStarts++;

        private static void BeforeWake(ValheimGame __instance, out float? __state)
        {
            __state = null;
            if (s_wakeGuard == 0 && s_sleep == null) return;
            __state = __instance.m_saveTimer;
            __instance.m_saveTimer = 0f;
        }

        private static void AfterWake(ValheimGame __instance, float? __state)
        {
            if (__state.HasValue) __instance.m_saveTimer = __state.Value;
            s_clientWakes++;
            if (s_sleep != null) s_sleep.Wakes++;
        }

        private static void FirstSend(ZNet __instance)
        {
            // ZNet.cs:1595-1604 and server ZNet.cs:1546-1555. This value is serialized to the ready client below this prefix.
            if (s_sleep?.Terminal == null || s_sleep.FirstSent != 0 || __instance.GetPeerConnections() != 1) return;
            s_sleep.FirstSent = __instance.GetTimeSeconds();
            s_sleep.FirstSendDelay = Time.realtimeSinceStartupAsDouble - s_sleep.EndAt;
        }

        private sealed class WorldRestore : IDisposable
        {
            private readonly ZNet net = ZNet.instance;
            private readonly EnvMan env = EnvMan.instance;
            private readonly ValheimGame game = ValheimGame.instance;
            private readonly double time, target, speed, lastSleep;
            private readonly bool skipping, sleeping, debug;
            private readonly float debugTime, fraction;

            internal WorldRestore()
            {
                time = net.GetTimeSeconds();
                target = Read<double>(Target, env);
                skipping = env.IsTimeSkipping();
                speed = Read<double>(SkipSpeed, env);
                lastSleep = Read<double>(LastSleep, game);
                sleeping = Read<bool>(Sleeping, game);
                debug = env.m_debugTimeOfDay;
                debugTime = env.m_debugTime;
                fraction = Read<float>(DayFraction, env);
            }

            public void Dispose()
            {
                if (!net || !env || !game || net != ZNet.instance || env != EnvMan.instance || game != ValheimGame.instance) return;
                // EnvMan.cs:353-361, 970-1001 and Game.cs:945-965. Restore native clock and skip state on all exits.
                Skipping.SetValue(env, skipping);
                Target.SetValue(env, target);
                SkipSpeed.SetValue(env, speed);
                Sleeping.SetValue(game, sleeping);
                LastSleep.SetValue(game, lastSleep);
                env.m_debugTimeOfDay = debug;
                env.m_debugTime = debugTime;
                DayFraction.SetValue(env, fraction);
                net.SetNetTime(time);
            }
        }

        private static void SetNight()
        {
            var env = EnvMan.instance;
            var net = ZNet.instance;
            long day = env.m_dayLengthSec;
            // Direct writes, not the harness's SetWorldTime and SetTimeOfDay: the dedicated server's fixture has no context,
            // and the skip needs the day fraction unlocked so it follows world time (the harness's lock holds it).
            // EnvMan.cs:353-361, 965-999, 1117-1125. Start at 90% of a live day with an unambiguously night fraction.
            net.SetNetTime(Math.Max(2, Math.Floor(net.GetTimeSeconds() / day)) * day + 0.9 * day);
            env.m_debugTimeOfDay = false;
            DayFraction.SetValue(env, 0.9f);
            // Game.cs:960 and server Game.cs:936. A fixture time rewind must not leave a later sleep cooldown.
            LastSleep.SetValue(ValheimGame.instance, net.GetTimeSeconds() - 10);
        }

        private static ZDO ArmPlayer(TestContext ctx, Scope scope)
        {
            var player = ctx.Player;
            var view = player.GetComponent<ZNetView>();
            ZDO data = view != null && view.IsValid() && view.IsOwner() ? view.GetZDO() : null;
            ctx.Assert(data != null && !player.IsSleeping() && !player.InBed(),
                "local player owns a valid ZDO and is awake out of bed");
            if (data == null || ctx.Failed) return null;

            // Player.cs:6429, 6511-6549 and Game.cs:968-1000. Feed the same in-bed bit a bed attachment writes.
            // Without a physical attachment, the fixture owns clearing that bit.
            bool wasInBed = data.GetBool(ZDOVars.s_inBed);
            double wakeup = player.m_wakeupTime;
            var profile = ValheimGame.instance.GetPlayerProfile();
            // Player.cs:6622-6633 grants Rested and increments Sleep on wake, even when the target is still at night.
            var statuses = player.GetSEMan();
            var rested = statuses.GetStatusEffect(SEMan.s_statusEffectRested);
            float restedTime = rested != null ? rested.GetDuration() : 0f;
            // PlayerProfile.cs:86, 940-965. Save all achievement difficulty counters independently.
            var sleepStats = profile.m_playerStats.Select(stats => stats[PlayerStatType.Sleep]).ToArray();
            s_wakeGuard++;
            scope.Undo("bed state", () =>
            {
                s_wakeGuard--;
                if (!player || !view || !view.IsValid() || view.GetZDO() != data) return;
                data.Set(ZDOVars.s_inBed, wasInBed);
                PlayerSleeping.SetValue(player, false);
                player.m_wakeupTime = wakeup;
                for (int i = 0; i < sleepStats.Length; i++)
                    profile.m_playerStats[i][PlayerStatType.Sleep] = sleepStats[i];
                if (rested != null) rested.SetDuration(restedTime);
                else statuses.RemoveStatusEffect(SEMan.s_statusEffectRested, quiet: true);
            });
            return data;
        }

        /// <summary>A host sleep trace and its probes, for the scope; null (the scenario failed) when they cannot be installed.</summary>
        private static SleepTrace Trace(TestContext ctx, Scope scope)
        {
            if (!Probe(ctx, scope, "sleep", SleepProbes)) return null;
            var trace = new SleepTrace();
            s_sleep = trace;
            scope.Undo("sleep trace", () => s_sleep = null);
            scope.Subscribe("sleep jumps", () => WorldClock.Jumped += TraceJump, () => WorldClock.Jumped -= TraceJump);
            return trace;
        }

        private static double Quarter(SleepTrace trace, double now) => now + (trace.Vanilla - now) / 4;

        private static bool QuietWorld(TestContext ctx)
        {
            ctx.Assert(Observe.IsServer && EnvMan.instance != null && EnvMan.instance.m_dayLengthSec > 0
                && !EnvMan.instance.IsTimeSkipping() && !Read<bool>(Sleeping, ValheimGame.instance),
                "server has a live day length and no skip in progress");
            return !ctx.Failed;
        }

        private static void AssertTarget(TestContext ctx, SleepTrace trace, double expected, string name)
        {
            ctx.AssertEqual(trace.Starts, 1, name + " starts one native skip");
            ctx.Assert(trace.Vanilla > trace.Start, name + " starts before native morning");
            ctx.AssertEqual(trace.Target, expected, name + " applied target");
            ctx.AssertEqual(trace.Terminal, (double?)expected, name + " exact terminal write");
        }

        private static IEnumerator SleepLimit(TestContext ctx)
        {
            if (!QuietWorld(ctx)) yield break;
            using (var scope = Scope.Open(ctx))
            {
                scope.Add("world time and sleep", new WorldRestore());
                var player = ArmPlayer(ctx, scope);
                if (player == null) yield break;
                SetNight();
                yield return Waits.Until(ctx, EnvMan.IsNight, 5f, "native environment reports night");
                if (ctx.Failed) yield break;

                var trace = Trace(ctx, scope);
                if (trace == null) yield break;
                trace.StartWithCorrection = true;
                int calls = 0;
                double rawStart = double.NaN;
                scope.Add("quarter-night limit", SleepSkip.Limit(Owner("quarter"), now =>
                {
                    calls++;
                    rawStart = now;
                    return Quarter(trace, now);
                }));
                player.Set(ZDOVars.s_inBed, true);
                yield return Waits.Until(ctx, () => trace.Terminal.HasValue && trace.Wakes > 0, 20f,
                    "bed skip reaches a terminal write and the player receives SleepStop");
                player.Set(ZDOVars.s_inBed, false);
                AssertTarget(ctx, trace, Quarter(trace, trace.Start), "host bed sleep");
                ctx.AssertEqual(trace.PostfixTarget, Quarter(trace, trace.Start), "host postfix applied L synchronously");
                ctx.AssertEqual(calls, 1, "one limit callback");
                ctx.Assert(trace.PublishedStart > trace.Start, "small correction separated published and raw time at skip start");
                ctx.AssertEqual(rawStart, trace.Start, "limit received the native raw start");
                ctx.Assert(trace.Active && trace.Ended && SleepSkip.Active == false && !ctx.Player.IsSleeping(),
                    "host Active rose and fell, and SleepStop woke the player");
                ctx.Assert(!trace.Decreased && !trace.MissingPublished, "published time was present and never decreased");
                ctx.Assert((Time.fixedDeltaTime * trace.Speed) < 5, "native skip steps are below the jump threshold");
                ctx.AssertEqual(trace.Jumps.Count, 0, "zero host jumps");
                LogTiming(ctx, ZNet.instance);
            }
        }

        private static IEnumerator SleepEdges(TestContext ctx)
        {
            if (!QuietWorld(ctx)) yield break;

            using (var scope = Scope.Open(ctx))
            {
                scope.Add("world time and sleep", new WorldRestore());
                SetNight();
                var trace = Trace(ctx, scope);
                if (trace == null) yield break;
                scope.Add("past bound", SleepSkip.Limit(Owner("past"), now => now - 100));
                double start = ZNet.instance.GetTimeSeconds();
                EnvMan.instance.SkipToMorning(); // EnvMan.cs:990-1001.
                yield return Waits.Until(ctx, () => trace.Terminal.HasValue, 5f, "past bound ended the skip");
                ctx.AssertEqual(trace.Steps, 1, "past bound completed on the next skip step");
                ctx.Assert(trace.Terminal is double end && Math.Abs(end - start) <= Time.fixedDeltaTime,
                    "past bound ends within one fixed step of raw start");
                ctx.AssertEqual(trace.Starts, 1, "past bound ran a native skip");
            }

            if (ctx.Failed) yield break;
            using (var scope = Scope.Open(ctx))
            {
                scope.Add("world time and sleep", new WorldRestore());
                SetNight();
                var logs = LogCapture.VolundProblems(scope);
                int throws = 0;
                scope.Add("throwing limit", SleepSkip.Limit(Owner("throwing"), _ =>
                {
                    throws++;
                    throw new InvalidOperationException("scenario limit exception");
                }));

                foreach (double invalid in new[] { double.NegativeInfinity, double.NaN })
                {
                    using (var attempt = Scope.Open(ctx))
                    {
                        attempt.Add("cancel native skip", new WorldRestore());
                        var trace = Trace(ctx, attempt);
                        if (trace == null) yield break;
                        int calls = 0;
                        attempt.Add("non-finite limit", SleepSkip.Limit(Owner("nonfinite"), _ =>
                        {
                            calls++;
                            return invalid;
                        }));
                        EnvMan.instance.SkipToMorning(); // EnvMan.cs:990-1001.
                        ctx.AssertEqual(trace.Starts, 1, "native skip ran for " + invalid);
                        ctx.AssertEqual(calls, 1, "called the non-finite limit for " + invalid);
                        ctx.AssertEqual(trace.PostfixTarget, trace.Vanilla, "native target intact for " + invalid);
                        ctx.AssertEqual(throws, 1, "throwing limit removed before the next skip");
                    }
                }
                ctx.AssertEqual(logs.Lines.Count(line => line.Contains("Removed sleep limit")
                    && line.Contains("clock-throwing") && line.Contains("scenario limit exception")),
                    1, "throwing source logged exactly once");
            }

            if (ctx.Failed) yield break;
            using (var scope = Scope.Open(ctx))
            {
                scope.Add("world time and sleep", new WorldRestore());
                SetNight();
                var trace = Trace(ctx, scope);
                if (trace == null) yield break;
                var order = new List<string>();
                scope.Add("abstention", SleepSkip.Limit(Owner("abstain", 10), _ =>
                {
                    order.Add("abstain");
                    return null;
                }));
                scope.Add("bound", SleepSkip.Limit(Owner("ranked"), now =>
                {
                    order.Add("bound");
                    return Quarter(trace, now);
                }));
                EnvMan.instance.SkipToMorning(); // EnvMan.cs:990-1001.
                yield return Waits.Until(ctx, () => trace.Terminal.HasValue, 15f, "ranked bounds reached terminal write");
                AssertTarget(ctx, trace, Quarter(trace, trace.Start), "ranked limit after abstention");
                ctx.Assert(order.SequenceEqual(new[] { "abstain", "bound" }), "ranked abstention ran before the finite limit");
            }

            if (ctx.Failed) yield break;
            yield return ChannelSleep(ctx, shorten: false);
            if (ctx.Failed) yield break;
            yield return ChannelSleep(ctx, shorten: true);
        }

        private static IEnumerator ChannelSleep(TestContext ctx, bool shorten)
        {
            using (var scope = Scope.Open(ctx))
            {
                scope.Add("world time and sleep", new WorldRestore());
                SetNight();
                var trace = Trace(ctx, scope);
                if (trace == null) yield break;
                if (shorten)
                {
                    // EnvMan.cs:976-981. A later postfix shortens the pending target while the channel callback is active.
                    if (!Probe(ctx, scope, "shortening postfix", p => p.Patch(typeof(EnvMan), "SkipToMorning",
                            postfix: nameof(ShortenAfterVolund), priority: Priority.Last, after: VolundPatches)))
                        yield break;
                    trace.AfterVolund = env => Target.SetValue(env, trace.Start + (trace.Vanilla - trace.Start) / 8);
                }
                int calls = 0;
                scope.Add("deferred limit", SleepSkip.Limit(Owner("deferred"), now =>
                {
                    calls++;
                    return Quarter(trace, now);
                }));
                int delivered = 0;
                var channel = scope.Add("sleep channel", Channels.Open(Owner("channel"), 1, _ =>
                {
                    delivered++;
                    EnvMan.instance.SkipToMorning(); // EnvMan.cs:990-1001.
                }));
                ctx.AssertEqual(channel.ToServer(new byte[] { 1 }), SendResult.Queued, "host channel queued one delivery");
                if (ctx.Failed) yield break;
                yield return Waits.Until(ctx, () => trace.Terminal.HasValue, 15f, "channel handler's skip reached the terminal write");
                ctx.AssertEqual(delivered, 1, "one channel callback started the skip");
                ctx.AssertEqual(calls, 1, "deferred limit ran once");
                double expected = shorten ? trace.Start + (trace.Vanilla - trace.Start) / 8 : Quarter(trace, trace.Start);
                AssertTarget(ctx, trace, expected, shorten ? "preserved shorter target" : "channel limit");
            }
        }

        private sealed class ServerRun : IDisposable
        {
            internal readonly long Sender;
            internal readonly double Deadline;
            internal readonly WorldRestore World;
            internal readonly ZNet Net = ZNet.instance;
            internal readonly List<(int Frame, double Old, double New)> Jumps = new List<(int, double, double)>();
            internal SleepTrace Bed;
            internal IDisposable Limit, Probes;
            internal bool Subscribed;
            internal long SetCursor;
            internal int Calls;
            internal bool SawCommand;
            internal bool WatchWrites, InsideCommand, CommandWasCheat;
            internal Terminal.ConsoleCommand ArmedCommand;
            internal List<string> AdminList;
            internal string AdminId;
            internal int CommandFrame;
            internal double CommandDelta, CommandDeadline;

            internal ServerRun(long sender, bool bed)
            {
                Sender = sender;
                Deadline = Time.realtimeSinceStartupAsDouble + (bed ? 85 : 175);
                if (bed) World = new WorldRestore();
            }

            internal void RestoreCommand()
            {
                if (InsideCommand && ArmedCommand != null) ArmedCommand.IsCheat = CommandWasCheat;
                InsideCommand = false;
                WatchWrites = false;
                if (AdminId != null) AdminList.Remove(AdminId);
                AdminId = null;
            }

            private void End()
            {
                try { Limit?.Dispose(); }
                finally
                {
                    if (Subscribed) WorldClock.Jumped -= ServerRunJump;
                    try { Probes?.Dispose(); }
                    catch (Exception e) { ScenarioPlugin.Log?.LogError("clock fixture probes could not be removed: " + e); }
                    s_sleep = null;
                    try { RestoreCommand(); }
                    finally
                    {
                        World?.Dispose();
                        // Terminal.cs:984-991 advances the clock additively. Keep elapsed time when undoing the command.
                        if (SawCommand && Net && Net == ZNet.instance) Net.SetNetTime(Net.GetTimeSeconds() - CommandDelta);
                    }
                }
            }

            public void Dispose()
            {
                if (s_run != this) return;
                s_run = null;
                End();
            }
        }

        private static void BeforeRemoteCommand(ZRpc __0, string __1, out bool __state)
        {
            var run = s_run;
            __state = run != null && run.WatchWrites && __1 == "skiptime 240"
                && ZNet.instance.GetPeer(run.Sender)?.m_rpc == __0;
            if (!__state) return;
            // Server Terminal.cs:181-185, 2850-2861. Exercise command behavior without changing world cheat state.
            run.CommandWasCheat = run.ArmedCommand.IsCheat;
            run.ArmedCommand.IsCheat = false;
            run.InsideCommand = true;
            run.SetCursor = LastSeq(TimeObservations.WorldTimeWrites());
        }

        private static void AfterRemoteCommand(bool __state)
        {
            var run = s_run;
            if (!__state || run == null) return;
            // Terminal.cs:984-991 and ZNet.cs:2798-2801: the command's write is a ZNet.SetNetTime call, which the harness
            // records ("set", the clock in its outermost prefix and innermost postfix). The first made inside this command.
            if (run.InsideCommand && run.WatchWrites)
            {
                int generation = TimeObservations.CurrentGeneration;
                foreach (var write in TimeObservations.WorldTimeWrites())
                {
                    if (write.Seq <= run.SetCursor || write.Source != "set" || write.Generation != generation) continue;
                    run.SawCommand = true;
                    run.CommandFrame = write.FirstFrame;
                    run.CommandDelta = write.After - write.Before;
                    break;
                }
            }
            run.RestoreCommand();
        }

        private static long LastSeq(TimeObservations.TimeWrite[] writes) => writes.Length == 0 ? 0 : writes.Max(w => w.Seq);

        private static Terminal.ConsoleCommand Command(string name) =>
            ((Dictionary<string, Terminal.ConsoleCommand>)Commands.GetValue(null))[name];

        private static string Answer(long sender, string[] args, ServerAnswer answer)
        {
            if (args.Length != 1) return "expected one clock operation";
            var net = ZNet.instance;
            if (!net || !net.IsDedicated() || !HarnessMode.ServerSession) return "expected a dedicated test server";
            switch (args[0])
            {
                case "identity":
                    // Server ZNet.cs:2052-2055 reads the server's native world.
                    var world = net.GetWorld();
                    if (world == null || EnvMan.instance == null) return "native world or environment unavailable";
                    answer.Put("seed", world.m_seed).Put("uid", world.m_uid).Put("day", WorldClock.DayLength)
                        .Put("nativeDay", EnvMan.instance.m_dayLengthSec).Put("timing", Timing(net));
                    return null;
                case "boot":
                    var sample = s_boot;
                    var boot = sample?.Net == net ? sample.Empty : null;
                    if (boot == null || sample.FileSeed == null || sample.FileUid == null)
                        return "missing a pre-client sample of the loaded dedicated world";
                    answer.Put("samples", sample.Samples).Put("status", sample.Status.ToString())
                        .Put("fault", sample.Fault).Put("ready", boot.Ready).Put("moved", sample.Moved)
                        .Put("seed", (long?)boot.Seed).Put("uid", boot.Uid)
                        .Put("fileSeed", sample.FileSeed.Value).Put("fileUid", sample.FileUid.Value)
                        .Put("timing", sample.Timing);
                    return null;
                case "bed":
                case "corrections":
                    if (s_run != null || EnvMan.instance == null || EnvMan.instance.IsTimeSkipping()
                        || Read<bool>(Sleeping, ValheimGame.instance) || net.GetPeerConnections() != 1)
                        return "clock fixture requires one peer and an idle environment";
                    return StartServerRun(sender, args[0], answer);
            }

            var run = s_run;
            if (run == null || run.Sender != sender) return "no clock fixture for this peer";
            switch (args[0])
            {
                case "state":
                    var trace = s_sleep;
                    answer.Put("calls", run.Calls).Put("jumps", FormatJumps(run.Jumps.Select(j => (j.Old, j.New))))
                        .Put("timing", Timing(net));
                    if (trace != null)
                    {
                        answer.Put("started", trace.Starts > 0).Put("active", trace.Active).Put("ended", trace.Ended)
                            .Put("start", trace.Start).Put("vanilla", trace.Vanilla).Put("target", trace.PostfixTarget)
                            .Put("terminal", trace.Terminal).Put("wakes", trace.Wakes)
                            .Put("firstSent", trace.FirstSent).Put("firstSendDelay", trace.FirstSendDelay)
                            .Put("terminalAge", Time.realtimeSinceStartupAsDouble - trace.EndAt)
                            .Put("step", trace.Speed * Time.fixedDeltaTime)
                            .Put("frameCap", Time.maximumDeltaTime);
                    }
                    return null;
                case "console":
                    if (run.Bed?.Terminal == null || run.Bed.Wakes == 0)
                        return "the bed skip must wake before console sleep";
                    run.Jumps.Clear();
                    s_sleep = new SleepTrace();
                    // The harness's RunConsoleCommand belongs to a scenario's context, on a client: the dedicated server runs
                    // the game's own console. Server Terminal.cs:805-808 invokes SkipToMorning from this command.
                    var sleep = Command("sleep");
                    bool wasCheat = sleep.IsCheat;
                    try
                    {
                        sleep.IsCheat = false;
                        global::Console.instance.TryRunCommand("sleep", skipAllowedCheck: true);
                    }
                    finally { sleep.IsCheat = wasCheat; }
                    return s_sleep.Starts == 1 ? null : "native console sleep did not start a skip";
                case "arm-command":
                    if (run.Bed != null || run.WatchWrites) return "remote command fixture is not idle";
                    var peer = net.GetPeer(sender);
                    if (peer == null) return "missing the native remote command sender";
                    run.ArmedCommand = Command("skiptime");
                    string host = peer.m_socket.GetHostName();
                    if (!net.IsAdmin(host))
                    {
                        // Server ZNet.cs:356-370, 1326-1339, 2678-2681, 3061-3069 and SyncedList.cs:33-37.
                        // Temporarily admit only the test peer in memory. The native RPC still checks the admin list.
                        run.AdminList = net.GetAdminList();
                        if (run.AdminList.Contains(host)) return "native admin check did not recognize an existing peer entry";
                        run.AdminList.Add(host);
                        run.AdminId = host;
                        if (!net.IsAdmin(host))
                        {
                            run.RestoreCommand();
                            return "native admin check did not recognize the test peer's temporary entry";
                        }
                    }
                    run.CommandDeadline = Time.realtimeSinceStartupAsDouble + 10;
                    run.WatchWrites = true;
                    run.Jumps.Clear();
                    return null;
                case "command":
                    answer.Put("wrote", run.SawCommand).Put("delta", run.CommandDelta).Put("frame", run.CommandFrame)
                        .Put("jumps", FormatJumps(run.Jumps.Select(j => (j.Old, j.New))))
                        .Put("jumpFrame", run.Jumps.Count == 1 ? run.Jumps[0].Frame : -1);
                    return null;
                default:
                    return "unknown clock operation";
            }
        }

        private static string StartServerRun(long sender, string operation, ServerAnswer answer)
        {
            var run = new ServerRun(sender, operation == "bed");
            s_run = run;
            try
            {
                // This fixture's own probes, removed with it (ServerRun.End): the sleep probes for a bed run, the remote
                // command's window for the corrections run.
                try
                {
                    run.Probes = operation == "bed"
                        ? Patches.Install("server sleep", SleepProbes)
                        : Patches.Install("server command", p => p.Patch(typeof(ZNet), "RPC_RemoteCommand",
                            nameof(BeforeRemoteCommand), finalizer: nameof(AfterRemoteCommand)));
                }
                catch (Exception e)
                {
                    run.Dispose();
                    return "native clock probes could not be installed: " + e;
                }
                WorldClock.Jumped += ServerRunJump;
                run.Subscribed = true;
                if (operation == "bed")
                {
                    SetNight();
                    s_sleep = run.Bed = new SleepTrace();
                    run.Limit = SleepSkip.Limit(Owner("server"), now =>
                    {
                        run.Calls++;
                        return Quarter(s_sleep, now);
                    });
                }
                answer.Put("id", ServerFixtures.Hold("clock world and registrations", run));
                return null;
            }
            catch
            {
                run.Dispose();
                throw;
            }
        }

        private static string FormatJumps(IEnumerable<(double Old, double New)> jumps) =>
            string.Join(",", jumps.Select(j => Observe.Text(j.Old) + ">" + Observe.Text(j.New)));

        private static double[] JumpSizes(TestContext ctx, string encoded)
        {
            if (string.IsNullOrEmpty(encoded)) return Array.Empty<double>();
            var result = new List<double>();
            foreach (var entry in encoded.Split(','))
            {
                string[] pair = entry.Split('>');
                if (pair.Length == 2 && double.TryParse(pair[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var old)
                    && double.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var next))
                    result.Add(next - old);
                else ctx.Fail("unreadable server jump " + entry);
            }
            return result.ToArray();
        }

        private static void LogJumps(TestContext ctx, string phase, ServerReply reply, IEnumerable<(double Old, double New)> client)
        {
            string server = reply.Text("jumps");
            ctx.Log($"{phase} server jumps [{server}], sizes [{string.Join(", ", JumpSizes(ctx, server).Select(Observe.Text))}]");
            ctx.Log($"{phase} client jumps [{FormatJumps(client)}], sizes [{string.Join(", ", client.Select(j => Observe.Text(j.New - j.Old)))}]");
        }

        private static void LogTiming(TestContext ctx, ZNet net) => ctx.Log(Timing(net));

        private static string Timing(ZNet net) =>
            $"fixed step {Time.fixedDeltaTime:R} s, sampled FPS {1 / Time.unscaledDeltaTime:R}, RTT {Rtt(net):R} s, day {EnvMan.instance.m_dayLengthSec} s";

        private static IEnumerator ServerSleepLimit(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                // The client's bed signals (Game.cs:985-1012) and the test wake's save and snow, suppressed.
                if (!Probe(ctx, scope, "client sleep", p => p
                        .Patch(typeof(ValheimGame), "SleepStart", postfix: nameof(OnBedStart))
                        .Patch(typeof(ValheimGame), "SleepStop", nameof(BeforeWake), nameof(AfterWake))
                        .Patch(typeof(WearNTear), nameof(WearNTear.OnSleep), prefix: nameof(AllowSleepSnow))))
                    yield break;
                var player = ArmPlayer(ctx, scope);
                if (player == null) yield break;
                var corrections = WatchCorrections(ctx, scope);
                if (corrections == null) yield break;
                var jumps = new List<(double Old, double New)>();
                Action<(double Old, double New)> count = jump => jumps.Add(jump);
                scope.Subscribe("client jumps", () => WorldClock.Jumped += count, () => WorldClock.Jumped -= count);
                int clientCalls = 0;
                scope.Add("client limit", SleepSkip.Limit(Owner("client"), now =>
                {
                    clientCalls++;
                    return now;
                }));

                ServerReply reply = null;
                yield return s_server.Ask(ctx, new[] { "bed" }, r => reply = r);
                if (reply == null) yield break;
                string id = reply.Text("id");
                // Wait for the fixture's correction before entering bed so its setup jump is outside the bed sample.
                int setupCorrections = corrections.Count;
                yield return Waits.Until(ctx, () => corrections.Count > setupCorrections, 5f, "server's staged night arrived");
                if (ctx.Failed) yield break;
                jumps.Clear();
                corrections.Clear();

                int starts = s_clientStarts;
                int wakes = s_clientWakes;
                player.Set(ZDOVars.s_inBed, true);
                yield return Waits.Until(ctx, () => SleepSkip.Active == true, 20f, "client bed sleep became Active");
                if (ctx.Failed) yield break;
                yield return Waits.Until(ctx, () => s_clientWakes > wakes && SleepSkip.Active == false, 20f,
                    "client received SleepStop and Active fell");
                player.Set(ZDOVars.s_inBed, false);
                if (ctx.Failed) yield break;
                ctx.AssertEqual(s_clientStarts, starts + 1, "client received one SleepStart");

                double requestAt = 0;
                yield return Poll(ctx, "state", r => r.Double("firstSent") > 0 && r.Long("wakes") > 0,
                    10f, "exact server terminal write and first subsequent time send", r => reply = r,
                    sentAt => requestAt = sentAt);
                if (ctx.Failed || reply == null) yield break;
                double? start = reply.Double("start");
                double? vanilla = reply.Double("vanilla");
                double? expected = start + (vanilla - start) / 4;
                ctx.Assert(start.HasValue && vanilla > start && expected.HasValue, "server captured a forward native bed skip");
                ctx.AssertEqual(reply.Double("target"), expected, "server postfix applied L");
                ctx.AssertEqual(reply.Double("terminal"), expected, "server bed skip wrote exactly L");
                ctx.Assert(reply.Bool("active") == true && reply.Bool("ended") == true, "server Active rose then fell");
                ctx.AssertEqual(reply.Long("calls"), (long?)1, "server evaluated its bed limit once");
                ctx.Assert(reply.Double("step") < 5, "server skip steps are below the jump threshold");

                double? sent = reply.Double("firstSent");
                yield return Waits.Until(ctx, () => corrections.Any(c => c.Sent == sent), 5f,
                    "client received the first post-terminal server time payload");
                if (ctx.Failed) yield break;
                var arrival = corrections.First(c => c.Sent == sent);
                // ZNet.cs:1555-1563: the send timer sums frame times, so a send can come one server frame after two
                // seconds. Time.maximumDeltaTime bounds one frame's dt.
                double window = 2 + (reply.Double("frameCap") ?? 0) + arrival.Rtt;
                ctx.Assert(arrival.Raw >= expected && arrival.Raw <= expected + window,
                    "client raw time at the post-skip correction was in [L, L + 2 s + one server frame + RTT]");
                // The state query could only have reached the server at or after requestAt. Its reported
                // terminal age bounds the arrival interval without assuming the processes share a clock.
                double? ageUpperBound = reply.Double("terminalAge") + arrival.At - requestAt;
                bool withinDeadline = ageUpperBound <= window || reply.Double("firstSendDelay") + arrival.Rtt <= window;
                ctx.Assert(!ZNet.instance.HasBadConnection() && withinDeadline,
                    $"native arrival within {window:R} s on a healthy link, query upper bound {ageUpperBound:R} s");
                var serverJumps = JumpSizes(ctx, reply.Text("jumps"));
                LogJumps(ctx, "bed", reply, jumps);
                ctx.AssertEqual(serverJumps.Length, 0, "zero server bed jumps");
                ctx.Assert(jumps.Any(j => j.New - j.Old > 5), "client saw a forward bed jump over five seconds");
                ctx.AssertEqual(clientCalls, 0, "client limit never ran during bed sleep");
                LogTiming(ctx, ZNet.instance);
                ctx.Log("server " + reply.Text("timing"));
                if (ctx.Failed) yield break;

                starts = s_clientStarts;
                wakes = s_clientWakes;
                jumps.Clear();
                bool clientActive = false;
                Action observe = () => clientActive |= SleepSkip.Active == true;
                s_observeClientSleep = observe;
                scope.Undo("console sleep observer", () => s_observeClientSleep = null);
                yield return s_server.Ask(ctx, new[] { "console" }, _ => { });
                if (ctx.Failed) yield break;
                yield return Poll(ctx, "state", r => r.Double("firstSent") > 0, 15f,
                    "console skip completed and the server sent its next correction", r => reply = r);
                if (ctx.Failed || reply == null) yield break;
                sent = reply.Double("firstSent");
                yield return Waits.Until(ctx, () => corrections.Any(c => c.Sent == sent), 5f,
                    "client received the first post-console time payload");
                ctx.Assert(reply.Bool("active") == true && reply.Bool("ended") == true,
                    "native console command ran a server skip");
                ctx.Assert(!clientActive && SleepSkip.Active == false && s_clientStarts == starts && s_clientWakes == wakes,
                    "console sleep produced no client bed signal");
                ctx.AssertEqual(clientCalls, 0, "client limit never ran during console sleep");
                LogJumps(ctx, "console", reply, jumps);
                yield return ServerFixtures.Release(ctx, id);
            }
        }

        private static Action s_observeClientSleep;

        /// <summary>
        /// Every native correction from now until the scope closes, one sample each: the harness merges consecutive
        /// corrections into one record and holds no Volund reading.
        /// </summary>
        private static List<Correction> WatchCorrections(TestContext ctx, Scope scope)
        {
            if (!Probe(ctx, scope, "corrections",
                    p => p.Patch(typeof(ZNet), "RPC_NetTime", nameof(BeforeCorrection), nameof(AfterCorrection))))
                return null;
            var corrections = new List<Correction>();
            s_corrections = corrections;
            scope.Undo("native correction probe", () => s_corrections = null);
            return corrections;
        }

        private static IEnumerator Poll(TestContext ctx, string operation, Func<ServerReply, bool> done,
            float timeout, string what, Action<ServerReply> got, Action<double> requestedAt = null)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + timeout;
            do
            {
                ServerReply reply = null;
                double sentAt = Time.realtimeSinceStartupAsDouble;
                yield return s_server.Ask(ctx, new[] { operation }, r => reply = r, timeout);
                if (reply == null || ctx.Failed) yield break;
                if (done(reply))
                {
                    requestedAt?.Invoke(sentAt);
                    got(reply);
                    yield break;
                }
                yield return null;
            } while (Time.realtimeSinceStartupAsDouble < deadline);
            ctx.Fail("timed out waiting for " + what);
        }

        private static IEnumerator Corrections(TestContext ctx)
        {
            using (var scope = Scope.Open(ctx))
            {
                ServerReply reply = null;
                yield return s_server.Ask(ctx, new[] { "corrections" }, r => reply = r);
                if (reply == null) yield break;
                string id = reply.Text("id");
                var corrections = WatchCorrections(ctx, scope);
                if (corrections == null) yield break;
                var jumps = new List<(double Old, double New)>();
                Action<(double Old, double New)> count = jump => jumps.Add(jump);
                scope.Subscribe("client jumps", () => WorldClock.Jumped += count, () => WorldClock.Jumped -= count);

                LogTiming(ctx, ZNet.instance);
                ctx.Assert(!ZNet.instance.HasBadConnection(), "idle window starts on a healthy link");
                double until = Time.realtimeSinceStartupAsDouble + 120;
                while (Time.realtimeSinceStartupAsDouble < until) yield return null;
                var idle = corrections.Where(c => c.At <= until).ToArray();
                ctx.Assert(idle.Length > 0, "observed native corrections during the 120-second idle window");
                foreach (var sample in idle)
                {
                    double delta = sample.Sent - sample.Before;
                    if (Math.Abs(delta) >= 1)
                        ctx.Log($"idle correction {delta:R} s at {sample.At:R}, RTT {sample.Rtt:R} s");
                }
                ctx.Assert(!ZNet.instance.HasBadConnection(), "idle window ended on a healthy link");
                ctx.Assert(idle.All(c => Math.Abs(c.Sent - c.Before) < 1), "every idle correction was below one second");
                ctx.AssertEqual(jumps.Count, 0, "zero client jump notifications during idle");
                yield return s_server.Ask(ctx, new[] { "state" }, r => reply = r);
                if (ctx.Failed) yield break;
                ctx.AssertEqual(JumpSizes(ctx, reply.Text("jumps")).Length, 0, "zero server jump notifications during idle");
                ctx.Log("server " + reply.Text("timing"));
                if (ctx.Failed) yield break;

                yield return s_server.Ask(ctx, new[] { "arm-command" }, _ => { });
                if (ctx.Failed) yield break;
                corrections.Clear();
                // ZNet.cs:3137-3164 sends native RPC_RemoteCommand. The harness's RunConsoleCommand runs a command in this
                // process and refuses one the server decides, so the game's own remote command is sent directly.
                ZNet.instance.RemoteCommand("skiptime 240");
                yield return Poll(ctx, "command", r => r.Bool("wrote") == true && r.Long("jumpFrame") >= 0,
                    10f, "remote skiptime write and server jump", r => reply = r);
                if (ctx.Failed) yield break;

                ctx.AssertEqual(reply.Double("delta"), (double?)240, "native remote skiptime write advanced exactly 240 s");
                var serverJumps = JumpSizes(ctx, reply.Text("jumps"));
                ctx.Assert(serverJumps.SequenceEqual(new[] { 240.0 }), "exactly one server jump of 240 s");
                ctx.Assert(reply.Long("jumpFrame") - reply.Long("frame") is long frames && frames >= 0 && frames <= 1,
                    "server jump delivered within one frame of the native write");

                yield return Waits.Until(ctx, () => corrections.Any(c => c.Sent - c.Before > 5), 8f,
                    "native correction carrying the remote skip");
                if (ctx.Failed) yield break;
                int skip = corrections.FindIndex(c => c.Sent - c.Before > 5);
                yield return Waits.Until(ctx, () => corrections.Count > skip + 1, 8f,
                    "ordinary correction following the remote skip");
                ctx.Assert(jumps.Count == 1 && jumps[0].New - jumps[0].Old >= 238 && jumps[0].New - jumps[0].Old <= 242,
                    "exactly one client jump in [238, 242] seconds");
                LogJumps(ctx, "skiptime", reply, jumps);
                yield return ServerFixtures.Release(ctx, id);
            }
        }
    }
}
