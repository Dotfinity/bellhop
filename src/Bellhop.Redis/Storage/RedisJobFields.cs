using System.Collections.Immutable;
using System.Runtime.InteropServices;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

/// <summary>
/// The fields of a job's hash, as docs/redis-key-layout.md lays them out. Times are whole microseconds since the Unix
/// epoch and durations are ticks, both as decimal strings; a missing field is a value the job does not have.
/// </summary>
internal static class RedisJobFields
{
    /// <summary>
    /// A field list kept immutable in a static field, as the array the client takes; the client only reads it.
    /// </summary>
    public static RedisValue[] Read(ImmutableArray<RedisValue> fields) => ImmutableCollectionsMarshal.AsArray(fields)!;

    /// <summary>The job's sequence number in its namespace, which scores it in every index.</summary>
    public const string Sequence = "seq";

    public const string Name = "name";
    public const string Queue = "queue";
    public const string Priority = "priority";
    public const string Payload = "payload";

    /// <summary>The state, as the decimal value of <see cref="Jobs.JobState"/>.</summary>
    public const string State = "state";

    public const string CreatedAt = "created";
    public const string ScheduledAt = "scheduled";
    public const string RetryAt = "retry";
    public const string Attempt = "attempt";
    public const string MaxAttempts = "max-attempts";

    /// <summary>The retry delays in ticks, separated by commas.</summary>
    public const string RetryDelays = "retry-delays";

    /// <summary>The timeout in ticks.</summary>
    public const string Timeout = "timeout";

    public const string UniqueKey = "unique";
    public const string ConcurrencyKey = "concurrency";
    public const string RateLimitKey = "rate-limit";

    /// <summary>"1" for a LongRunning job; missing otherwise.</summary>
    public const string LongRunning = "long-running";

    public const string LeaseOwner = "lease-owner";
    public const string LeaseToken = "lease-token";
    public const string LeaseExpiresAt = "lease-expires";

    /// <summary>"1" once the job's cancellation was requested; missing otherwise.</summary>
    public const string CancellationRequested = "cancel";

    public const string ParentId = "parent";

    /// <summary>The continuation condition, as the decimal value of <see cref="Jobs.ContinuationCondition"/>.</summary>
    public const string Condition = "condition";

    public const string BatchId = "batch";
    public const string TraceParent = "traceparent";
    public const string TraceState = "tracestate";
    public const string CorrelationId = "correlation";

    /// <summary>The tags, packed (<see cref="RedisText.Pack"/>).</summary>
    public const string Tags = "tags";

    /// <summary>When the job last entered Enqueued.</summary>
    public const string EnqueuedAt = "enqueued";

    /// <summary>When the job's latest transition was recorded.</summary>
    public const string ChangedAt = "changed";

    /// <summary>How many times the job was claimed: the number in its latest lease token.</summary>
    public const string Claims = "claims";

    /// <summary>The latest progress fraction, as the round-trip text of a double.</summary>
    public const string Progress = "progress";

    public const string ProgressMessage = "progress-message";
    public const string ProgressAttempt = "progress-attempt";
    public const string ProgressAt = "progress-at";

    /// <summary>The size of the job's captured log, in bytes, as the log limit counts it.</summary>
    public const string LogSize = "log-size";

    /// <summary>The name of the recurring job whose occurrence started the job.</summary>
    public const string Recurring = "recurring";

    /// <summary>The id of the occurrence that started the job.</summary>
    public const string Occurrence = "occurrence";

    /// <summary>The start of the field of each parameter: the prefix, then the parameter's key; the value is its JSON.</summary>
    public const string ParameterPrefix = "p:";

    /// <summary>
    /// The start of the field that records an attempt's detachment: the prefix, then the attempt's lease token; the value
    /// is the decimal value of <see cref="Bellhop.Storage.AttemptDetachment"/>.
    /// </summary>
    public const string DetachmentPrefix = "detached:";
}
