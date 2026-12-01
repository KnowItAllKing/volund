using System;
using System.Collections.Generic;
using System.Numerics;
using Volund.Control;

namespace Volund.Testing
{
    /// <summary>
    /// The game side of Volund's motion service, off-game: one scripted player (<see cref="Player"/>), a fixed-step loop
    /// (<see cref="Step"/>) and the claim surface of <c>PlayerMotion</c> (<see cref="TryStart"/>, <see cref="AddGate"/>,
    /// wind). Claims, ranking, gates, payment order, end notifications, the callback guard and the decision after every
    /// callback are Volund's own code (the Control sources compiled in). The engine and the game's own movement are
    /// deterministic stand-ins: see README.md for what this is not.
    /// </summary>
    public sealed class MotionKit
    {
        private const int MaxContacts = 32;

        private readonly CallbackGuard _guard;
        private readonly MotionArbiter _arbiter;
        private readonly Port _port;
        private readonly RankedSet<KitWind> _winds = new RankedSet<KitWind>();
        private readonly WindFactors _factors = new WindFactors();
        private readonly List<string> _warnings = new List<string>();

        // The claim being admitted.
        private KitStepCallback _admitStep;
        private readonly Action<LeaseCore> _prepare, _install;

        // The current lease's history (as the driver keeps it).
        private bool _lastWasDrive;
        private double _lastDriveTime = -1;
        private Vector3 _lastCommand;
        private HeldMomentum _hold;
        private void ReturnHeldVelocity(bool writable)
        {
            if (!_hold.Active) return;
            if (writable) Player.Velocity = _hold.Resume(Player.Position, Player.Velocity, out _);
            _hold = default;
        }
        private BodyMode _lastBody;
        private MotionPose _lastPose;
        private bool _recording;
        private readonly KitContact[] _contacts = new KitContact[MaxContacts];
        private int _contactCount;
        private bool _gravityChanged;
        private bool _taken;
        private bool _faulted;

        // This tick.
        private KitFrame _frame;
        private KitCommand _command;
        private bool _refused, _walkThisTick;
        private Vector3 _drift;
        private float _lastGroundTouch;
        private float _swimTimer = 1f;
        private KitWindContribution[] _windBuffer = new KitWindContribution[0];

        /// <summary>Create a fixed-step simulation. Omitted arguments create a default world and player.</summary>
        public MotionKit(KitWorld world = null, KitBody player = null)
        {
            World = world ?? new KitWorld();
            Player = player ?? new KitBody();
            _guard = new CallbackGuard(_warnings.Add);
            _arbiter = new MotionArbiter(Teardown, _warnings.Add, _guard)
            {
                Authority = AuthorityFor,
                AdmissionCheck = AdmissionBlocked,
            };
            _port = new Port(this);
            _prepare = core =>
            {
                if (World.FailMotionPreparation) throw new InvalidOperationException("Motion binding unavailable");
                core.Payload = new KitLease(this, core, _admitStep);
            };
            _install = Install;
            _lastGroundTouch = OnGroundNow() ? 0f : 1f;
        }

        /// <summary>World settings used by this simulation.</summary>
        public KitWorld World { get; }

        /// <summary>True when Hold can observe the game's landing decision.</summary>
        public bool HoldAvailable => HeldMomentum.CanObserveLanding(World.HoldAvailable,
            World.GroundContactFlagAvailable, World.GroundContactNormalAvailable);

        /// <summary>Identity of the scripted local player.</summary>
        public KitBody Player { get; }

        /// <summary>Fixed step, seconds.</summary>
        public float Dt { get; set; } = 0.02f;

        /// <summary>The player-pose service is usable: a low-slide Drive gives each wind source its crouch share.</summary>
        public bool PoseServiceUsable { get; set; } = true;

        /// <summary>Simulation time of the last tick, seconds.</summary>
        public double Time { get; private set; }

