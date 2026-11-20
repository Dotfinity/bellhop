namespace Bellhop.Jobs;

/// <summary>What <see cref="IJobClient.RequeueDeadLetteredAsync"/> did with the dead-lettered jobs that matched its filter.</summary>
/// <param name="Requeued">How many were enqueued again.</param>
/// <param name="SkippedStateChanged">
/// How many were skipped because they were no longer dead-lettered when their turn came: another call requeued or
/// deleted them meanwhile.
/// </param>
/// <param name="SkippedKeyHeld">
/// How many were left dead-lettered because another active job holds their unique key, including one requeued earlier
/// in the same call.
/// </param>
public sealed record DeadLetterRequeueResult(int Requeued, int SkippedStateChanged, int SkippedKeyHeld);
