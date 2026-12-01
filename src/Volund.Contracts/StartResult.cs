namespace Volund.Contracts;

/// <summary>Outcome when admission returns.</summary>
public enum StartState
{
    /// <summary>No lease was admitted.</summary>
    Refused,
    /// <summary>The admitted lease still holds the player.</summary>
    Started,
    /// <summary>The admitted lease has already delivered its end notification.</summary>
    EndedImmediately,
}

/// <summary>Why this claim did not acquire a lease.</summary>
public enum Refusal
{
    /// <summary>Admission succeeded.</summary>
    None,
    /// <summary>Invalid source or step.</summary>
    InvalidClaim,
    /// <summary>Payment declined or threw.</summary>
    PaymentRefused,
    /// <summary>A higher-ranked holder kept control.</summary>
    Outranked,
    /// <summary>The claimant already holds this player.</summary>
    Duplicate,
    /// <summary>Another admission is in progress.</summary>
    Busy,
    /// <summary>The provider is closing or closed.</summary>
    Shutdown,
    /// <summary>The player or body cannot be driven.</summary>
    Blocked,
    /// <summary>A registered gate vetoed the claim.</summary>
    ClaimGate,
    /// <summary>No valid locally owned player.</summary>
    NotOwner,
    /// <summary>The motion service is unavailable or failed to prepare the lease.</summary>
    ServiceUnusable,
    /// <summary>Claim attempted from a Volund callback.</summary>
    InCallback,
}

/// <summary>An admission snapshot. Lease is present for both paid outcomes, including an immediate end.</summary>
public readonly struct StartResult<TLease> where TLease : class
{
    internal StartResult(StartState state, TLease lease, Refusal reason, string detail) =>
        (State, Lease, Reason, Detail) = (state, lease, reason, detail);

    /// <summary>State at return from admission.</summary>
    public StartState State { get; }
    /// <summary>Admitted lease, or null on refusal.</summary>
    public TLease Lease { get; }
    /// <summary>Refusal category, or None after admission.</summary>
    public Refusal Reason { get; }
    /// <summary>Gate or state text when available.</summary>
    public string Detail { get; }
}
