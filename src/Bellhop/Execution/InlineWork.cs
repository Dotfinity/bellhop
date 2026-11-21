using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Execution;

/// <summary>
/// A job stored enqueued that Inline execution runs in the call that created or released it, with what the runner
/// needs before it claims the job: its name and queue for the logs, and its concurrency key to defer it behind a holder.
/// </summary>
internal sealed record InlineWork(JobId Id, string Name, string Queue, string? ConcurrencyKey)
{
    public static InlineWork Of(JobInfo job) => new(job.Id, job.Name, job.Queue, job.ConcurrencyKey);

    public static InlineWork Of(JobId id, NewJob request) => new(id, request.Name, request.Queue, request.ConcurrencyKey);
}
