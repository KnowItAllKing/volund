using System;
using System.Numerics;
using C = Volund.Contracts;
#if VOLUND_TEST_KIT
using NativeFrame = Volund.Testing.KitFrame;
using NativeCommand = Volund.Testing.KitCommand;
namespace Volund.Testing;
#else
using NativeFrame = Volund.MotionFrame;
using NativeCommand = Volund.MotionCommand;
namespace Volund.Game;
#endif

// One buffer per lease. Arrays grow only when this lease sees a new high-water mark.
internal sealed class ContractAdapter
{
    private C.Contact[] contacts = Array.Empty<C.Contact>();
    private C.WindContribution[] wind = Array.Empty<C.WindContribution>();

#if VOLUND_TEST_KIT
    private static Vector3 Read(Vector3 v) => v;
    private static Vector3 Write(Vector3 v) => v;
#else
    private static Vector3 Read(UnityEngine.Vector3 v) => new Vector3(v.x, v.y, v.z);
    private static UnityEngine.Vector3 Write(Vector3 v) => new UnityEngine.Vector3(v.X, v.Y, v.Z);
#endif

    internal C.Frame Measure(in NativeFrame frame)
    {
        if (contacts.Length < frame.ContactCount) Array.Resize(ref contacts, frame.ContactCount);
        for (int i = 0; i < frame.ContactCount; i++)
        {
            var c = frame.ContactAt(i);
            contacts[i] = new C.Contact(Read(c.Normal), Read(c.SurfaceVelocity), c.MassRatio, c.Ground);
        }
        if (wind.Length < frame.WindCount) Array.Resize(ref wind, frame.WindCount);
        for (int i = 0; i < frame.WindCount; i++)
        {
            var w = frame.WindAt(i);
            wind[i] = new C.WindContribution(w.Source.PluginGuid, w.Source.Name, w.Source.Priority, Read(w.Acceleration));
        }
        return new C.Frame
        {
            Dt = frame.Dt,
            Time = frame.Time,
            Position = Read(frame.Position),
            Center = Read(frame.Center),
            Velocity = Read(frame.Velocity),
            HasPreviousCommand = frame.HasPreviousCommand,
            PreviousCommand = Read(frame.PreviousCommand),
            PreviousBody = (C.BodyMode)frame.PreviousBody,
            PreviousCommandFresh = frame.PreviousCommandFresh,
            PreviousStepPending = frame.PreviousStepPending,
            Gravity = Read(frame.Gravity),
            OnGround = frame.OnGround,
            GroundContactAge = frame.GroundContactAge,
            GroundNormal = Read(frame.GroundNormal),
            SupportVelocity = Read(frame.SupportVelocity),
            Input = Read(frame.Input),
            Facing = Read(frame.Facing),
            Crouching = frame.Crouching,
            RunSpeed = frame.RunSpeed,
            Branch = (C.MotionBranch)frame.Branch,
            InSwimDepth = frame.InSwimDepth,
            WaterContactKnown = frame.WaterContactKnown,
            InWater = frame.InWater,
            Swimming = frame.Swimming,
            Wind = Read(frame.Wind),
            Contacts = contacts.AsSpan(0, frame.ContactCount),
            WindSources = wind.AsSpan(0, frame.WindCount),
        };
    }

    internal static NativeCommand Convert(C.Command c) => c.Kind switch
    {
        C.Command.Kinds.Walk => NativeCommand.Walk(Write(c.Velocity)),
        C.Command.Kinds.Drive => NativeCommand.Drive(Write(c.Velocity), (BodyMode)c.Body, c.Friction,
            (FallMode)c.Fall, (MotionPose)c.Pose),
        C.Command.Kinds.Finish => NativeCommand.Finish(),
        _ => default,
    };
}
