namespace Bellhop.Execution;

/// <summary>How the renewal of a lease that ran out while an outcome write kept failing ended.</summary>
internal enum WriteRenewal
{
    /// <summary>The store no longer holds the job under the run's claim.</summary>
    Refused = 0,

    /// <summary>The store renewed the lease.</summary>
    Renewed = 1,

    /// <summary>The renewal threw or did not answer, so it may have been applied.</summary>
    Unknown = 2,
}
