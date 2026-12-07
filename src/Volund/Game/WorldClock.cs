using System;
using System.Reflection;
using HarmonyLib;
using Volund.Control;
using Volund.Net;
using Volund.Registry;
using Volund.Registry.Dependencies;
using D = Volund.Registry.Dependencies.ClockDependencies;

namespace Volund
{
    /// <summary>Game-thread clock readings. Each nullable value is absent until its source is ready.</summary>
    public static class WorldClock
    {
        /// <summary>World seconds with small backward corrections absorbed.</summary>
        public static double? Now => Game.ClockDriver.Read.Now;
        /// <summary>World seconds including every observed correction.</summary>
        public static double? RawNow => Game.ClockDriver.Read.RawNow;
        /// <summary>Seconds per day on the live local environment.</summary>
        public static long? DayLength => Game.ClockDriver.Read.DayLength;
        /// <summary>Seed for the current admitted world.</summary>
        public static int? Seed => Game.ClockDriver.Read.Seed;
        /// <summary>UID for the current admitted world.</summary>
        public static long? WorldUid => Game.ClockDriver.Read.WorldUid;
        /// <summary>Time and identity are present and the live day length is positive.</summary>
        public static bool Ready => Game.ClockDriver.Read.Ready;
        /// <summary>Changes to combined readiness, with the new value. Delivered on the next Volund update to the handlers
        /// subscribed when the change happened; nothing is replayed on subscribe, so read <see cref="Ready"/> for the
        /// current state.</summary>
        public static event Action<bool> ReadyChanged
        {
            add => Game.ClockDriver.State.Readiness.Add(value);
            remove => Game.ClockDriver.State.Readiness.Remove(value);
        }
        /// <summary>Raised when the time moves back by at least five seconds from the published time, or forward by more than
        /// five seconds from the previous reading. Gives the published time before and after. Delivered on the next Volund
        /// update to the handlers subscribed when the jump happened; nothing is replayed on subscribe.</summary>
        public static event Action<(double Old, double New)> Jumped
        {
            add => Game.ClockDriver.State.Jumps.Add(value);
            remove => Game.ClockDriver.State.Jumps.Remove(value);
        }
    }

    /// <summary>Server-side limits on a sleep skip.</summary>
    public static class SleepSkip
    {
        /// <summary>Server skip flag, or the client's local bed-sleep flag. Null when its source is absent.</summary>
        public static bool? Active => Game.ClockDriver.ReadSkip();

        /// <summary>Register a limit on sleep skips. Only the server applies limits; one registered on a client never runs.
        /// When a skip starts, the limit receives the raw world time and returns the latest target it permits, or null to
        /// abstain. The earliest finite answer wins, and no answer moves the target before the skip's start. A limit that
        /// throws is removed. A second limit with the same owner is ignored with a warning. Throws while the world-clock
        /// service is unavailable.</summary>
        public static IDisposable Limit(Source owner, Func<double, double?> latestTarget)
        {
            Api.Require(ServiceNames.WorldClock);
            return Game.ClockDriver.Limits.Add(owner, latestTarget);
        }
    }
}

namespace Volund.Game
{
    internal static class ClockDriver
    {
        internal static ClockState State = new ClockState(Callbacks.Guard, VolundPlugin.Warn);
        internal static SkipLimits Limits = new SkipLimits(Callbacks.Guard, VolundPlugin.Warn);
        private static readonly GameStaticGetter<EnvMan> Env = Bind.StaticGetter<EnvMan>(DiagnosticsDependencies.EnvInstance);
        private static readonly GameField<EnvMan, long> Day = Bind.Field<EnvMan, long>(D.Day);
        private static readonly GameField<EnvMan, double> Target = Bind.Field<EnvMan, double>(D.Target);
        private static readonly GameStaticGetter<ZNet> Net = Bind.StaticGetter<ZNet>(PresentationDependencies.Net);
        private static readonly GameMethod<Func<ZNet, double>> Time = Bind.Method<Func<ZNet, double>>(PresentationDependencies.Time);
        private static readonly GameMethod<Func<ZNet, bool>> Server = Bind.Method<Func<ZNet, bool>>(NetDependencies.Server);
        private static readonly GameMethod<Func<ZNet, ZNetPeer>> Peer = Bind.Method<Func<ZNet, ZNetPeer>>(BodyDependencies.ServerPeer);
        private static readonly GameAccessor<ZNet, bool> Stopped = Bind.Accessor<ZNet, bool>(D.Stopped);
        private static readonly GameStaticField<bool> LoadError = Bind.StaticField<bool>(D.LoadError);
        private static readonly GameStaticField<World> World = Bind.StaticField<World>(D.World);
        private static readonly GameField<World, int> Seed = Bind.Field<World, int>(D.Seed);
        private static readonly GameField<World, long> Uid = Bind.Field<World, long>(D.Uid);
        private static ZNet loadedServer;
        private static object session;
        private static long skipNumber;
        private static readonly GameMethod<Func<EnvMan, bool>> Skipping = Bind.Method<Func<EnvMan, bool>>(D.Skipping);
        private static readonly GameStaticField<Player> LocalPlayer = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private static readonly GameMethod<Func<Player, bool>> Sleeping = Bind.Method<Func<Player, bool>>(MotionDependencies.PlayerIsSleeping);

