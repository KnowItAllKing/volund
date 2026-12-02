namespace Volund.Contracts;

/// <summary>A network object identifier valid within the current world session.</summary>
public readonly struct ObjectKey : System.IEquatable<ObjectKey>
{
    /// <summary>Copies the full user ID and object counter.</summary>
    public ObjectKey(long user, uint id) { User = user; Id = id; }
    /// <summary>Creating user's full ID.</summary>
    public long User { get; }
    /// <summary>Object counter.</summary>
    public uint Id { get; }
    /// <summary>True for a non-empty identifier.</summary>
    public bool IsValid => User != 0 || Id != 0;
    /// <summary>Equal when both the creating user and the object counter are equal.</summary>
    public bool Equals(ObjectKey other) => User == other.User && Id == other.Id;
    /// <inheritdoc/>
    public override bool Equals(object value) => value is ObjectKey other && Equals(other);
    /// <summary>Mixes both fields, so keys from one creator spread across hash buckets.</summary>
    public override int GetHashCode()
    {
        unchecked
        {
            ulong mixed = (ulong)User * 0x9E3779B97F4A7C15UL ^ Id * 0xC2B2AE3D27D4EB4FUL;
            mixed ^= mixed >> 29;
            return (int)mixed ^ (int)(mixed >> 32);
        }
    }
    /// <summary>Compare two identifiers.</summary>
    public static bool operator ==(ObjectKey a, ObjectKey b) => a.Equals(b);
    /// <summary>Compare two identifiers.</summary>
    public static bool operator !=(ObjectKey a, ObjectKey b) => !a.Equals(b);
    /// <inheritdoc/>
    public override string ToString() => User + ":" + Id;
}
