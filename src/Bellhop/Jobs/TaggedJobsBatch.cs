namespace Bellhop.Jobs;

/// <summary>
/// What one bulk action by tag did to the jobs that had the tag when it started, and where the next action goes on when
/// it took as many jobs as one action takes.
/// </summary>
/// <param name="Changed">The jobs the action changed.</param>
/// <param name="Skipped">
/// The jobs it left unchanged, because the action was not allowed in the job's state at its step, the job was gone, or
/// its unique key was held.
/// </param>
/// <param name="SkippedKeyHeld">The part of <paramref name="Skipped"/> that a requeue refused because another active job holds the unique key.</param>
/// <param name="Next">
/// The last job the action looked at, when it took as many jobs as one action takes and more may carry the tag; an
/// action that starts after it goes on with them. Null when no job was left.
/// </param>
internal sealed record TaggedJobsBatch(int Changed, int Skipped, int SkippedKeyHeld, JobId? Next)
{
    /// <summary>Whether the action stopped at its bound with jobs that may carry the tag left.</summary>
    public bool More => Next is not null;
}