        /// <summary>Number of simulation ticks advanced.</summary>
        public int Ticks { get; private set; }

        /// <summary>What Volund would have logged as warnings (a callback that threw, a deferred operation that threw).</summary>
        public IReadOnlyList<string> Warnings => _warnings;

        /// <summary>The reason for the last refused claim (a gate, a blocked state, a nested claim), or null.</summary>
        public string LastRefusal { get; private set; }

        /// <summary>The kit has fixed ground. As in PlayerMotion, report contact only on a solve that touched it.</summary>
        public bool TryGroundVelocity(out Vector3 velocity)
        {
            velocity = Vector3.Zero;
            return Ticks > 0 && !_faulted && !_arbiter.Closed && Player.Owned && !Player.Destroyed && _lastGroundTouch == 0;
        }

        /// <summary>Supply the native UpdateGroundContact inputs before a step or lease handback.
        /// The kit's physics does not model the game's fall peak or landing damage.</summary>
        public void ObserveGroundContact(bool hasGround, float peakAltitude, Vector3 normal) =>
            _hold.GroundContact(hasGround, peakAltitude - Player.Position.Y, normal);

        /// <summary>Whether the scripted player has an active motion lease.</summary>
        public bool Controls => _arbiter.Active != null;

        /// <summary>Source holding the motion lease, or its default value.</summary>
        public Source Holder => _arbiter.Active?.Source ?? default;

        // ------------------------------------------------------------------ the claim surface (PlayerMotion)

        /// <summary>
        /// <c>PlayerMotion.TryStart</c> for the kit's player: false (nothing charged) when refused; true when admitted and
        /// paid (the lease may already have ended, its end callback then run).
        /// </summary>
        public bool TryStart(Source source, KitStep step, Action<MotionEnd> ended, out KitLease lease, Func<bool> tryPay = null)
        {
            var result = StartCore(source, step, null, ended, tryPay);
            lease = result.Lease;
            return result.State != Contracts.StartState.Refused;
        }

        /// <summary>Runs a compiled portable controller. Store the lease when State is Started.</summary>
        public Contracts.StartResult<KitLease> Start(Source source, Contracts.Step step,
            Action<MotionEnd> ended, Func<bool> tryPay = null) =>
            StartCore(source, null, step, ended, tryPay);

        private Contracts.StartResult<KitLease> StartCore(Source source, KitStep step, Contracts.Step portable,
            Action<MotionEnd> ended, Func<bool> tryPay)
        {
            LastRefusal = null;
            if (_faulted) return Refused(_arbiter.Closed ? Contracts.Refusal.Shutdown : Contracts.Refusal.ServiceUnusable);
            if ((step == null && portable == null) || !source.IsValid) return Refused(Contracts.Refusal.InvalidClaim);
            if (_guard.InCallback)
            {
                LastRefusal = "claims cannot be made from inside a Volund callback";
                return Refused(_arbiter.Closed ? Contracts.Refusal.Shutdown : Contracts.Refusal.InCallback, LastRefusal);
            }
            if (_arbiter.Closed) return Refused(Contracts.Refusal.Shutdown);
            if (Player.Destroyed || !Player.Owned) return Refused(Contracts.Refusal.NotOwner);
            _admitStep = portable == null ? new KitStepCallback(step) : new KitStepCallback(portable);
            try
            {
                Admission a = _arbiter.TryStart(Player, source, ended, tryPay, _prepare, _install, out LeaseCore core);
                if (a == Admission.Vetoed || a == Admission.Blocked) LastRefusal = _arbiter.LastRefusal;
                if (a != Admission.Admitted)
                {
                    var reason = a.Reason(_arbiter.LastAuthority);
                    return Refused(reason, a == Admission.Vetoed || a == Admission.Blocked ? LastRefusal : null);
                }
                var lease = (KitLease)core.Payload;
                return new Contracts.StartResult<KitLease>(core.IsActive ? Contracts.StartState.Started :
                    Contracts.StartState.EndedImmediately, lease, Contracts.Refusal.None, core.EndDetail);
            }
            catch (Exception e)
            {
                _faulted = true;
                _warnings.Add("Starting a motion lease failed: " + e.Message);
                if (_arbiter.Active != null) _arbiter.End(_arbiter.Active, MotionEnd.Faulted);
                return Refused(Contracts.Refusal.ServiceUnusable);
            }
            finally
            {
                _admitStep = null;
            }
        }

