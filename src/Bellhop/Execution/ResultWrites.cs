using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Execution;

/// <summary>The success write of a run, with its result where the store keeps results, for the claim loop and inline runs.</summary>
internal static class ResultWrites
{
    /// <summary>
    /// Marks the job succeeded, storing the run's result with it when there is one and the store reports
    /// <see cref="StoreCapabilities.ResultStorage"/>. The capabilities are read in this call, so a failed read is handled
    /// as the success write's failure.
    /// </summary>
    public static async Task<ResolvedContinuations?> MarkSucceededAsync(
        IJobStore store, JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult? result)
    {
        // Not cancelled by the caller: the run has ended, and the store must hear how.
        if (result is not null
            && (await store.GetCapabilitiesAsync(CancellationToken.None).ConfigureAwait(false)).HasFlag(StoreCapabilities.ResultStorage))
        {
            return await store.MarkJobSucceededWithResultAsync(jobId, leaseToken, node, parameters, result, CancellationToken.None)
                .ConfigureAwait(false);
        }

        return await store.MarkJobSucceededAsync(jobId, leaseToken, node, parameters, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Warns, once the success write was accepted, that the run's result was larger than the limit.</summary>
    public static void ReportDropped(ILogger logger, JobInfo job, StoredResult? result, long limit)
    {
        if (result is { DroppedForSize: true, Size: var size })
        {
            BellhopLog.JobResultDroppedForSize(logger, job.Id, job.Name, size, limit);
        }
    }
}
