using System;

namespace Volund.Control
{
    /// <summary>
    /// One claim on a player's movement, as the game-free core sees it. The game layer wraps it in the public
    /// <c>MotionLease</c> (kept in <see cref="Payload"/>). Ends exactly once.
    /// </summary>
    internal sealed class LeaseCore
    {
        internal LeaseCore(object subject, Source source, Action<MotionEnd> ended)
        {
            Subject = subject;
            Source = source;
            Ended = ended == null ? null : new ConsumerAction<MotionEnd>(ended);
        }

        /// <summary>The player (opaque here).</summary>
        internal object Subject { get; }

        internal Source Source { get; }

        /// <summary>The holder's end notification (consumer code, run through its wrapper); called once, after the game layer's teardown.</summary>
        internal ConsumerAction<MotionEnd> Ended { get; }

        /// <summary>Set by the game layer: its public wrapper.</summary>
        internal object Payload { get; set; }

        internal bool IsActive { get; set; }

        /// <summary>Null while active.</summary>
        internal MotionEnd? EndReason { get; set; }

        /// <summary>For an end caused by a gate, the gate's reason; otherwise null.</summary>
        internal string EndDetail { get; set; }
    }

    /// <summary>The outcome of <c>MotionArbiter.TryStart</c>.</summary>
    internal enum Admission
    {
        /// <summary>The new lease holds the player (any previous holder was pre-empted).</summary>
        Admitted,

        /// <summary>The current holder outranks the claim; nothing was charged.</summary>
        Outranked,

        /// <summary>The same source already holds the player; nothing was charged.</summary>
        Duplicate,

        /// <summary>The payment callback refused (or threw); the previous holder keeps the player.</summary>
        PaymentRefused,

        /// <summary>Called from inside another claim's payment callback; nothing was charged.</summary>
        Busy,

        /// <summary>An invalid source.</summary>
        Invalid,

        /// <summary>Volund is unloading: admission is closed for good.</summary>
        Closed,

        /// <summary>
        /// The player is in (or entering) a state that would end the lease at once (<see cref="MotionArbiter.LastRefusal"/>
        /// says which); nothing was charged.
        /// </summary>
        Blocked,

        /// <summary>A gate on the player refuses this claimant (<see cref="MotionArbiter.LastRefusal"/> says why); nothing was charged.</summary>
        Vetoed,
    }

    /// <summary>
    /// Decides who moves a player: at most one active lease at a time (only the local player can be controlled, and
    /// one lease covers every pull a holder applies). Ranking is <see cref="Source.CompareRank"/>, so the outcome never
    /// depends on registration order. Every consumer callback (gate, payment, end notification) runs through its
    /// wrapper in the shared <see cref="CallbackGuard"/> and is followed by one decision: claims are re-decided after
    /// each gate and after the payment, and a lease is verified after each gate, after a pre-empted holder's
    /// notification and after every callback on a tick. Payment runs only after rank and gates; a successful claim is
    /// committed before the pre-empted holder hears about it. Every end runs the game layer's teardown first, then the
    /// holder's notification, each exactly once; callbacks that throw are reported and never leave a lease half-ended.
    /// Game-free and allocation-free except when a lease is created.
    /// </summary>
    internal sealed class MotionArbiter
    {
        /// <summary>
        /// Called once per ended lease before its holder is notified. <paramref name="successor"/> is the lease that
        /// pre-empted it (body state carries over), otherwise null (the game takes the player back).
        /// </summary>
        internal delegate void TeardownHandler(LeaseCore lease, MotionEnd reason, LeaseCore successor);

        private readonly TeardownHandler _teardown;
        private readonly Action<string> _warn;

        internal MotionArbiter(TeardownHandler teardown, Action<string> warn, CallbackGuard guard = null)
        {
            _teardown = teardown;
            _warn = warn ?? (_ => { });
            Guard = guard ?? new CallbackGuard(_warn);
            Gates = new ClaimGates(_warn, Guard);
            Decision = Verify;
        }