        private static Contracts.StartResult<KitLease> Refused(Contracts.Refusal reason, string detail = null) =>
            new Contracts.StartResult<KitLease>(Contracts.StartState.Refused, null, reason, detail);

        /// <summary><c>PlayerMotion.AddGate</c>: while <paramref name="gate"/> returns a reason, claims from <paramref name="appliesTo"/> (all when none) are refused and a holder among them ends Blocked.</summary>
        public IDisposable AddGate(Source owner, Func<KitBody, string> gate, params Source[] appliesTo)
        {
            ClaimGates.Gate g = ClaimGates.Create(owner, Player, appliesTo, ConsumerFunc<object, Source, string>.Narrowed(gate));
            _guard.DeferRegistration(() => _arbiter.Gates.Insert(g), () => g.Removed = true);
            return new Disposer(() =>
            {
                g.Removed = true;
                _guard.Defer(() => _arbiter.Gates.Remove(g));
            });
        }

        /// <summary><c>Wind.Register</c>: a field (acceleration at a position) and how the game's walking responds to it.</summary>
        public IDisposable AddWind(Source source, Func<Vector3, Vector3> field, KitWindResponse response)
        {
            var w = new KitWind(source, field, response);
            _guard.DeferRegistration(() =>
            {
                if (!_winds.Add(source, w)) throw new ArgumentException($"A wind source {source} is already registered.");
                if (_windBuffer.Length != _winds.Count) _windBuffer = new KitWindContribution[_winds.Count];
            }, () => w.Active = false);
            return new Disposer(() =>
            {
                w.Active = false;
                _guard.Defer(() => _winds.Remove(w));
            });
        }

        /// <summary><c>Wind.ScaleFor</c>: scales the wind source <paramref name="wind"/> for the kit's player.</summary>
        public IDisposable ScaleWind(Source owner, Source wind, float factor)
        {
            WindFactors.Entry e = WindFactors.Create(owner, Player, wind, factor);
            _guard.DeferRegistration(() => _factors.Insert(e), () => e.Removed = true);
            return new Disposer(() =>
            {
                e.Removed = true;
                _guard.Defer(() => _factors.Remove(e));
            });
        }

        // ------------------------------------------------------------------ world events

        /// <summary>Another machine takes the player: Volund stops writing at the next check, and the game no longer moves it here.</summary>
        public void LoseOwnership() => Player.Owned = false;

        /// <summary>The player object is destroyed: the lease ends at once (WorldLeft), as at the game's OnDestroy.</summary>
        public void DestroyPlayer()
        {
            Player.Destroyed = true;
            EndFor(MotionEnd.WorldLeft);
        }

        /// <summary>The player enters a blocked state; the lease ends Blocked at the next check (or at once, for the hooked hand-over points).</summary>
        public void Block(string reason, bool atOnce = false)
        {
            Player.BlockedReason = reason;
            if (atOnce) EndFor(MotionEnd.Blocked);
        }

        /// <summary>Volund unloads: closes admission, ends any holder (Faulted), drops gates and wind. From inside a callback, after it returns.</summary>
        public void Shutdown() => _guard.RequestShutdown(() =>
        {
            _arbiter.Close();
            LeaseCore core = _arbiter.Active;
            if (core != null) _arbiter.End(core, MotionEnd.Faulted, "Volund is unloading");
            _arbiter.Gates.Clear();
            foreach (RankedSet<KitWind>.Entry e in _winds.Snapshot) e.Value.Active = false;
            _winds.Clear();
            _factors.Clear();
        });

