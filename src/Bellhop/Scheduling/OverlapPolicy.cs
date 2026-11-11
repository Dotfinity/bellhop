namespace Bellhop.Scheduling;

/// <summary>What a recurring job does when an occurrence falls due while an earlier one has not finished.</summary>
public enum OverlapPolicy
{
    /// <summary>The default: the new occurrence starts nothing and is recorded as skipped.</summary>
    Skip = 0,

    /// <summary>The new occurrence waits until the earlier ones finish, up to a maximum number waiting.</summary>
    Queue = 1,

    /// <summary>The new occurrence starts at once, beside the earlier ones.</summary>
    Allow = 2,

    /// <summary>The earlier occurrence's job is cancelled and the new occurrence starts.</summary>
    CancelPrevious = 3,
}
