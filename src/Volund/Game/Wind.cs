using System;
using HarmonyLib;
using UnityEngine;
using Volund.Control;
using Volund.Registry;
using Volund.Registry.Dependencies;

namespace Volund
{
    /// <summary>
    /// A wind field: the acceleration (m/s², world space) a source pushes <paramref name="player"/> with at
    /// <paramref name="position"/>. Zero where it does not blow (sheltered, calm). Called on the game thread, up to twice
    /// per physics tick for the local player (in the walking prefix, and in a controller's frame); keep it cheap and
    /// side-effect free. It runs as a Volund callback: it cannot claim motion or sample wind itself, and registration
    /// changes it makes apply when it returns.
    /// </summary>
    public delegate Vector3 WindSample(Player player, Vector3 position);

    /// <summary>
    /// How a walking player under the game's own movement responds to a wind source. On the ground the wind becomes a
    /// drift added where the game adds moving ground and knockback: <see cref="GroundSeconds"/> × the push, eased over
    /// <see cref="EaseSeconds"/>. In the air the body is also accelerated at the push, up to <see cref="AirSeconds"/> ×
    /// the push along it. Horizontal only. A crouching player feels <see cref="CrouchFactor"/> of it.
    /// </summary>
    public readonly struct WindResponse
    {
        /// <summary>Creates a response.</summary>
        public WindResponse(float groundSeconds, float airSeconds, float easeSeconds, float crouchFactor)
        {
            GroundSeconds = groundSeconds;
            AirSeconds = airSeconds;
            EaseSeconds = easeSeconds;
            CrouchFactor = crouchFactor;
        }

        /// <summary>Ground drift (m/s) per unit of push (m/s²).</summary>
        public float GroundSeconds { get; }

        /// <summary>Airborne speed along the push it accelerates a body up to, per unit of push.</summary>
        public float AirSeconds { get; }

        /// <summary>Time constant of the ground drift following changes in the push.</summary>
        public float EaseSeconds { get; }

        /// <summary>Share of the push a crouching player feels.</summary>
        public float CrouchFactor { get; }
    }

    /// <summary>A registered wind source. Dispose to remove it. Counters are for tests and diagnostics.</summary>
    public sealed class WindSource : IDisposable
    {
        internal WindSource(Source source, WindSample sample, WindResponse response, bool active)
        {
            Source = source;
            Sample = new Game.WindCallback(sample);
            Response = response;
            IsActive = active;
        }

        /// <summary>The registering source.</summary>
        public Source Source { get; }

        internal Game.WindCallback Sample { get; }
        internal WindResponse Response { get; }

        /// <summary>False when the wind service was unusable at registration, after disposal, or after its sample threw.</summary>
        public bool IsActive { get; internal set; }

        internal Player For;
        internal Vector3 Drift;

        /// <summary>The ground drift this source added on the latest walking tick (m/s).</summary>
        public Vector3 CurrentDrift => Drift;

        /// <summary>Walking ticks this source pushed a player on the ground.</summary>
        public int GroundTicks { get; internal set; }

        /// <summary>Walking ticks this source pushed an airborne body.</summary>
        public int AirTicks { get; internal set; }

        /// <summary>Removes the source; it stops pushing from the next tick.</summary>
        public void Dispose() => Game.WindDriver.Remove(this);
    }

    /// <summary>A per-player factor on one wind source (see <see cref="Wind.ScaleFor"/>). Dispose to remove it.</summary>
    public sealed class WindScale : IDisposable
    {
        internal WindScale(Control.WindFactors.Entry entry) => Entry = entry;

        internal Control.WindFactors.Entry Entry { get; }

        /// <summary>The factor applied.</summary>
        public float Factor => Entry.Factor;

        /// <summary>Removes the factor.</summary>
        public void Dispose() => Game.WindDriver.Unscale(this);
    }

    /// <summary>
    /// Additive wind on the local player. A source registers a field (<see cref="WindSample"/>) and how walking players
    /// respond to it. While the game's own walking runs (no controller, or a controller's Walk) Volund applies each
    /// source's response; while a controller drives the body the wind reaches it in <c>MotionFrame.Wind</c> (per source
    /// in <c>MotionFrame.WindAt</c>) and the controller integrates it. Sources are applied in rank order.
    /// </summary>
    public static class Wind
    {
        /// <summary>
        /// Registers a wind source. Returns an inactive handle (no exception) when the wind service is unusable; a
        /// duplicate GUID and name throws <see cref="ArgumentException"/>.
        /// </summary>
        public static WindSource Register(Source source, WindSample sample, WindResponse response) =>
            Game.WindDriver.Register(source, sample, response);