        /// <summary>The callback guard: consumer callbacks run inside it; claims are refused while it is held.</summary>
        internal CallbackGuard Guard { get; }

        /// <summary>Third-party gates, checked after the rank check and before payment, and on every tick for the holder.</summary>
        internal ClaimGates Gates { get; }

        /// <summary>
        /// The decision after a consumer callback on a held player: <see cref="Verify"/> as a cached delegate, so wrappers
        /// can take it without allocating.
        /// </summary>
        internal Func<LeaseCore, bool> Decision { get; }

        /// <summary>The gate's (or admission check's) reason for the last refused claim.</summary>
        internal string LastRefusal { get; private set; }

        /// <summary>The lease holding a player, or null.</summary>
        internal LeaseCore Active { get; private set; }

        /// <summary>True while a consumer callback or a claim is in progress (claims are refused then).</summary>
        internal bool Admitting => _admitting || Guard.InCallback;

        /// <summary>
        /// Whether a player may still be moved, asked after consumer callbacks without calling gates again: null when it
        /// may, otherwise the end reason (the game layer supplies ownership, controllability and body checks).
        /// </summary>
        internal Func<object, MotionEnd?> Authority { get; set; }

        /// <summary>
        /// Admission's stricter question, asked first and again after every callback during a claim: null when the player
        /// may be claimed, otherwise why not (it also covers states about to begin, so a claim the next tick would end is
        /// refused).
        /// </summary>
        internal Func<object, string> AdmissionCheck { get; set; }

        private bool _closed;
        private bool _admitting;

        /// <summary>True after <see cref="Close"/>, or while a shutdown is pending in the guard.</summary>
        internal bool Closed => _closed || Guard.ShutdownPending;

        /// <summary>Closes admission (provider unload): every later claim returns <see cref="Admission.Closed"/>.</summary>
        internal void Close() => _closed = true;

        /// <summary>Opens admission again (the provider was created anew in the same session).</summary>
        internal void Reopen()
        {
            _closed = false;
            Guard.Reopen();
        }

        internal Admission TryStart(object subject, Source source, Action<MotionEnd> ended, Func<bool> tryPay, out LeaseCore lease) =>
            TryStart(subject, source, ended, tryPay, null, null, out lease);

        /// <summary>
        /// The full admission sequence. Nothing re-enters: a claim made by any callback returns
        /// <see cref="Admission.Busy"/>. Each consumer callback runs through its wrapper; what it requested (a release, a
        /// registration change, unloading) is applied when it returns, and then the claim is decided again. Order:
        /// admission check (every state that would end the lease, and states about to begin); a stale holder of another
        /// player ends (its notification is a callback); the decision (closure, admission check, duplicate and rank,
        /// authority); each gate, followed by the decision; <paramref name="prepare"/> (checks only, nothing changes; an
        /// exception refuses with nothing charged); payment, followed by the decision; commit and
        /// <paramref name="install"/> (takes the body; if it fails, or the decision after payment failed, the paid lease
        /// ends at once); then a pre-empted holder is told, and the new lease is verified after that notification. A
        /// returned <see cref="Admission.Admitted"/> lease was paid for but may already have ended; its end callback has
        /// then run.
        /// </summary>
        internal Admission TryStart(object subject, Source source, Action<MotionEnd> ended, Func<bool> tryPay,
            Action<LeaseCore> prepare, Action<LeaseCore> install, out LeaseCore lease)
        {
            lease = null;
            if (subject == null || !source.IsValid) return Admission.Invalid;
            if (Closed) return Admission.Closed;
            if (Admitting) return Admission.Busy;
            _admitting = true;
            try
            {
                return Admit(subject, source, ended, tryPay == null ? null : new ConsumerFunc<bool>(tryPay), prepare, install, out lease);
            }
            finally
            {
                _admitting = false;
                _admitSubject = null;
            }
        }

