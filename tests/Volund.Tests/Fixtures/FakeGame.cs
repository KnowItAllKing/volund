// A stand-in for the game, compiled by the tests with different symbols:
//   (none)               matches FixtureDependencies
//   METHOD_REMOVED       Character.UpdateWalking is gone
//   PARAMS_CHANGED       Character.ApplyGroundForce gained a parameter
//   FIELD_TYPE_CHANGED   Character.m_speed is a double
//   BODY_CHANGED         Character.UpdateWalking has a different body, same signature
//   LANDMARK_REMOVED     the animator parameter name is no longer in Character's code
namespace UnityEngine
{
    public struct Vector3 { public float x, y, z; }
}

public sealed class GameVersion
{
    public GameVersion(int major, int minor, int patch) { }
}

public abstract class Version
{
    public static GameVersion CurrentVersion { get; } = new GameVersion(9, 8, 7);
}

public class Character
{
#if LANDMARK_REMOVED
    private static readonly string s_forward = "forward_speed_v2";
#else
    private static readonly string s_forward = "forward_speed";
#endif

    protected UnityEngine.Vector3 m_moveDir;

#if FIELD_TYPE_CHANGED
    private double m_speed;
#else
    private float m_speed;
#endif

    public int Count { get; set; }

    public static bool IsReady() => s_forward != null;

#if NO_BODY
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
    private extern void UpdateWalking(float dt);
#elif !METHOD_REMOVED
    private void UpdateWalking(float dt)
    {
#if BODY_CHANGED
        if (IsReady()) m_speed = dt * 3f;
#else
        m_speed = dt * 2f;
#endif
    }
#endif

#if PARAMS_CHANGED
    private void ApplyGroundForce(ref UnityEngine.Vector3 vel, UnityEngine.Vector3 targetVel, float scale) { }
#else
    private void ApplyGroundForce(ref UnityEngine.Vector3 vel, UnityEngine.Vector3 targetVel) { }
#endif
}