        private void EndFor(MotionEnd reason)
        {
            LeaseCore core = _arbiter.Active;
            if (core == null) return;
            _guard.Defer(() => _arbiter.End(core, reason));
        }

        // ------------------------------------------------------------------ the loop

        /// <summary>Runs <paramref name="ticks"/> fixed steps.</summary>
        public void Step(int ticks = 1)
        {
            for (int i = 0; i < ticks; i++) Tick();
        }

        /// <summary>Runs for <paramref name="seconds"/> of simulation time.</summary>
        public void Run(float seconds) => Step(Math.Max(1, (int)Math.Round(seconds / Dt)));

        /// <summary>Runs until <paramref name="done"/> holds (checked after each tick) or <paramref name="maxSeconds"/> pass. True when it held.</summary>
        public bool RunUntil(Func<bool> done, float maxSeconds)
        {
            int max = Math.Max(1, (int)Math.Round(maxSeconds / Dt));
            for (int i = 0; i < max; i++)
            {
                Tick();
                if (done()) return true;
            }
            return false;
        }

        private void Tick()
        {
            Ticks++;
            Time += Dt;
            _refused = false;
            _walkThisTick = false;
            _drift = Vector3.Zero;
            // The game moves only a player this machine owns (it checks before UpdateMotion).
            if (!Player.Destroyed && Player.Owned) MotionTick();
            if (!Player.Destroyed) Physics();
            Watchdog();
        }

        /// <summary>UpdateMotion: the check and gates, then the branch the game takes, with the holder's step.</summary>
        private void MotionTick()
        {
            LeaseCore core = _arbiter.Active;
            if (core != null && !TickFlow.BeforeMotion(_arbiter, core, _port)) return;
            MotionBranch branch = InSwimDepth() || _swimTimer < World.SwimExitSeconds ? MotionBranch.Swimming : MotionBranch.Walking;
            bool game = true;
            core = _arbiter.Active;
            if (core != null)
            {
                _port.Branch = branch;
                game = TickFlow.Branch(_arbiter, core, _port);
            }
            if (game && !_refused) GameBranch(branch);
        }

        /// <summary>The per-frame watchdog: the check, then the gates.</summary>
        private void Watchdog()
        {
            LeaseCore core = _arbiter.Active;
            if (core == null || _guard.InCallback) return;
            if (_arbiter.Verify(core)) _arbiter.CheckGates(core);
        }

        // ------------------------------------------------------------------ stand-ins for the game's movement and the engine

        private void GameBranch(MotionBranch branch)
        {
            KitBody b = Player;
            if (branch == MotionBranch.Swimming)
            {
                // Stand-in for the game's swimming: input speed, a spring to the surface, no engine gravity.
                Vector3 input = Horizontal(b.Input);
                b.Velocity = new Vector3(input.X * World.SwimSpeed, b.Velocity.Y, input.Z * World.SwimSpeed);
                if (World.WaterLevel.HasValue)
                {
                    float target = World.WaterLevel.Value - World.SwimDepth;
                    b.Velocity = new Vector3(b.Velocity.X, Math.Max(-3f, Math.Min(3f, (target - b.Position.Y) / 0.5f)), b.Velocity.Z);
                }
                b.UseGravity = false;
                return;
            }
            // Walking: wind is sampled before the walking runs; a failed decision refuses the update.
            Vector3 windDrift = Vector3.Zero, airPush = Vector3.Zero;
            if (_winds.Count > 0 && !WalkingWind(out windDrift, out airPush))
            {
                _refused = true;
                return;
            }
            Vector3 wanted = Horizontal(b.Input) * b.RunSpeed + Horizontal(_walkThisTick ? _drift : Vector3.Zero) + windDrift;
            if (OnGround())
            {
                b.Velocity = new Vector3(wanted.X, Math.Max(0f, b.Velocity.Y), wanted.Z);
            }
            else
            {
                Vector3 level = Horizontal(b.Velocity);
                Vector3 change = Horizontal(wanted) - level;
                float max = World.AirAcceleration * Dt;
                if (change.Length() > max) change = Vector3.Normalize(change) * max;
                b.Velocity += change + airPush * Dt;
            }
            b.UseGravity = true;
        }

