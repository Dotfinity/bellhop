using Bellhop.Attributes;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Microsoft.Extensions.Logging;

namespace Bellhop;

/// <summary>
/// The options of a Bellhop node. They are read from the <c>Bellhop</c> configuration section and can be set in code
/// with <see cref="BellhopBuilder.Configure(Action{BellhopOptions})"/>; a value set in code wins over configuration.
/// </summary>
/// <remarks>
/// They are validated when the host starts, so an invalid value fails the start rather than the first use. In
/// configuration, a duration is .NET TimeSpan text such as <c>00:00:01</c>; a bare number is read as days.
/// Queues, concurrency and the LongRunning limit belong to the worker: see <see cref="BellhopWorkerOptions"/>.
/// </remarks>
public sealed class BellhopOptions
{
    /// <summary>The configuration section the options are read from.</summary>
    public const string SectionName = "Bellhop";

    /// <summary>How often an idle worker polls the store when nothing wakes it; 1 second by default, at most 1 day.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a worker's claim on a job lasts without a renewal; 60 seconds by default, at least 1 second and at most
    /// 1 day. The worker renews it every LeaseDuration / 3 while the handler runs. It is also how long a job whose node
    /// crashed waits before it can run again, and so the window in which a job may run twice.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a worker node may go without a heartbeat, by the store's clock, before it is treated as lost; 5 minutes
    /// by default, at least 1 second and at most 1 day. A lost node's handlers no longer keep jobs from being marked
    /// Unroutable. A worker node sends a heartbeat every LeaseDuration / 3, or every NodeLostAfter / 3 when that is
    /// shorter. A node that stops counts until this has passed since its last heartbeat, so a rolling deploy does not
    /// look like a cluster without the node's handlers. Set the same value on every node: each node judges the others
    /// by its own value, so a node with a value shorter than another's heartbeat interval sees that node as lost
    /// between its heartbeats, and parks jobs only that node can run until its next heartbeat returns them.
    /// </summary>
    public TimeSpan NodeLostAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long an enqueued job waits, by the store's clock, before it is marked Unroutable when no live worker node has
    /// a handler for its name; 5 minutes by default, at least 1 second and at most 1 day. The wait starts when the job
    /// last entered Enqueued. An Unroutable job is not failed, retried or deleted, and is enqueued again once a running
    /// worker node has a handler for its name.
    /// </summary>
    public TimeSpan UnroutableAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether the node applies the store's embedded schema migrations when it starts; true by default, in every
    /// environment. When false, a node runs on the expected schema or the one before it and fails to start on an
    /// older one, whose message says where the store's migration script is.
    /// </summary>
    public bool AutoMigrate { get; set; } = true;

    /// <summary>
    /// The payload size, in bytes, above which creating a job logs a warning that gives its size; 64 KB (65,536 bytes)
    /// by default. The size is the UTF-8 length of the serialized payload. At least 1, and at most
    /// <see cref="PayloadHardLimit"/>.
    /// </summary>
    public long PayloadSoftLimit { get; set; } = 64 * 1024;

    /// <summary>
    /// The payload size, in bytes, above which creating a job fails with <see cref="JobPayloadTooLargeException"/> and
    /// stores nothing; 1 MB (1,048,576 bytes) by default. The size is the UTF-8 length of the serialized payload.
    /// </summary>
    public long PayloadHardLimit { get; set; } = 1024 * 1024;

    /// <summary>
    /// The lowest level of the log lines a job writes through its context's logger that are kept with the job;
    /// <see cref="LogLevel.Information"/> by default, and <see cref="LogLevel.None"/> keeps none. This preview does not
    /// keep log lines yet; the option only holds the setting.
    /// </summary>
    public LogLevel CapturedLogLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// The most log text, in bytes, kept per job; 256 KB (262,144 bytes) by default, at least 1. This preview does not
    /// keep log lines yet; the option only holds the setting.
    /// </summary>
    public long CapturedLogLimit { get; set; } = 256 * 1024;

    /// <summary>
    /// How many attempts a job gets in all, the first one included, before it is dead-lettered; 5 by default, at least 1.
    /// A job type's <see cref="RetryAttribute"/> or fluent <see cref="JobMetadataBuilder.Retry(int)"/>, and
    /// <see cref="EnqueueOptions.MaxAttempts"/>, win over it. It is stored with each job when the job is created.
    /// </summary>
    public int MaxAttempts { get; set; } = RetryBackoff.DefaultMaxAttempts;

    /// <summary>
    /// The waits after a job's failed attempts: the first after attempt 1, the second after attempt 2, and the last one
    /// after every later attempt. Null, the default, means 10 s, 1 min, 5 min and 30 min. Each wait is spread by up to a
    /// fifth either way, so jobs that fail together come back at different times. From 1 to 100 delays, each from zero
    /// to 30 days. A job type's delays and <see cref="EnqueueOptions.RetryDelays"/> win over these. They are stored with
    /// each job when the job is created. Assign a new list to replace the configured one: configuration and code are not merged.
    /// </summary>
    public IReadOnlyList<TimeSpan>? RetryDelays { get; set; }
}
