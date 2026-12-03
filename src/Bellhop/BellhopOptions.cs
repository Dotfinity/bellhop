using Bellhop.Attributes;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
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

    /// <summary>
    /// Which namespace of the store this node works in; "default" by default. Applications that share one store each set
    /// their own, and every node of one application sets the same. A node sees and claims only its namespace's jobs and
    /// recurring jobs, and judges only its namespace's nodes; queue pauses, the maintenance pause, throttles and alerts
    /// are shared by the whole store, by name. Recurring job names are unique across the store. It is read when the
    /// node starts. Changing it moves the application to an empty namespace: its stored jobs and recurring jobs stay
    /// in the old one.
    /// </summary>
    /// <remarks>
    /// 1 to 32 lowercase letters a-z, digits 0-9 or underscores, starting with a letter (<see cref="StoreNamespace.IsValid"/>).
    /// Set it only once every node of every application sharing the store runs a release that knows it: a node of an
    /// earlier release sees every namespace's jobs. A node with another namespace than the default refuses to start
    /// while such a node is alive, and with a store that does not keep namespaces
    /// (<see cref="StoreCapabilities.Namespaces"/>).
    /// </remarks>
    public string Namespace { get; set; } = StoreNamespace.Default;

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
    /// How far this node's clock may be from the store's clock, ahead or behind, before the node logs a warning that
    /// names the measured difference; 5 seconds by default, at least 1 second and at most 1 day. Bellhop decides due
    /// times, claims and lease expiry by the store's clock, so a skewed node keeps working; the warning points at a node
    /// whose clock is not synchronised. A worker node measures at every heartbeat, and every node at every health check run.
    /// </summary>
    public TimeSpan ClockSkewThreshold { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How late, by the store's clock, a recurring job's trigger may run after a due instant for the instant to be on
    /// time; 60 seconds by default, at least 1 second and at most 1 day. An instant the trigger reaches later than this is
    /// missed, and the job's misfire policy decides what is done about it, as is every due instant but the most recent:
    /// a later one fell due before any trigger ran it. An on-time instant gets its occurrence whatever the policy. Worker
    /// nodes trigger about every <see cref="PollInterval"/>, so keep it well above that, and
    /// set the same value on every node: each node's trigger judges by its own value.
    /// </summary>
    public TimeSpan MisfireThreshold { get; set; } = TimeSpan.FromSeconds(60);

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
    /// <remarks>
    /// A store may lower the default: the Redis store's is 256 KB (262,144 bytes), as it keeps every payload in the
    /// server's memory. A value set in configuration or code applies on every store.
    /// </remarks>
    public long PayloadHardLimit { get; set; } = 1024 * 1024;

    /// <summary>
    /// The result size, in bytes, above which a job's result is not stored: the job still succeeds, a warning gives the
    /// result's size, and the job keeps only the mark that its result was dropped. 1 MB (1,048,576 bytes) by default.
    /// The size is the UTF-8 length of the serialized result; one exactly at the limit is stored. At least 1.
    /// </summary>
    public long ResultSizeLimit { get; set; } = 1024 * 1024;

    /// <summary>
    /// The lowest level of the log lines written during a job's run, through its context's logger or any other logger of
    /// the application's logger factory, that are kept with the job; <see cref="LogLevel.Information"/> by default, and
    /// <see cref="LogLevel.None"/> keeps none for any job. The factory's filter rules apply first, so a level they filter
    /// out is not kept either. <see cref="CaptureLogsAttribute"/> turns capture off for one job type.
    /// </summary>
    public LogLevel CapturedLogLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// The most log text, in bytes, kept per job across all of its attempts; 256 KB (262,144 bytes) by default, at least
    /// 1. A line counts the UTF-8 bytes of its category, message, exception and property keys and values. The first lines
    /// are kept: the first line that does not fit, and every line after it, is dropped, and the log is marked as
    /// truncated.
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

    /// <summary>
    /// How long a job may wait to be claimed, by the store's clock, before the health check reports the node Degraded;
    /// 60 seconds by default, at least 1 second and at most 1 day. The wait is the longest of the enqueued jobs in queues
    /// that are not paused, counted from when each last entered Enqueued.
    /// </summary>
    public TimeSpan SchedulingLagThreshold { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How many jobs this node may dead-letter within <see cref="DeadLetterGrowthWindow"/> before the health check
    /// reports it Degraded: more than this many degrade it. 100 by default, from 0 to 100,000.
    /// </summary>
    public int DeadLetterGrowthThreshold { get; set; } = 100;

    /// <summary>
    /// The sliding window in which <see cref="DeadLetterGrowthThreshold"/> counts dead letters; 15 minutes by default, at
    /// least 1 second and at most 1 day.
    /// </summary>
    public TimeSpan DeadLetterGrowthWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How many of this node's attempts may fail within <see cref="FailureWindow"/> before the health check reports it
    /// Degraded: more than this many degrade it. An attempt fails when its job throws, including the attempt that
    /// dead-letters it. 50 by default, from 0 to 100,000.
    /// </summary>
    public int FailureThreshold { get; set; } = 50;

    /// <summary>
    /// The sliding window in which <see cref="FailureThreshold"/> counts failed attempts; 5 minutes by default, at least
    /// 1 second and at most 1 day.
    /// </summary>
    public TimeSpan FailureWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How many worker nodes of this node's <see cref="Namespace"/> must have sent a heartbeat within
    /// <see cref="NodeLostAfter"/> for a worker node's health check to pass; fewer report every worker node Unhealthy
    /// at once. 1 by default, which never fails because the reporting node counts itself; from 1 to 1,000. Nodes
    /// without the worker neither check nor count.
    /// </summary>
    public int MinNodesAlive { get; set; } = 1;

    /// <summary>
    /// How many health check runs in a row must pass before a Degraded node reports Healthy again; 3 by default, from 1
    /// to 100. A node starts Unhealthy, and the first run that passes after it was Unhealthy reports Degraded and counts
    /// as the first of these runs. Each time the health check service runs the check is one run.
    /// </summary>
    public int HealthyAfterPasses { get; set; } = 3;

    /// <summary>
    /// How long one attempt of a job may run, counted from its claim, when the job sets no timeout; 5 minutes by
    /// default, greater than zero and at most 30 days. Once an attempt has run longer, its handler's cancellation token
    /// is signalled, and a handler still running <see cref="TimeoutGracePeriod"/> later is abandoned and the attempt
    /// fails with reason Timeout. A job type's <see cref="TimeoutAttribute"/> or fluent
    /// <see cref="JobMetadataBuilder.Timeout(TimeSpan)"/>, and <see cref="EnqueueOptions.Timeout"/>, win over it. It is
    /// stored with each job when the job is created. Give a long-running job a longer timeout: a job is never without one.
    /// </summary>
    public TimeSpan DefaultJobTimeout { get; set; } = JobTimeout.Default;

    /// <summary>
    /// How long a handler gets, after its timeout signalled its cancellation token, to end before it is abandoned; 30
    /// seconds by default, greater than zero and at most 1 day. An abandoned handler keeps running in the process, and
    /// whatever it returns or throws later is ignored. Read by the worker node that runs the attempt.
    /// </summary>
    public TimeSpan TimeoutGracePeriod { get; set; } = JobTimeout.DefaultGracePeriod;

    /// <summary>
    /// How long a worker node's running jobs get to finish once the host stops; 30 seconds by default, at least 1 second
    /// and at most 1 day. The node claims nothing more from the stop on. Once this has passed, the handlers still running
    /// have their cancellation token signalled and their jobs are handed back, with the attempt not counted, so another
    /// node can claim them at once; the node then stops without waiting for those handlers. A job whose timeout has
    /// already signalled its token is not handed back. Give the host's own shutdown limit
    /// (<c>HostOptions.ShutdownTimeout</c>, also 30 seconds by default) a few seconds more than this: a host that stops
    /// waiting first makes the node hand its jobs back at once.
    /// </summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a succeeded job is kept, counted from when it last succeeded by the store's clock, before retention
    /// cleanup removes it with its history, parameters and captured logs; 7 days by default, at least 1 minute and at
    /// most 3,650 days. Worker nodes clean up about once a minute, so a job can stay that much longer.
    /// </summary>
    public TimeSpan RetentionSucceeded { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a cancelled job is kept, counted from when it was last cancelled, before retention cleanup removes it;
    /// 7 days by default, with the bounds of <see cref="RetentionSucceeded"/>.
    /// </summary>
    public TimeSpan RetentionCancelled { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a dead-lettered job is kept, counted from when it was last dead-lettered, before retention cleanup removes
    /// it; 30 days by default, with the bounds of <see cref="RetentionSucceeded"/>. Until then it can be requeued, and
    /// each removal is logged with the job's id and name.
    /// </summary>
    public TimeSpan RetentionDeadLettered { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How often every running node, with or without the worker, takes a metrics sample of itself (processor share,
    /// working set, GC heap, thread-pool queue, and the worker's in-flight jobs and utilisation) and writes it to the
    /// store for the dashboard's nodes page; 15 seconds by default, at least 1 second and at most 1 day. Each sample is
    /// one store write, whether or not anyone views the dashboard.
    /// </summary>
    public TimeSpan NodeSampleInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long node metrics samples are kept, counted from when each was taken by its node's clock, before retention
    /// cleanup on a worker node removes them; 7 days by default, at least 1 minute and at most 3,650 days. The nodes page
    /// charts the last 24 hours. While no worker node runs, no sample is removed.
    /// </summary>
    public TimeSpan NodeSampleRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// The hosts outbound calls may reach: HTTP jobs, and every other request Bellhop sends. Empty by default, so nothing
    /// is sent until hosts are added. An entry is a host name (<c>api.example.com</c>), an IP address (IPv6 with or
    /// without brackets), or a wildcard <c>*.example.com</c> that covers every subdomain at any depth but not
    /// <c>example.com</c> itself; no scheme, port or path. Names are compared in any letter case, internationalized ones
    /// in their ASCII form. A request to a host off the list is refused and its job dead-lettered at once.
    /// </summary>
    /// <remarks>
    /// A host that only a wildcard entry covers is resolved before the request, and refused when any of its addresses is
    /// private-network, loopback, link-local or otherwise not globally reachable; a host that is itself an entry is
    /// permitted whatever it resolves to. Through a registration whose primary handler is a SocketsHttpHandler without a
    /// ConnectCallback of the application's own, and without a proxy, the rule is checked again when the connection is
    /// made, which goes only to the addresses checked, so a name that resolves differently by then is refused; otherwise
    /// only the check before the request holds. Each node reads its own list at start, and checks every request, each followed
    /// redirect included, when it is sent. Assign a new list to replace the configured one: configuration and code are not merged.
    /// </remarks>
    public IReadOnlyList<string> DestinationAllowlist { get; set; } = [];

    /// <summary>
    /// How many redirects an outbound call follows; 0 by default, so a redirect response is the response. From 0 to 20. A
    /// redirect is followed only to the same scheme, host and port; any other is the response, whatever this allows.
    /// </summary>
    public int MaxRedirects { get; set; }

    /// <summary>
    /// How many times a notification delivery is attempted in all, the first attempt included, before it is failed; 5 by
    /// default, from 1 to 20. The waits between attempts are 10 s, 2 min, 8 min and then 10 min, so the default attempts
    /// span about 20 minutes. Read by the node that holds the notification lease when it sends.
    /// </summary>
    public int NotificationMaxAttempts { get; set; } = DefaultNotificationMaxAttempts;

    /// <summary>The default of <see cref="NotificationMaxAttempts"/>.</summary>
    internal const int DefaultNotificationMaxAttempts = 5;

    /// <summary>
    /// The most non-test, non-digest deliveries a notification rule creates Pending within one rule cooldown; 10 by
    /// default, from 1 to 1000. The rest are suppressed, and listed in one digest when the rule cooldown ends. Read by the
    /// node that holds the notification lease when a rule fires.
    /// </summary>
    public int NotificationMaxDeliveriesPerCooldown { get; set; } = DefaultNotificationMaxDeliveriesPerCooldown;

    /// <summary>The default of <see cref="NotificationMaxDeliveriesPerCooldown"/>.</summary>
    internal const int DefaultNotificationMaxDeliveriesPerCooldown = 10;

    /// <summary>
    /// The request header, such as <c>X-Correlation-Id</c>, that a job created outside any job's execution takes its
    /// correlation id from when no <see cref="ICorrelationIdAccessor"/> gives one; null, the default, for none. It is read
    /// through the application's <see cref="IRequestHeaders"/>, which must be registered when this is set, or the host's
    /// start fails. A header name is a token: letters, digits and <c>!#$%&amp;'*+-.^_`|~</c>. A header that is missing,
    /// blank or not a valid correlation id falls through to the current Activity's trace id.
    /// </summary>
    public string? CorrelationIdHeader { get; set; }
}