        internal static bool? ReadSkip() => ServiceGate.Run<bool?>(ServiceNames.WorldClock, "reading sleep state", () =>
        {
            var net = Net.Get();
            if (net == null || Stopped.Get(net)) return null;
            if (Server.Call(net))
            {
                if (D.Skipping.Resolved == null) return null;
                var env = Env.Get();
                return env == null ? null : Skipping.Call(env);
            }
            if (MotionDependencies.LocalPlayer.Resolved == null || MotionDependencies.PlayerIsSleeping.Resolved == null) return null;
            var player = LocalPlayer.Get();
            return Peer.Call(net) == null || player == null ? null : Sleeping.Call(player);
        }, null);

        internal static ClockState Read { get { Refresh(); return State; } }

        internal static void Install()
        {
            var service = ServiceCatalog.WorldClock;
            MethodInfo Patch(string name) => typeof(ClockDriver).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
            Hooks.Postfix(service, D.Load, Patch(nameof(Loaded)));
            foreach (var write in new[] { D.SetTime, D.ReceivedTime })
            {
                Hooks.Prefix(service, write, Patch(nameof(Refresh)), Priority.First);
                Hooks.Postfix(service, write, Patch(nameof(Refresh)), Priority.Last);
            }
            Hooks.Postfix(service, D.Morning, Patch(nameof(Clamp)), Priority.Last);
        }

        private static void Loaded(ZNet __instance) => loadedServer = __instance;

        internal static void Refresh()
        {
            if (!ServiceGate.TryRun(ServiceNames.WorldClock, "reading world clock", Sample))
                State.Observe(null, null, null, null);
        }

        internal static void Update()
        {
            Refresh();
            State.Deliver();
        }

        private static void Sample()
        {
            var env = Env.Get();
            long? day = env == null ? null : Day.Get(env);
            var net = Net.Get();
            object current = null;
            if (net != null && !Stopped.Get(net))
            {
                if (Server.Call(net))
                {
                    if (ReferenceEquals(net, loadedServer) && !LoadError.Get()) current = net;
                }
                else
                {
                    current = Peer.Call(net);
                }
            }
            if (!ReferenceEquals(session, current))
            {
                session = current;
                State.Observe(null, null, null, day);
            }
            var world = current == null ? null : World.Get();
            if (world == null) State.Observe(null, null, null, day);
            else State.Observe(Time.Call(net), Seed.Get(world), Uid.Get(world), day);
        }

        private static void Clamp(EnvMan __instance) => ServiceGate.TryRun(ServiceNames.WorldClock, "limiting sleep", () =>
        {
            var net = Net.Get();
            if (net == null || !Server.Call(net) || Stopped.Get(net)) return;
            double target = Target.Get(__instance);
            long number = ++skipNumber;
            double start = Time.Call(net);
            if (!double.IsFinite(start) || !double.IsFinite(target))
            {
                VolundPlugin.Warn("Sleep limit could not be applied to a non-finite time or target.");
                return;
            }
            Limits.Request(start, target, result =>
            {
                if (!ServiceGate.TryRun(ServiceNames.WorldClock, "applying sleep limits", () =>
                {
                    if (number != skipNumber || net != Net.Get() || Stopped.Get(net) || __instance != Env.Get())
                    {
                        VolundPlugin.Warn("Sleep limit could not be applied after the skip or world changed.");
                        return;
                    }
                    if (result < target) Target.Set(__instance, Math.Min(Target.Get(__instance), result));
                })) VolundPlugin.Warn("Sleep limit could not be applied while world-clock was unavailable.");
            });
        });

        internal static void Stop()
        {
            session = null;
            loadedServer = null;
            State = new ClockState(Callbacks.Guard, VolundPlugin.Warn);
            Limits = new SkipLimits(Callbacks.Guard, VolundPlugin.Warn);
        }
    }
}