        /// <summary>The game's walking response to every wind source, each sample a callback followed by the decision.</summary>
        private bool WalkingWind(out Vector3 drift, out Vector3 airPush)
        {
            drift = Vector3.Zero;
            airPush = Vector3.Zero;
            KitBody b = Player;
            foreach (RankedSet<KitWind>.Entry e in _winds.Snapshot)
            {
                KitWind w = e.Value;
                if (!w.Active) continue;
                bool go = w.Field.Call(_guard, b.Center, 0, s_walkDecide, this, out Vector3 a, out string error);
                if (error != null) RemoveFaultyWind(w, error);
                if (!go) return false;
                a *= _factors.FactorFor(b, w.Source);
                KitWindResponse r = w.Response;
                if (b.Crouching) a *= r.CrouchFactor;
                a = Horizontal(a);
                Vector3 target = a * r.GroundSeconds;
                float t = r.EaseSeconds > 0f ? 1f - (float)Math.Exp(-Dt / r.EaseSeconds) : 1f;
                w.Drift += (target - w.Drift) * t;
                drift += w.Drift;
                if (!OnGround() && a != Vector3.Zero)
                {
                    float along = Vector3.Dot(Horizontal(b.Velocity), Vector3.Normalize(a));
                    if (along < a.Length() * r.AirSeconds) airPush += a;
                }
            }
            return true;
        }

        private static readonly Func<MotionKit, bool> s_walkDecide = k => !k._arbiter.Closed && k.Player.Owned && !k.Player.Destroyed;

        private void RemoveFaultyWind(KitWind w, string error)
        {
            _warnings.Add($"the sample of {w.Source} threw {error}; the source is switched off");
            w.Active = false;
            _guard.Defer(() => _winds.Remove(w));
        }

        /// <summary>The engine's step: gravity if on, integrate, then flat ground and walls (recording contacts after a Drive).</summary>
        private void Physics()
        {
            KitBody b = Player;
            if (b.UseGravity) b.Velocity += World.Gravity * Dt;
            b.Position += b.Velocity * Dt;
            bool touching = false;
            if (World.GroundHeight.HasValue && b.Position.Y <= World.GroundHeight.Value + 1e-4f)
            {
                float g = World.GroundHeight.Value;
                b.Position = new Vector3(b.Position.X, g, b.Position.Z);
                if (b.Velocity.Y < 0f)
                {
                    Record(new KitContact(Vector3.UnitY, true));
                    b.Velocity = new Vector3(b.Velocity.X, 0f, b.Velocity.Z);
                }
                touching = true;
            }
            foreach (KitPlane wall in World.Walls)
            {
                float d = Vector3.Dot(b.Center - wall.Point, wall.Normal) - b.Radius;
                if (d >= 0f) continue;
                b.Position += wall.Normal * -d;
                float vn = Vector3.Dot(b.Velocity, wall.Normal);
                if (vn < 0f)
                {
                    b.Velocity -= wall.Normal * vn;
                    Record(new KitContact(wall.Normal, wall.Normal.Y > 0.7f));
                }
                if (wall.Normal.Y > 0.7f) touching = true;
            }
            _lastGroundTouch = touching ? 0f : _lastGroundTouch + Dt;
            _swimTimer = InSwimDepth() ? 0f : _swimTimer + Dt;
        }

        private void Record(in KitContact c)
        {
            if (_recording && _contactCount < MaxContacts) _contacts[_contactCount++] = c;
        }

