using Bellhop.Attributes;
using Bellhop.Execution;
using Bellhop.Scheduling;
using Bellhop.Throttling;

namespace Bellhop.Jobs;

/// <summary>
/// Sets a job type's metadata in code. A value set here wins over the same value set by an attribute on the
/// job type, and a value given when a job is enqueued wins over both.
/// </summary>
/// <remarks>Not thread-safe; configure jobs while services are being registered.</remarks>
public sealed class JobMetadataBuilder
{
    internal JobMetadataBuilder()
    {
    }

    internal JobMetadata Metadata { get; private set; } = JobMetadata.Empty;

    /// <summary>Sets the queue jobs of this type are enqueued in, as <see cref="QueueAttribute"/> does.</summary>
    /// <param name="name">The queue name.</param>
    /// <returns>This builder.</returns>
    public JobMetadataBuilder Queue(string name)
    {
        RequireIdentifier(name, nameof(name));
        Metadata = Metadata with { Queue = name };
        return this;
    }

    /// <summary>Sets the priority of jobs of this type, as <see cref="PriorityAttribute"/> does.</summary>
    /// <param name="priority">The priority.</param>
    /// <returns>This builder.</returns>
    public JobMetadataBuilder Priority(int priority)
    {
        Metadata = Metadata with { Priority = priority };
        return this;
    }

    /// <summary>Sets the number of attempts in total, as <see cref="RetryAttribute"/> does.</summary>
    /// <param name="maxAttempts">The number of attempts, at least 1.</param>
    /// <returns>This builder.</returns>
    public JobMetadataBuilder Retry(int maxAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        Metadata = Metadata with { MaxAttempts = maxAttempts };
        return this;
    }

    /// <summary>
    /// Sets the waits after failed attempts, as <see cref="RetryAttribute.DelaySeconds"/> does: the first after attempt
    /// 1, the second after attempt 2, and the last one after every later attempt.
    /// </summary>
    /// <param name="delays">From 1 to 100 delays, each from zero to 30 days. The list is copied.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The delays are empty, too many, negative or too long.</exception>
    public JobMetadataBuilder RetryDelays(params TimeSpan[] delays)
    {
        ArgumentNullException.ThrowIfNull(delays);
        var copy = RetryBackoff.Copy(delays);
        if (RetryBackoff.FindProblem(copy) is { } problem)
        {
            throw new ArgumentException($"The retry delays are not valid. {problem}", nameof(delays));
        }

        Metadata = Metadata with { RetryDelays = copy };
        return this;
    }

    /// <summary>Sets how long one execution may run, as <see cref="TimeoutAttribute"/> does.</summary>
    /// <param name="timeout">The timeout, greater than zero and at most 30 days.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not greater than zero or is longer than 30 days.</exception>
    public JobMetadataBuilder Timeout(TimeSpan timeout)
    {
        if (JobTimeout.FindProblem(timeout) is { } problem)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, problem);
        }

        Metadata = Metadata with { Timeout = timeout };
        return this;
    }

    /// <summary>Sets the duplicate policy for unique keys, as <see cref="UniqueAttribute"/> does.</summary>
    /// <param name="policy">The duplicate policy.</param>
    /// <returns>This builder.</returns>
    public JobMetadataBuilder Unique(DuplicatePolicy policy = DuplicatePolicy.Ignore)
    {
        if (!Enum.IsDefined(policy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy), policy, "The duplicate policy is not defined.");
        }

        Metadata = Metadata with { DuplicatePolicy = policy };
        return this;
    }

    /// <summary>Sets the concurrency key, as <see cref="ConcurrencyAttribute"/> does.</summary>
    /// <param name="key">
    /// The concurrency key; a <c>{Name}</c> placeholder is filled at enqueue from the job's top-level property of that name.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">
    /// The key is blank or padded, or has a brace outside a placeholder, or a placeholder that is empty or not closed.
    /// </exception>
    public JobMetadataBuilder Concurrency(string key)
    {
        RequireIdentifier(key, nameof(key));
        if (ConcurrencyKeyTemplate.FindProblem(key) is { } problem)
        {
            throw new ArgumentException($"The concurrency key is not a valid key template. {problem}", nameof(key));
        }

        Metadata = Metadata with { ConcurrencyKey = key };
        return this;
    }

    /// <summary>Sets the rate-limit key, as <see cref="RateLimitAttribute"/> does.</summary>
    /// <param name="key">The rate-limit key, taken literally: it holds no placeholder.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The key is blank or padded, or holds a brace.</exception>
    public JobMetadataBuilder RateLimit(string key)
    {
        RequireIdentifier(key, nameof(key));
        if (JobMetadataRules.HasBrace(key))
        {
            throw new ArgumentException("The rate-limit key holds a brace; a rate-limit key is taken literally and holds no placeholder.", nameof(key));
        }

        Metadata = Metadata with { RateLimitKey = key };
        return this;
    }

    /// <summary>
    /// Marks jobs of this type as LongRunning, as <see cref="LongRunningAttribute"/> does, or, with false, as not
    /// LongRunning though the attribute marks them.
    /// </summary>
    /// <param name="longRunning">Whether the jobs are LongRunning.</param>
    /// <returns>This builder.</returns>
    public JobMetadataBuilder LongRunning(bool longRunning = true)
    {
        Metadata = Metadata with { LongRunning = longRunning };
        return this;
    }

    /// <summary>
    /// Turns the capture of log lines on or off for jobs of this type, as <see cref="CaptureLogsAttribute"/> does, winning
    /// over the attribute. <see cref="BellhopOptions.CapturedLogLevel"/> set to None turns capture off whatever this says.
    /// </summary>
    /// <param name="capture">Whether the log lines of jobs of this type are kept with the job.</param>
    /// <returns>This builder.</returns>
    public JobMetadataBuilder CaptureLogs(bool capture = true)
    {
        Metadata = Metadata with { CaptureLogs = capture };
        return this;
    }

    // The public fluent form of [Recurring] is AddRecurring on the AddBellhop builder, which lands here.
    internal JobMetadataBuilder Recurring(string name, ISchedule schedule, object? job = null, RecurringJobOptions? options = null)
    {
        RequireIdentifier(name, nameof(name));
        ArgumentNullException.ThrowIfNull(schedule);
        var recurring = new Dictionary<string, RecurringDefinition>(Metadata.Recurring, StringComparer.Ordinal)
        {
            [name] = new RecurringDefinition(schedule, job, options),
        };
        Metadata = Metadata with { Recurring = recurring.AsReadOnly() };
        return this;
    }

    private static void RequireIdentifier(string value, string parameterName)
    {
        if (!JobMetadataRules.IsValidIdentifier(value))
        {
            throw new ArgumentException(
                $"{JobMetadataRules.Quote(value)} is not a valid name: it must not be blank or start or end with whitespace.",
                parameterName);
        }
    }
}