        /// <summary>
        /// Scales the wind source <paramref name="wind"/> (its GUID and name) by <paramref name="factor"/> for
        /// <paramref name="player"/> only, on both paths: the game's own walking and a controller's frame. Default 1;
        /// several registrations on the same pair multiply; disposing the handle restores the rest. Other sources and
        /// other players are untouched.
        /// </summary>
        public static WindScale ScaleFor(Source owner, Player player, Source wind, float factor) =>
            Game.WindDriver.Scale(owner, player, wind, factor);

        /// <summary>
        /// Sum of every active source at <paramref name="position"/> for <paramref name="player"/>, m/s² (no stance
        /// factor). Zero from inside a Volund callback (a wind sample cannot sample wind) and while Volund is unloading.
        /// </summary>
        public static Vector3 SampleAt(Player player, Vector3 position) => Game.WindDriver.SampleAt(player, position);
    }
}

namespace Volund.Game
{
    /// <summary>
    /// The wind service. Walking: an UpdateWalking prefix samples every source for the local player before the game's
    /// walking starts, each sample through its wrapper and followed by the decision (Volund open, the player still this
    /// machine's own); a failed decision refuses the walking update. The ApplyGroundForce postfix of the same tick then
    /// applies only what the prefix cached (no consumer code runs there). Frames: <see cref="Sample{TState}"/>, with the
    /// caller's decision after each source.
    /// </summary>
    internal static class WindDriver
    {
        private static readonly GameStaticField<Player> s_localPlayer = Bind.StaticField<Player>(MotionDependencies.LocalPlayer);
        private static readonly GameField<Character, Rigidbody> s_body = Bind.Field<Character, Rigidbody>(MotionDependencies.Body);
        private static readonly GameMethod<Func<Character, bool>> s_isOnGround = Bind.Method<Func<Character, bool>>(MotionDependencies.IsOnGround);
        private static readonly GameMethod<Func<Character, Vector3>> s_centerPoint = Bind.Method<Func<Character, Vector3>>(MotionDependencies.GetCenterPoint);
        private static readonly GameMethod<Func<Character, bool>> s_isTeleporting = Bind.Method<Func<Character, bool>>(MotionDependencies.IsTeleporting);
        private static readonly GameMethod<Func<Character, bool>> s_isAttached = Bind.Method<Func<Character, bool>>(MotionDependencies.IsAttached);
        private static readonly GameMethod<Func<Character, bool>> s_isCrouching = Bind.Method<Func<Character, bool>>(WindDependencies.IsCrouching);
        private static readonly GameMethod<Func<Character, bool>> s_inIntro = Bind.Method<Func<Character, bool>>(WindDependencies.InIntro);
        private static readonly GameAccessor<Rigidbody, Vector3> s_linearVelocity = Bind.Accessor<Rigidbody, Vector3>(MotionDependencies.LinearVelocity);

        private static readonly RankedSet<WindSource> s_sources = new RankedSet<WindSource>();
        private static volatile bool s_usable;
        private static bool s_installed;
        private static bool s_closed;
        private static Hook s_walkingHook, s_groundForceHook;

        private static CallbackGuard Guard => Callbacks.Guard;

        internal static void Install(bool headless)
        {
            s_closed = false;
            ServiceStates.Changed -= OnStatusChanged;
            ServiceStates.Changed += OnStatusChanged;
            s_usable = Api.IsUsable(ServiceNames.Wind);
            if (headless || !s_usable) return;
            // After the motion service's prefix (normal priority), so a tick it refused or drove is not sampled again.
            s_walkingHook = Hooks.Prefix(ServiceCatalog.Wind, MotionDependencies.UpdateWalking,
                AccessTools.Method(typeof(WindDriver), nameof(UpdateWalkingPrefix)), Priority.Low);
            s_groundForceHook = s_walkingHook == null ? null : Hooks.Postfix(ServiceCatalog.Wind, MotionDependencies.ApplyGroundForce,
                AccessTools.Method(typeof(WindDriver), nameof(ApplyGroundForcePostfix)));
            s_installed = s_walkingHook != null && s_groundForceHook != null;
            if (!s_installed)
            {
                s_walkingHook?.Dispose();
                s_walkingHook = null;
                if (Api.IsUsable(ServiceNames.Wind))
                    ServiceStates.Fault(ServiceNames.Wind, "installing the wind hooks", new InvalidOperationException("a hook could not be installed; see the warnings above"));
            }
        }