        private bool OnGroundNow() => World.GroundHeight.HasValue && Player.Position.Y <= World.GroundHeight.Value + 1e-4f;

        /// <summary>The game's ground test: a contact within the last <see cref="KitWorld.OnGroundSeconds"/>.</summary>
        private bool OnGround() => _lastGroundTouch < World.OnGroundSeconds;

        private bool InSwimDepth() => World.WaterLevel.HasValue && Player.Position.Y <= World.WaterLevel.Value - World.SwimDepth;

        private static Vector3 Horizontal(Vector3 v) => new Vector3(v.X, 0f, v.Z);

        // ------------------------------------------------------------------ the driver's side of a lease

        private MotionEnd? AuthorityFor(object subject)
        {
            var p = subject as KitBody;
            if (p == null || p.Destroyed) return MotionEnd.WorldLeft;
            if (!p.Owned) return MotionEnd.OwnershipLost;
            if (p.BlockedReason != null) return MotionEnd.Blocked;
            return null;
        }

        private string AdmissionBlocked(object subject)
        {
            var p = subject as KitBody;
            if (p == null || p.Destroyed) return "gone";
            return p.BlockedReason ?? p.BlockingSoon;
        }

        private void Install(LeaseCore core)
        {
            _taken = true;
            _lastWasDrive = false;
            _lastDriveTime = -1;
            _recording = false;
            _contactCount = 0;
        }

        /// <summary>As the driver: pre-empted, the body carries over; otherwise gravity goes back if Volund changed it, on an owned player.</summary>
        private void Teardown(LeaseCore core, MotionEnd reason, LeaseCore successor)
        {
            _lastWasDrive = false;
            _lastDriveTime = -1;
            ReturnHeldVelocity(Player.Owned && !Player.Destroyed && reason != MotionEnd.WorldLeft && reason != MotionEnd.OwnershipLost);
            if (successor != null && ReferenceEquals(successor.Subject, core.Subject)) return;
            bool write = reason != MotionEnd.OwnershipLost && reason != MotionEnd.WorldLeft && _taken && Player.Owned && !Player.Destroyed;
            if (write && _gravityChanged) Player.UseGravity = true;
            _gravityChanged = false;
            _taken = false;
            _recording = false;
            _contactCount = 0;
        }

        /// <summary>The frame, as the driver fills it; wind sources are callbacks, each followed by the decision. False when one failed.</summary>
        private bool Fill(MotionBranch branch, LeaseCore core, bool inStep = false)
        {
            KitBody b = Player;
            ref KitFrame d = ref _frame;
            double now = Time;
            d.Player = b;
            d.Dt = Dt;
            d.Time = now;
            d.Position = b.Position;
            d.Center = b.Center;
            var resumed = _hold.Resume(b.Position, b.Velocity, out d.HoldDisplaced);
            d.Velocity = inStep ? resumed : b.Velocity;
            d.HasPreviousCommand = _lastWasDrive;
            // The kit's physics step always follows the tick that wrote: a previous step is never pending.
            d.PreviousStepPending = false;
            d.PreviousCommandFresh = _lastWasDrive && now - _lastDriveTime <= Dt * 1.5 + 1e-4;
            d.PreviousCommand = _lastWasDrive ? _lastCommand : Vector3.Zero;
            d.PreviousBody = _lastBody;
            d.Gravity = World.Gravity;
            d.OnGround = OnGround();
            d.GroundContactAge = _lastGroundTouch;
            d.GroundNormal = Vector3.UnitY;
            d.SupportVelocity = Vector3.Zero;
            d.Input = b.Input;
            d.Facing = b.Facing;
            d.Crouching = b.Crouching;
            d.RunSpeed = b.RunSpeed;
            d.Branch = branch;
            d.WaterContactKnown = ((KitLease)core.Payload).Step.IsPortable && World.WaterContactAvailable;
            d.InWater = d.WaterContactKnown && World.WaterLevel > Player.Position.Y;
            d.InSwimDepth = InSwimDepth();
            d.Swimming = d.InSwimDepth || _swimTimer < World.SwimExitSeconds;
            d.Contacts = _contacts;
            d.ContactCount = d.PreviousCommandFresh ? _contactCount : 0;
            d.WindSources = _windBuffer;
            d.Wind = Vector3.Zero;
            d.WindCount = 0;
            int n = 0;
            foreach (RankedSet<KitWind>.Entry e in _winds.Snapshot)
            {
                KitWind w = e.Value;
                if (!w.Active) continue;
                bool go = w.Field.Call(_guard, d.Center, 0, _arbiter.Decision, core, out Vector3 a, out string error);
                if (error != null)
                {
                    RemoveFaultyWind(w, error);
                    a = Vector3.Zero;
                }
                a *= _factors.FactorFor(b, w.Source);
                // As the game: after a low-slide Drive each source gives its crouch share, with the pose service usable.
                if (PoseServiceUsable && _lastWasDrive && (_lastPose == MotionPose.LowSlide || _lastPose == MotionPose.SupportedSlide)) a *= w.Response.CrouchFactor;
                _frame.Wind += a;
                if (n < _windBuffer.Length) _windBuffer[n++] = new KitWindContribution(w.Source, a);
                if (!go)
                {
                    _frame.WindCount = n;
                    return false;
                }
            }
            _frame.WindCount = n;
            return true;
        }

