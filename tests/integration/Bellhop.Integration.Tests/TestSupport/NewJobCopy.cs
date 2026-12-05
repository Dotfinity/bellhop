using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>Copies a <see cref="NewJob"/> with another unique key or other parameters, for a decorator that drops them.</summary>
internal static class NewJobCopy
{
    public static NewJob With(NewJob job, string? uniqueKey, IReadOnlyDictionary<string, string>? parameters) =>
        new(
            job.Name,
            job.Payload,
            job.Queue,
            job.Priority,
            job.ScheduledAt,
            job.Delay,
            job.ParentId,
            job.TraceParent,
            job.TraceState,
            job.MaxAttempts,
            job.RetryDelays,
            job.Timeout,
            uniqueKey,
            job.DuplicatePolicy,
            job.ConcurrencyKey,
            job.RateLimitKey,
            job.IsLongRunning,
            job.Tags,
            job.CorrelationId,
            parameters);
}