        private static void OnStatusChanged(ServiceStatus s)
        {
            if (s.Service == ServiceNames.Wind) s_usable = s.IsUsable;
        }

        internal static WindSource Register(Source source, WindSample sample, WindResponse response)
        {
            if (sample == null) throw new ArgumentNullException(nameof(sample));
            if (!source.IsValid) throw new ArgumentException("invalid source", nameof(source));
            bool active = s_usable && s_installed && !s_closed && !Guard.ShutdownPending;
            var handle = new WindSource(source, sample, response, active);
            if (!active) return handle;
            if (!Guard.InCallback)
            {
                if (!s_sources.Add(source, handle)) throw new ArgumentException($"A wind source {source} is already registered.", nameof(source));
                ResizeBuffer();
                VolundPlugin.LogInfo($"Volund wind: source {source} registered.");
                return handle;
            }
            // From inside a callback (another source's sample, a step): added when it returns, unless unloading by then.
            Guard.DeferRegistration(() =>
            {
                if (!handle.IsActive || s_closed) return;
                if (!s_sources.Add(source, handle))
                {
                    handle.IsActive = false;
                    VolundPlugin.Warn($"Volund wind: a wind source {source} is already registered; this one stays inactive.");
                    return;
                }
                ResizeBuffer();
                VolundPlugin.LogInfo($"Volund wind: source {source} registered.");
            }, () => handle.IsActive = false);
            return handle;
        }

        private static readonly WindFactors s_factors = new WindFactors();

        /// <summary>One slot per registered source, resized when registrations change (never per tick).</summary>
        internal static WindContribution[] Buffer { get; private set; } = new WindContribution[0];

        private static void ResizeBuffer()
        {
            if (Buffer.Length != s_sources.Count) Buffer = new WindContribution[s_sources.Count];
            // The walking path's scratch storage grows here, never during a physics tick (a new array: a cached one keeps its samples).
            s_walk.EnsureCapacity(s_sources.Count);
        }

        /// <summary>
        /// Drops per-player factors whose player object no longer exists, whether or not it ever held a lease. Runs
        /// every frame from the plugin, independently of the motion service; one length test when there are none.
        /// </summary>
        internal static void SweepRegistrations()
        {
            if (s_factors.Count == 0 || Guard.InCallback) return;
            int removed = s_factors.RemoveWhere(MotionDriver.Gone);
            if (removed > 0) VolundPlugin.LogInfo($"Volund wind: {removed} per-player factor(s) dropped with their player.");
        }

        /// <summary>
        /// Provider unload (applied by the guard after any running callback): no more sampling; every source handle is
        /// switched off and the source set emptied; every per-player factor goes.
        /// </summary>
        internal static void ShutdownNow()
        {
            s_closed = true;
            s_installed = false;
            s_walk.Invalidate();
            foreach (RankedSet<WindSource>.Entry e in s_sources.Snapshot) e.Value.IsActive = false;
            s_sources.Clear();
            ResizeBuffer();
            s_factors.Clear();
            ServiceStates.Changed -= OnStatusChanged;
        }

        internal static WindScale Scale(Source owner, Player player, Source wind, float factor)
        {
            if (player == null) throw new ArgumentNullException(nameof(player));
            var entry = WindFactors.Create(owner, player, wind, factor);
            Guard.DeferRegistration(() => s_factors.Insert(entry), () => entry.Removed = true);
            var handle = new WindScale(entry);
            VolundPlugin.LogInfo($"Volund wind: {owner} scales {wind.PluginGuid}/{wind.Name} by {factor:0.###} for a player.");
            return handle;
        }

        internal static void Unscale(WindScale scale)
        {
            if (scale == null) return;
            scale.Entry.Removed = true;
            Guard.Defer(() => s_factors.Remove(scale.Entry));
        }

