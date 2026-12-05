using System;

namespace Volund.Control
{
    internal sealed class LeaseCore
    {
        internal LeaseCore(object subject, Source source, Action<MotionEnd> ended)
        {
            Subject = subject;
            Source = source;
            Ended = ended == null ? null : new ConsumerAction<MotionEnd>(ended);
        }

        internal object Subject { get; }

        internal Source Source { get; }

        internal ConsumerAction<MotionEnd> Ended { get; }

        internal object Payload { get; set; }

        internal bool IsActive { get; set; }

        internal MotionEnd? EndReason { get; set; }

        internal string EndDetail { get; set; }
    }

    internal enum Admission
    {
        Admitted,

        Outranked,

        Duplicate,

        PaymentRefused,

        Busy,

        Invalid,

        Closed,

        Blocked,

        Vetoed,
    }

    internal sealed class MotionArbiter
    {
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

        internal CallbackGuard Guard { get; }

        internal ClaimGates Gates { get; }

        internal Func<LeaseCore, bool> Decision { get; }

        internal string LastRefusal { get; private set; }

        internal LeaseCore Active { get; private set; }

        internal bool Admitting => _admitting || Guard.InCallback;

        internal Func<object, MotionEnd?> Authority { get; set; }

        internal Func<object, string> AdmissionCheck { get; set; }

        private bool _closed;
        private bool _admitting;

        internal bool Closed => _closed || Guard.ShutdownPending;

        internal void Close() => _closed = true;

        internal void Reopen()
        {
            _closed = false;
            Guard.Reopen();
        }

        internal Admission TryStart(object subject, Source source, Action<MotionEnd> ended, Func<bool> tryPay, out LeaseCore lease) =>
            TryStart(subject, source, ended, tryPay, null, null, out lease);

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

        private object _admitSubject;
        private Source _admitSource;
        private static readonly Func<MotionArbiter, bool> s_redecide = a => a.Decide(a._admitSubject, a._admitSource) == Admission.Admitted;

        private Admission WhyStopped(object subject, Source source)
        {
            Admission d = Decide(subject, source);
            return d == Admission.Admitted ? Admission.Invalid : d;
        }

        internal MotionEnd? LastAuthority { get; private set; }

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

        internal bool End(LeaseCore lease, MotionEnd reason, string detail = null)
        {
            if (lease == null || !lease.IsActive) return false;
            lease.EndDetail = detail;
            if (ReferenceEquals(Active, lease)) Active = null;
            Finish(lease, reason, null);
            return true;
        }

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
                    return false;
            }
        }

        internal bool Verify(LeaseCore lease)
        {
            if (lease == null || !lease.IsActive || !ReferenceEquals(Active, lease)) return false;
            bool closed = Closed;
            MotionEnd? lost = closed ? MotionEnd.Faulted : Authority?.Invoke(lease.Subject);
            if (!lost.HasValue) return true;
            End(lease, lost.Value, closed ? "Volund is unloading" : null);
            return false;
        }

        internal bool TryMeasure(LeaseCore lease, Func<LeaseCore, bool> measure)
        {
            if (lease == null || !lease.IsActive || Guard.InCallback) return false;
            if (!Verify(lease)) return false;
            return measure(lease);
        }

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
            lease.Ended.Notify(Guard, reason, out string error);
            if (error != null)
                _warn($"Volund motion: the end notification of {lease.Source} ({reason}) threw {error}");
        }
    }
}
