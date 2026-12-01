using System;
using System.Numerics;
using Volund.Contracts;

namespace GliderExample;

public sealed class Glide
{
    public int Charges { get; private set; }
    public float MaxDescent { get; set; }
    public void Refill(int charges) => Charges = charges;

    public bool TryPay()
    {
        if (Charges <= 0) return false;
        Charges--;
        return true;
    }

    public Command Step(in Frame frame)
    {
        if (frame.OnGround || frame.InWater || frame.InSwimDepth || frame.Swimming)
            return Command.Finish();

        var up = Vector3.UnitY;
        var input = frame.Input - up * Vector3.Dot(frame.Input, up);
        float vertical = Vector3.Dot(frame.Velocity + frame.Gravity * frame.Dt, up);
        var velocity = input * frame.RunSpeed + up * Math.Max(-MaxDescent, vertical);
        return Command.Drive(velocity, BodyMode.ControllerGravity, Command.GameFriction,
            FallMode.Vanilla, MotionPose.Airborne);
    }
}