        private void ApplyDrive()
        {
            KitBody b = Player;
            KitCommand c = _command;
            if (c.HoldsMomentum) _hold.Begin(b.Position, b.Velocity);
            else ReturnHeldVelocity(true);
            b.Velocity = c.Velocity;
            bool engine = c.Body == BodyMode.EngineGravity;
            if (!engine) _gravityChanged = true;
            b.UseGravity = engine;
            // Out of swim depth a driven player is not swimming, whatever the grace timer says.
            if (!InSwimDepth()) _swimTimer = Math.Max(_swimTimer, World.SwimExitSeconds);
            _lastWasDrive = true;
            _lastDriveTime = Time;
            _lastCommand = c.Velocity;
            _lastBody = c.Body;
            _lastPose = c.Pose;
            _contactCount = 0;
            _recording = true;
        }

        private void ApplyWalk()
        {
            ReturnHeldVelocity(true);
            // The game's own walking and swimming switch gravity back on themselves.
            _gravityChanged = false;
            _drift = _command.Velocity;
            _walkThisTick = true;
            _lastWasDrive = false;
            _lastDriveTime = -1;
            _recording = false;
            _contactCount = 0;
        }

        internal bool TryMeasure(KitLease lease, out KitFrame frame)
        {
            frame = default;
            if (lease == null) return false;
            MotionBranch branch = InSwimDepth() || _swimTimer < World.SwimExitSeconds ? MotionBranch.Swimming : MotionBranch.Walking;
            if (!_arbiter.TryMeasure(lease.Core, core => Fill(branch, core))) return false;
            frame = _frame;
            return true;
        }

        internal void Release(KitLease lease) => _guard.Defer(() => _arbiter.End(lease.Core, MotionEnd.Released));

        /// <summary>The kit's side of a tick for Volund's <see cref="TickFlow"/>.</summary>
        private sealed class Port : ITickPort
        {
            private readonly MotionKit _k;
            private StepKind _last;

            internal Port(MotionKit k) => _k = k;

            internal MotionBranch Branch;

            public bool Measure(LeaseCore lease) => _k.Fill(Branch, lease, inStep: true);

            public bool Step(LeaseCore lease, out string error)
            {
                var kl = (KitLease)lease.Payload;
                bool go = kl.Step.Call(_k._guard, in _k._frame, _k._arbiter.Decision, lease, out _k._command, out error);
                if (_k._command.HoldsMomentum && !HeldMomentum.CanHold(_k.HoldAvailable, _k._frame.HoldDisplaced))
                    _k._command = KitCommand.Finish();
                _last = _k._command.Kind == KitCommand.Kinds.Drive ? StepKind.Drive
                    : _k._command.Kind == KitCommand.Kinds.Walk ? StepKind.Walk : StepKind.Finish;
                return go;
            }

