namespace Bellhop.Jobs;

/// <summary>What an enqueue or schedule call through <see cref="IJobClient"/> did.</summary>
/// <param name="JobId">
/// The id of the job the call created or, when <paramref name="WasDuplicate"/> is true, of the active job that already
/// held the call's unique key.
/// </param>
/// <param name="WasDuplicate">
/// True when the call's unique key was held by an active job, so no job was created and <paramref name="JobId"/> is
/// that job's; false when the call created a job.
/// </param>
public sealed record EnqueueResult(JobId JobId, bool WasDuplicate);