        internal static void Remove(WindSource handle)
        {
            if (handle == null) return;
            handle.IsActive = false;
            Guard.Defer(() =>
            {
                s_sources.Remove(handle);
                ResizeBuffer();
            });
        }

        /// <summary>
        /// Samples every active source at <paramref name="position"/>, each through its wrapper and followed by the
        /// decision (<paramref name="decide"/> on <paramref name="state"/>, and no pending shutdown). Writes each
        /// contribution into <paramref name="into"/> (when given, as far as it holds); <paramref name="count"/> is how
        /// many were written. Stops at the first failed decision and returns false (later sources are not called).
        /// </summary>
        /// <remarks>
        /// With <paramref name="lowProfile"/> (a driven player in <see cref="MotionPose.LowSlide"/>) each contribution
        /// is scaled by its source's <see cref="WindResponse.CrouchFactor"/>, as walking does for a crouching player: the
        /// low slide presents the crouched profile to the wind, although the player is not sneaking.
        /// </remarks>
        internal static bool Sample<TState>(Player player, Vector3 position, WindContribution[] into, Func<TState, bool> decide, TState state,
            out Vector3 sum, out int count, bool lowProfile = false)
        {
            sum = Vector3.zero;
            count = 0;
            if (!s_usable || s_closed) return true;
            RankedSet<WindSource>.Entry[] sources = s_sources.Snapshot;
            int n = 0;
            bool go = true;
            for (int i = 0; i < sources.Length && go; i++)
            {
                WindSource w = sources[i].Value;
                if (!w.IsActive) continue;
                go = Call(w, player, position, decide, state, out Vector3 a);
                a *= s_factors.FactorFor(player, w.Source);
                if (lowProfile) a *= w.Response.CrouchFactor;
                sum += a;
                if (into != null && n < into.Length) into[n] = new WindContribution(w.Source, a);
                n++;
            }
            count = into == null ? 0 : Math.Min(n, into.Length);
            return go;
        }

        /// <summary>The public sum (<see cref="Wind.SampleAt"/>): never from inside a callback; zero when a decision stops it.</summary>
        internal static Vector3 SampleAt(Player player, Vector3 position)
        {
            if (Guard.InCallback || Guard.ShutdownPending) return Vector3.zero;
            return Sample<object>(player, position, null, null, null, out Vector3 sum, out _) ? sum : Vector3.zero;
        }

        private static bool Call<TState>(WindSource w, Player player, Vector3 position, Func<TState, bool> decide, TState state, out Vector3 push)
        {
            bool go = w.Sample.Call(Guard, player, position, decide, state, out push, out string error);
            if (error != null)
            {
                VolundPlugin.Warn($"Volund wind: the sample of {w.Source} threw {error}; the source is switched off.");
                Remove(w);
                push = Vector3.zero;
            }
            return go;
        }

        // ------------------------------------------------------------------ walking: sampled in the prefix, applied in the postfix

        /// <summary>The walking response per source (drift on the ground, push in the air), sampled by the prefix, kept with its snapshot.</summary>
        private static readonly WalkCache<Player, RankedSet<WindSource>.Entry, Vector3> s_walk = new WalkCache<Player, RankedSet<WindSource>.Entry, Vector3>();
        private static bool s_walkCrouching, s_walkOnGround;

        // The tick being sampled, for the cached sample delegate (no allocation per tick).
        private static Player s_ctxPlayer;
        private static Vector3 s_ctxCenter;
        private static bool s_ctxCalm;

        /// <summary>The decision after each walking sample: the wind service open and the player still this machine's own.</summary>
        private static readonly Func<Player, bool> s_walkDecide = p => s_usable && !s_closed && MotionDriver.Writable(p);

        /// <summary>After a fault in Volund's own sampling: the game walks (without wind) for a player still this machine's own.</summary>
        private static readonly Func<Player, bool> s_mayWalkAfterFault = p => !Guard.ShutdownPending && !s_closed && MotionDriver.Writable(p);

        private static readonly WalkCache<Player, RankedSet<WindSource>.Entry, Vector3>.SampleOne s_sampleOne =
            (RankedSet<WindSource>.Entry e, out Vector3 push) =>
            {
                WindSource w = e.Value;
                push = Vector3.zero;
                if (s_ctxCalm || !w.IsActive) return true;
                bool go = Call(w, s_ctxPlayer, s_ctxCenter, s_walkDecide, s_ctxPlayer, out Vector3 a);
                push = a * s_factors.FactorFor(s_ctxPlayer, w.Source);
                return go;
            };