            public StepKind LastStep => _last;
            public void ApplyDrive() => _k.ApplyDrive();
            public void ApplyWalk() => _k.ApplyWalk();
            public bool GameMayRun() => !_k._arbiter.Closed && _k.AuthorityFor(_k.Player) == null;
            public void Refuse() => _k._refused = true;
        }

        private sealed class KitWind
        {
            internal KitWind(Source source, Func<Vector3, Vector3> field, KitWindResponse response)
            {
                Source = source;
                Field = new ConsumerFunc<Vector3, int, Vector3>((p, _) => field(p));
                Response = response;
            }

            internal Source Source { get; }
            internal ConsumerFunc<Vector3, int, Vector3> Field { get; }
            internal KitWindResponse Response { get; }
            internal bool Active = true;
            internal Vector3 Drift;
        }

        private sealed class Disposer : IDisposable
        {
            private Action _dispose;

            internal Disposer(Action dispose) => _dispose = dispose;

            public void Dispose()
            {
                _dispose?.Invoke();
                _dispose = null;
            }
        }
    }

    /// <summary>A claim on the kit's player (mirror of <c>Volund.MotionLease</c>).</summary>
    public sealed class KitLease : IDisposable
    {
        private readonly MotionKit _kit;

        internal KitLease(MotionKit kit, LeaseCore core, KitStepCallback step)
        {
            _kit = kit;
            Core = core;
            Step = step;
        }

        internal LeaseCore Core { get; }
        internal KitStepCallback Step { get; }

        /// <summary>Who holds this lease.</summary>
        public Source Source => Core.Source;
        /// <summary>True until the lease ends.</summary>
        public bool IsActive => Core.IsActive;
        /// <summary>Why it ended; null while active.</summary>
        public MotionEnd? EndReason => Core.EndReason;
        /// <summary>When a gate ended the lease (Blocked), the gate's reason; otherwise null.</summary>
        public string EndDetail => Core.EndDetail;

        /// <summary>Measurements between ticks (mirror of <c>MotionLease.TryMeasure</c>): never from inside a callback; ends a lease that may no longer hold the player.</summary>
        public bool TryMeasure(out KitFrame frame) => _kit.TryMeasure(this, out frame);

        /// <summary>Releases the player (Released); from inside a callback, when it returns. Idempotent.</summary>
        public void Dispose() => _kit.Release(this);
    }

    /// <summary>A consumer's step, run only through the guard (the kit's copy of Volund's StepCallback pattern, for the <c>in</c> frame).</summary>
    [CallbackWrapper]
    internal sealed class KitStepCallback
    {
        private readonly KitStep _step;
        private readonly Contracts.Step _portable;
        private readonly ContractAdapter _adapter;

        internal bool IsPortable => _portable != null;

        internal KitStepCallback(Contracts.Step step)
        {
            _portable = step;
            _adapter = new ContractAdapter();
        }

        internal KitStepCallback(KitStep step) => _step = step ?? throw new ArgumentNullException(nameof(step));

        internal bool Call<TState>(CallbackGuard guard, in KitFrame frame, Func<TState, bool> decide, TState state,
            out KitCommand command, out string error)
        {
            command = default;
            error = null;
            guard.Enter();
            try
            {
                if (_portable == null)
                    command = _step(in frame);
                else
                {
                    var measurements = _adapter.Measure(in frame);
                    command = ContractAdapter.Convert(_portable(in measurements));
                }
            }
            catch (Exception e)
            {
                error = CallbackGuard.Describe(e);
            }
            finally
            {
                guard.Exit();
            }
            return guard.Decide(decide, state);
        }
    }
}