        // The claim being admitted, for the decision delegate (no allocation per callback).
        private object _admitSubject;
        private Source _admitSource;
        private static readonly Func<MotionArbiter, bool> s_redecide = a => a.Decide(a._admitSubject, a._admitSource) == Admission.Admitted;

        /// <summary>Why a failed decision stopped the claim (asked again: the guard may have decided without asking).</summary>
        private Admission WhyStopped(object subject, Source source)
        {
            Admission d = Decide(subject, source);
            return d == Admission.Admitted ? Admission.Invalid : d;
        }

        /// <summary>The authority result for an otherwise valid claim refused as Invalid.</summary>
        internal MotionEnd? LastAuthority { get; private set; }

        /// <summary>The claim's decision: closure, admission check, duplicate and rank, authority. Sets <see cref="LastRefusal"/>.</summary>
        private Admission Decide(object subject, Source source)
        {
            LastRefusal = null;
            if (Closed) return Admission.Closed;
            LastRefusal = AdmissionCheck?.Invoke(subject);
            if (LastRefusal != null) return Admission.Blocked;
            Admission rank = RankAgainst(Active, source);
            if (rank != Admission.Admitted) return rank;
            LastAuthority = Authority?.Invoke(subject);
            if (LastAuthority.HasValue) return Admission.Invalid;
            return Admission.Admitted;
        }

        private Admission Admit(object subject, Source source, Action<MotionEnd> ended, ConsumerFunc<bool> pay,
            Action<LeaseCore> prepare, Action<LeaseCore> install, out LeaseCore lease)
        {
            lease = null;
            LastRefusal = AdmissionCheck?.Invoke(subject);
            if (LastRefusal != null) return Admission.Blocked;
            LeaseCore current = Active;
            if (current != null && !ReferenceEquals(current.Subject, subject))
            {
                // A different player object: the old one is stale (respawn, reload). The game layer normally ends it
                // first; if not, it is no longer ours to move. Its notification is consumer code: decided again below.
                End(current, MotionEnd.OwnershipLost);
            }
            Admission decided = Decide(subject, source);
            if (decided != Admission.Admitted) return decided;

            _admitSubject = subject;
            _admitSource = source;
            switch (Gates.Veto(subject, source, s_redecide, this, out string reason))
            {
                case GateVerdict.Vetoed:
                    LastRefusal = reason;
                    return Admission.Vetoed;
                case GateVerdict.Stopped:
                    return WhyStopped(subject, source);
            }

            var candidate = new LeaseCore(subject, source, ended);
            prepare?.Invoke(candidate);

            bool paid = true, go = true;
            if (pay != null)
            {
                go = pay.Call(Guard, s_redecide, this, out paid, out string error);
                if (error != null)
                {
                    _warn($"Volund motion: the payment callback of {source} threw {error}; treated as refused.");
                    paid = false;
                }
            }
            if (!paid) return Admission.PaymentRefused;
            Admission why = go ? Admission.Admitted : WhyStopped(subject, source);

            lease = candidate;
            lease.IsActive = true;
            LeaseCore previous = Active;
            Active = lease;
            if (!go)
            {
                // Paid, but what the payment requested (or what changed meanwhile) means it may not hold the player.
                string refusal = LastRefusal;
                switch (why)
                {
                    case Admission.Closed:
                        End(lease, MotionEnd.Faulted, "Volund is unloading");
                        break;
                    case Admission.Invalid:
                        End(lease, Authority?.Invoke(subject) ?? MotionEnd.Blocked);
                        break;
                    default:
                        End(lease, MotionEnd.Blocked, refusal);
                        break;
                }
            }
            else
            {
                try
                {
                    install?.Invoke(lease);
                }
                catch (Exception e)
                {
                    _warn($"Volund motion: installing the lease of {source} threw {e.GetType().Name}: {e.Message}; it ends (Faulted).");
                    End(lease, MotionEnd.Faulted);
                }
            }
            if (previous != null && previous.IsActive && !ReferenceEquals(previous, lease))
            {
                Finish(previous, MotionEnd.Preempted, lease.IsActive ? lease : null);
                // The pre-empted holder's notification is consumer code: the new holder is verified after it.
                if (lease.IsActive) Verify(lease);
            }
            return Admission.Admitted;
        }

