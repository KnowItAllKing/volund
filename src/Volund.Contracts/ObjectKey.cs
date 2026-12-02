namespace Volund.Contracts;

/// <summary>A network object identifier valid within the current world session.</summary>
public readonly struct ObjectKey
{
    /// <summary>Copies the full user ID and object counter.</summary>
    public ObjectKey(long user, uint id) { User = user; Id = id; }
    /// <summary>Creating user's full ID.</summary>
    public long User { get; }
    /// <summary>Object counter.</summary>
    public uint Id { get; }
    /// <summary>True for a non-empty identifier.</summary>
    public bool IsValid => User != 0 || Id != 0;
}
