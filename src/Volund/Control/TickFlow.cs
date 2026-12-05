using System;

namespace Volund.Control
{
    internal enum StepKind
    {
        Finish = 0,
        Walk,
        Drive,
    }

    internal interface ITickPort
    {
        bool Measure(LeaseCore lease);

        bool Step(LeaseCore lease, out string error);

        StepKind LastStep { get; }

        void ApplyDrive();

        void ApplyWalk();

        bool GameMayRun();

        void Refuse();
    }

    internal static class TickFlow
    {
        internal static bool BeforeMotion(MotionArbiter arbiter, LeaseCore lease, ITickPort port)
        {
            if (!arbiter.Verify(lease)) return Refuse(port);
            if (arbiter.Gates.Count == 0) return true;
            return arbiter.CheckGates(lease) || AfterEnd(port);
        }

        internal static bool Branch(MotionArbiter arbiter, LeaseCore lease, ITickPort port)
        {
            if (!arbiter.Verify(lease)) return Refuse(port);
            if (!port.Measure(lease)) return AfterEnd(port);
            bool go = port.Step(lease, out string error);
            if (error != null)
            {
                arbiter.StepFaulted(lease, error);
                return AfterEnd(port);
            }
            if (!go) return AfterEnd(port);
            switch (port.LastStep)
            {
                case StepKind.Drive:
                    port.ApplyDrive();
                    return false;
                case StepKind.Walk:
                    port.ApplyWalk();
                    return true;
                default:
                    arbiter.End(lease, MotionEnd.Released);
                    return AfterEnd(port);
            }
        }

        internal static bool AfterEnd(ITickPort port) => port.GameMayRun() || Refuse(port);

        private static bool Refuse(ITickPort port)
        {
            port.Refuse();
            return false;
        }
    }
}