        private static Admission RankAgainst(LeaseCore current, Source source)
        {
            if (current == null) return Admission.Admitted;
            if (current.Source.SameKey(source)) return Admission.Duplicate;
            if (Source.CompareRank(source, current.Source) > 0) return Admission.Outranked;
            return Admission.Admitted;
        }

        /// <summary>Ends <paramref name="lease"/> with <paramref name="reason"/>. False when it had already ended.</summary>
        internal bool End(LeaseCore lease, MotionEnd reason, string detail = null)
        {
            if (lease == null || !lease.IsActive) return false;
            lease.EndDetail = detail;
            if (ReferenceEquals(Active, lease)) Active = null;
            Finish(lease, reason, null);
            return true;
        }

        /// <summary>
        /// Asks the gates about the holder, each followed by the decision (<see cref="Verify"/>), including after the last.
        /// A refusal ends the lease Blocked with the gate's reason. True only when every gate allowed and the lease is
        /// still active and verified.
        /// </summary>
        internal bool CheckGates(LeaseCore lease)
        {
            if (lease == null || !lease.IsActive) return false;
            if (Gates.Count == 0) return true;
            switch (Gates.Veto(lease.Subject, lease.Source, Decision, lease, out string reason))
            {
                case GateVerdict.Allowed:
                    return true;
                case GateVerdict.Vetoed:
                    End(lease, MotionEnd.Blocked, reason);
                    return false;
                default:
                    return false; // the decision ended it (or it had ended)
            }
        }

        /// <summary>
        /// Still the active lease, the provider open (no shutdown pending), and <see cref="Authority"/> still allows it;
        /// otherwise ends it with that reason.
        /// </summary>
        internal bool Verify(LeaseCore lease)
        {
            if (lease == null || !lease.IsActive || !ReferenceEquals(Active, lease)) return false;
            bool closed = Closed;
            MotionEnd? lost = closed ? MotionEnd.Faulted : Authority?.Invoke(lease.Subject);
            if (!lost.HasValue) return true;
            End(lease, lost.Value, closed ? "Volund is unloading" : null);
            return false;
        }

        /// <summary>
        /// Measurements between ticks: never from inside a callback (no re-entrant sampling); the lease is verified first,
        /// so one whose player is gone, foreign or blocked is ended here rather than left for the watchdog; then
        /// <paramref name="measure"/> runs, deciding after each consumer sample itself. False when nothing was measured.
        /// </summary>
        internal bool TryMeasure(LeaseCore lease, Func<LeaseCore, bool> measure)
        {
            if (lease == null || !lease.IsActive || Guard.InCallback) return false;
            if (!Verify(lease)) return false;
            return measure(lease);
        }

        /// <summary>A holder's step threw: reported, and the lease ends <see cref="MotionEnd.Faulted"/> (once).</summary>
        internal void StepFaulted(LeaseCore lease, string error)
        {
            _warn($"Volund motion: the step of {lease.Source} threw {error}; its lease ends (Faulted) and the game moves the player again.");
            End(lease, MotionEnd.Faulted);
        }

        private void Finish(LeaseCore lease, MotionEnd reason, LeaseCore successor)
        {
            lease.IsActive = false;
            lease.EndReason = reason;
            try
            {
                _teardown?.Invoke(lease, reason, successor);
            }
            catch (Exception e)
            {
                _warn($"Volund motion: teardown after {reason} for {lease.Source} threw {e.GetType().Name}: {e.Message}");
            }
            if (lease.Ended == null) return;
            // The terminal path: nothing follows for this lease; whoever ended it takes the decision for what comes next.
            lease.Ended.Notify(Guard, reason, out string error);
            if (error != null)
                _warn($"Volund motion: the end notification of {lease.Source} ({reason}) threw {error}");
        }
    }
}
