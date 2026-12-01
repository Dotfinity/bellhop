using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Tests.TestSupport;

/// <summary>A job named sync-crm that always fails: at once, as a permanent failure, or by waiting until its token is cancelled.</summary>
/// <param name="Permanent">True throws <see cref="PermanentJobFailureException"/>, which dead-letters the job at once.</param>
/// <param name="Hangs">True waits until the run's token is cancelled, as by the job's timeout, and then throws.</param>
[JobName("sync-crm")]
public sealed record SyncCrm(bool Permanent = false, bool Hangs = false) : IJob;

public sealed class SyncCrmHandler : IJobHandler<SyncCrm>
{
    public async Task HandleAsync(SyncCrm job, JobContext ctx, CancellationToken ct)
    {
        if (job.Hangs)
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (ct.Register(() => cancelled.TrySetCanceled(ct)))
            {
                await cancelled.Task;
            }
        }

        throw job.Permanent ? new PermanentJobFailureException("the CRM refused the sync") : new InvalidOperationException("the CRM is down");
    }
}
