namespace Bellhop.Jobs;

/// <summary>What one bounded bulk requeue did, and where the next call goes on when it stopped at its bound.</summary>
/// <param name="Result">The jobs requeued and skipped.</param>
/// <param name="Next">
/// The last id the call looked at, when its bound stopped it and more dead-lettered jobs match; a call that starts
/// after it goes on with them. Null when no match was left.
/// </param>
internal sealed record DeadLetterRequeueBatch(DeadLetterRequeueResult Result, JobId? Next)
{
    /// <summary>Whether the bound stopped the call with matching jobs left.</summary>
    public bool More => Next is not null;
}
