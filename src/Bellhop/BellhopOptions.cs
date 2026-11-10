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
}
