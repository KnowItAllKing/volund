using System;
using System.Numerics;

namespace Volund.Contracts;

/// <summary>World-space measurements. Contact and wind spans are valid only during this physics step.</summary>
public ref struct Frame
{
    /// <summary>Fixed step, seconds.</summary>
    public float Dt { get; internal set; }
    /// <summary>Monotonic simulation time, seconds.</summary>
    public double Time { get; internal set; }
    /// <summary>The player's position (feet).</summary>
    public Vector3 Position { get; internal set; }
    /// <summary>The body's centre.</summary>
    public Vector3 Center { get; internal set; }
    /// <summary>The body's actual velocity after the preceding physics step.</summary>
    public Vector3 Velocity { get; internal set; }
    /// <summary>True when this lease's previous step returned Drive (<see cref="PreviousCommand"/> is then valid).</summary>
    public bool HasPreviousCommand { get; internal set; }
    /// <summary>The velocity this lease drove on its previous step (before engine gravity, if <see cref="PreviousBody"/> was EngineGravity).</summary>
    public Vector3 PreviousCommand { get; internal set; }
    /// <summary>The body mode of the previous Drive.</summary>
    public BodyMode PreviousBody { get; internal set; }
    /// <summary>
    /// True when the previous Drive was on the immediately preceding physics tick and its physics step has run, so
    /// <see cref="Velocity"/> and the contacts are that step's result. Volund keeps at most 32 contacts.
    /// </summary>
    public bool PreviousCommandFresh { get; internal set; }
    /// <summary>
    /// True when the previous Drive's physics step has not run yet (a measurement taken inside the physics tick that
    /// wrote it, before the solve). Its result arrives in the next step's frame; a holder must not treat the missing
    /// contacts as "no collision".
    /// </summary>
    public bool PreviousStepPending { get; internal set; }
    /// <summary>World gravity, m/s².</summary>
    public Vector3 Gravity { get; internal set; }
    /// <summary>The game's ground test (recent ground contact).</summary>
    public bool OnGround { get; internal set; }
    /// <summary>
    /// Seconds since the body last touched the ground, as of the end of the previous tick (0 while in contact). Unlike
    /// <see cref="OnGround"/>, which stays true for 0.2 s after the last contact, this tells a controller at once
    /// that the body has left a ledge or crest.
    /// </summary>
    public float GroundContactAge { get; internal set; }
    /// <summary>The last ground contact normal the game recorded.</summary>
    public Vector3 GroundNormal { get; internal set; }
    /// <summary>Velocity at the player's feet of the moving body the player last stood on, while <see cref="OnGround"/>
    /// is true (this includes its 0.2 s grace after leaving the ground). Zero on static ground, while OnGround is false,
    /// or when the game does not expose that body.</summary>
    public Vector3 SupportVelocity { get; internal set; }
    /// <summary>Movement input, world space (the game's move direction, length 0..1).</summary>
    public Vector3 Input { get; internal set; }
    /// <summary>The player's facing (forward vector).</summary>
    public Vector3 Facing { get; internal set; }
    /// <summary>Crouching.</summary>
    public bool Crouching { get; internal set; }
    /// <summary>The player's own run speed, m/s.</summary>
    public float RunSpeed { get; internal set; }
    /// <summary>Which game branch this step replaces or precedes.</summary>
    public MotionBranch Branch { get; internal set; }
    /// <summary>The body is in swim depth.</summary>
    public bool InSwimDepth { get; internal set; }
    /// <summary>Whether InWater was available for this measurement.</summary>
    public bool WaterContactKnown { get; internal set; }
    /// <summary>Touching water at any positive depth. Check WaterContactKnown first. False while standing on a ship.</summary>
    public bool InWater { get; internal set; }
    /// <summary>The game counts the player as swimming (in swim depth, or within its grace period after leaving it).</summary>
    public bool Swimming { get; internal set; }
    /// <summary>Sum of the wind sources' accelerations at <see cref="Center"/>, m/s², after per-player scaling. While the
    /// previous Drive used LowSlide or SupportedSlide and the player-pose service is usable, each source is multiplied by
    /// its crouch factor. No other stance factor applies.</summary>
    public Vector3 Wind { get; internal set; }
    /// <summary>Contacts from the previous fresh Drive solve.</summary>
    public ReadOnlySpan<Contact> Contacts { get; internal set; }
    /// <summary>Wind accelerations in rank order.</summary>
    public ReadOnlySpan<WindContribution> WindSources { get; internal set; }
}

/// <summary>A solved contact from the preceding Drive.</summary>
public readonly struct Contact
{
    internal Contact(Vector3 normal, Vector3 surfaceVelocity, float massRatio, bool ground) =>
        (Normal, SurfaceVelocity, MassRatio, Ground) = (normal, surfaceVelocity, massRatio, ground);

    /// <summary>Unit normal pointing toward the player.</summary>
    public Vector3 Normal { get; }
    /// <summary>Surface velocity in m/s at the contact.</summary>
    public Vector3 SurfaceVelocity { get; }
    /// <summary>Player mass divided by surface mass, or zero for a static or kinematic surface.</summary>
    public float MassRatio { get; }
    /// <summary>Whether the game counts this contact as ground.</summary>
    public bool Ground { get; }
}

/// <summary>One registered wind acceleration at the player.</summary>
public readonly struct WindContribution
{
    internal WindContribution(string pluginGuid, string name, int priority, Vector3 acceleration) =>
        (PluginGuid, Name, Priority, Acceleration) = (pluginGuid, name, priority, acceleration);

    /// <summary>GUID of the wind provider.</summary>
    public string PluginGuid { get; }
    /// <summary>Local name of its wind source.</summary>
    public string Name { get; }
    /// <summary>Source priority used to rank contributions.</summary>
    public int Priority { get; }
    /// <summary>World-space acceleration in m/s².</summary>
    public Vector3 Acceleration { get; }
}

/// <summary>Compute one command during the guarded physics callback. Frame spans expire on return.</summary>
public delegate Command Step(in Frame frame);