        private static bool UpdateWalkingPrefix(Character __instance)
        {
            s_walk.Invalidate();
            if (s_sources.Count == 0 || !s_usable || s_closed) return true;
            if (!ReferenceEquals(__instance, s_localPlayer.Get())) return true;
            // The motion service refused this tick or a controller drove it: the game's walking does not run.
            if (MotionDriver.WalkingSkipped(__instance)) return true;
            var p = (Player)__instance;
            try
            {
                s_ctxPlayer = p;
                // Calm only where no wind source can mean a push; whether a ship's deck is exposed is the source's to say.
                s_ctxCalm = s_isTeleporting.Call(p) || s_isAttached.Call(p) || s_inIntro.Call(p);
                s_ctxCenter = s_centerPoint.Call(p);
                s_walkCrouching = s_isCrouching.Call(p);
                s_walkOnGround = s_isOnGround.Call(p);
                if (s_walk.Sample(p, Time.fixedTimeAsDouble, s_sources.Snapshot, s_sampleOne)) return true;
            }
            catch (Exception e)
            {
                s_usable = false;
                ServiceStates.Fault(ServiceNames.Wind, "sampling wind for the walking player", e);
                if (s_walk.AfterFault(s_mayWalkAfterFault, p)) return true;
            }
            finally
            {
                s_ctxPlayer = null;
            }
            // A sample left the player in a state the game's walking must not run in: refuse the update.
            MotionDriver.RefuseTick(__instance);
            return false;
        }

        private static void ApplyGroundForcePostfix(Character __instance, ref Vector3 vel)
        {
            var p = __instance as Player;
            if ((object)p == null || !s_walk.Take(p, Time.fixedTimeAsDouble, out RankedSet<WindSource>.Entry[] sources, out Vector3[] pushes)) return;
            if (s_closed || !s_usable) return;
            try
            {
                ApplyCached(p, sources, pushes, ref vel);
            }
            catch (Exception e)
            {
                s_usable = false;
                ServiceStates.Fault(ServiceNames.Wind, "applying wind to the walking player", e);
            }
        }

        /// <summary>Applies what the prefix sampled (no consumer code runs here).</summary>
        private static void ApplyCached(Player p, RankedSet<WindSource>.Entry[] sources, Vector3[] pushes, ref Vector3 velocity)
        {
            float dt = Time.fixedDeltaTime;
            bool crouching = s_walkCrouching, onGround = s_walkOnGround;
            for (int i = 0; i < sources.Length; i++)
            {
                WindSource w = sources[i].Value;
                if (!w.IsActive) continue;
                if (!ReferenceEquals(w.For, p))
                {
                    w.For = p;
                    w.Drift = Vector3.zero;
                }
                WindResponse r = w.Response;
                Vector3 push = pushes[i];
                if (push != Vector3.zero && crouching) push *= r.CrouchFactor;
                push.y = 0f;
                Vector3 target = push * r.GroundSeconds;
                w.Drift = Vector3.Lerp(w.Drift, target, r.EaseSeconds > 0f ? 1f - Mathf.Exp(-dt / r.EaseSeconds) : 1f);
                if (push == Vector3.zero && w.Drift.sqrMagnitude < 1e-4f)
                {
                    w.Drift = Vector3.zero;
                    continue;
                }
                velocity.x += w.Drift.x;
                velocity.z += w.Drift.z;
                if (onGround) w.GroundTicks++;
                if (push == Vector3.zero || onGround) continue;
                Rigidbody body = s_body.Get(p);
                if (body == null) continue;
                // Airborne: the game leaves the body's momentum alone, so push it directly, up to the air drift speed.
                w.AirTicks++;
                float a = push.magnitude;
                Vector3 dir = push / a;
                Vector3 v = s_linearVelocity.Get(body);
                float along = v.x * dir.x + v.z * dir.z;
                float terminal = a * r.AirSeconds;
                if (along < terminal) s_linearVelocity.Set(body, v + dir * Mathf.Min(a * dt, terminal - along));
            }
        }
    }
}
