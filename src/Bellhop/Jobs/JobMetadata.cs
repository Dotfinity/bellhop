using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Bellhop.Attributes;
using Bellhop.Execution;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Jobs;

/// <summary>
/// The metadata of a job type at one level (attributes or fluent). A null value means "not set at this level",
/// so the next level, and finally the owning setting's global default, applies.
/// </summary>
internal sealed record JobMetadata
{
    public static JobMetadata Empty { get; } = new();

    public string? Queue { get; init; }

    public int? Priority { get; init; }

    public int? MaxAttempts { get; init; }

    public IReadOnlyList<TimeSpan>? RetryDelays { get; init; }

    public TimeSpan? Timeout { get; init; }

    public DuplicatePolicy? DuplicatePolicy { get; init; }

    /// <summary>The concurrency key, or the template it is filled from at enqueue.</summary>
    public string? ConcurrencyKey { get; init; }

    public string? RateLimitKey { get; init; }

    public bool? LongRunning { get; init; }

    /// <summary>Whether the type's log lines are captured; null leaves capture on.</summary>
    public bool? CaptureLogs { get; init; }

    /// <summary>The tags every job of the type carries, checked and each once; only attributes set them.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Recurring definitions by recurring name.</summary>
    public IReadOnlyDictionary<string, RecurringDefinition> Recurring { get; init; } =
        ReadOnlyDictionary<string, RecurringDefinition>.Empty;

    /// <summary>
    /// Every value set here wins over <paramref name="fallback"/>. Recurring definitions merge by name, because
    /// a type can have several and only one with the same name is the same metadata.
    /// </summary>
    public JobMetadata Over(JobMetadata fallback)
    {
        var recurring = new Dictionary<string, RecurringDefinition>(fallback.Recurring, StringComparer.Ordinal);
        foreach (var (name, definition) in Recurring)
        {
            recurring[name] = definition;
        }

        return new JobMetadata
        {
            Queue = Queue ?? fallback.Queue,
            Priority = Priority ?? fallback.Priority,
            MaxAttempts = MaxAttempts ?? fallback.MaxAttempts,
            RetryDelays = RetryDelays ?? fallback.RetryDelays,
            Timeout = Timeout ?? fallback.Timeout,
            DuplicatePolicy = DuplicatePolicy ?? fallback.DuplicatePolicy,
            ConcurrencyKey = ConcurrencyKey ?? fallback.ConcurrencyKey,
            RateLimitKey = RateLimitKey ?? fallback.RateLimitKey,
            LongRunning = LongRunning ?? fallback.LongRunning,
            CaptureLogs = CaptureLogs ?? fallback.CaptureLogs,
            Tags = Tags ?? fallback.Tags,
            Recurring = recurring.AsReadOnly(),
        };
    }

    /// <summary>Reads the metadata attributes of a job type, failing with every invalid value named.</summary>
    public static JobMetadata FromAttributes(Type jobType)
    {
        var problems = new List<string>();

        var queue = jobType.GetCustomAttribute<QueueAttribute>(inherit: false);
        if (queue is not null && !JobMetadataRules.IsValidIdentifier(queue.Name))
        {
            problems.Add($"[Queue] has the invalid name {JobMetadataRules.Quote(queue.Name)}.");
        }

        var retry = jobType.GetCustomAttribute<RetryAttribute>(inherit: false);
        if (retry is not null && retry.MaxAttempts < 1)
        {
            problems.Add($"[Retry] has {retry.MaxAttempts} attempts; it needs at least 1.");
        }

        var retryDelays = retry?.DelaySeconds is { } seconds ? RetryBackoff.Copy(seconds.Select(s => TimeSpan.FromSeconds(s))) : null;
        if (retryDelays is not null && RetryBackoff.FindProblem(retryDelays) is { } delayProblem)
        {
            problems.Add($"[Retry] has invalid delays: {delayProblem}");
        }

        var timeout = jobType.GetCustomAttribute<TimeoutAttribute>(inherit: false);
        if (timeout is not null && timeout.Seconds < 1)
        {
            problems.Add($"[Timeout] has {timeout.Seconds} seconds; it needs at least 1.");
        }
        else if (timeout is not null && TimeSpan.FromSeconds(timeout.Seconds) > JobTimeout.Max)
        {
            problems.Add($"[Timeout] has {timeout.Seconds} seconds; it allows at most {(long)JobTimeout.Max.TotalSeconds} (30 days).");
        }

        var unique = jobType.GetCustomAttribute<UniqueAttribute>(inherit: false);
        if (unique is not null && !Enum.IsDefined(unique.Policy))
        {
            problems.Add($"[Unique] has the undefined policy {(int)unique.Policy}.");
        }

        var concurrency = jobType.GetCustomAttribute<ConcurrencyAttribute>(inherit: false);
        if (concurrency is not null && !JobMetadataRules.IsValidIdentifier(concurrency.Key))
        {
            problems.Add($"[Concurrency] has the invalid key {JobMetadataRules.Quote(concurrency.Key)}.");
        }
        else if (concurrency is not null && ConcurrencyKeyTemplate.FindProblem(concurrency.Key) is { } templateProblem)
        {
            problems.Add($"[Concurrency] has a key that is not a valid key template: {templateProblem}");
        }

        var rateLimit = jobType.GetCustomAttribute<RateLimitAttribute>(inherit: false);
        if (rateLimit is not null && !JobMetadataRules.IsValidIdentifier(rateLimit.Key))
        {
            problems.Add($"[RateLimit] has the invalid key {JobMetadataRules.Quote(rateLimit.Key)}.");
        }
        else if (rateLimit is not null && JobMetadataRules.HasBrace(rateLimit.Key))
        {
            problems.Add("[RateLimit] has a key with a brace; a rate-limit key is taken literally and holds no placeholder.");
        }

        // The tag is not quoted: it may hold control characters, and the index says which [Tag] it is.
        IReadOnlyList<string>? tags = null;
        var tagAttributes = jobType.GetCustomAttributes<TagAttribute>(inherit: false).ToList();
        if (tagAttributes.Count > 0)
        {
            if (JobTags.TryCopy(tagAttributes.Select(attribute => attribute.Tag), out var keptTags) is { } tagProblem)
            {
                problems.Add($"[Tag] is not valid: {tagProblem} {JobTags.Shape}");
            }

            tags = keptTags;
        }

        var recurring = new Dictionary<string, RecurringDefinition>(StringComparer.Ordinal);
        foreach (var definition in jobType.GetCustomAttributes<RecurringAttribute>(inherit: false))
        {
            if (!JobMetadataRules.IsValidIdentifier(definition.Name))
            {
                problems.Add($"[Recurring] has the invalid name {JobMetadataRules.Quote(definition.Name)}.");
            }
            else if (string.IsNullOrWhiteSpace(definition.Schedule))
            {
                problems.Add($"[Recurring(\"{definition.Name}\")] has no schedule.");
            }
            else if (!TryParseSchedule(definition.Schedule, out var schedule, out var problem))
            {
                problems.Add($"[Recurring(\"{definition.Name}\")] has an invalid schedule: {problem}");
            }
            else if (!TryReadOptions(definition, out var options, out var optionsProblem))
            {
                problems.Add($"[Recurring(\"{definition.Name}\")] has invalid options: {optionsProblem}");
            }
            else if (!recurring.TryAdd(definition.Name, new RecurringDefinition(schedule, Options: options)))
            {
                problems.Add($"[Recurring(\"{definition.Name}\")] is declared more than once.");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"The job type {jobType.FullName} has invalid metadata: {string.Join(" ", problems)}");
        }

        return new JobMetadata
        {
            Queue = queue?.Name,
            Priority = jobType.GetCustomAttribute<PriorityAttribute>(inherit: false)?.Priority,
            MaxAttempts = retry?.MaxAttempts,
            RetryDelays = retryDelays,
            Timeout = timeout is null ? null : TimeSpan.FromSeconds(timeout.Seconds),
            DuplicatePolicy = unique?.Policy,
            ConcurrencyKey = concurrency?.Key,
            RateLimitKey = rateLimit?.Key,
            LongRunning = jobType.GetCustomAttribute<LongRunningAttribute>(inherit: false) is null ? null : true,
            CaptureLogs = jobType.GetCustomAttribute<CaptureLogsAttribute>(inherit: false)?.Capture,
            Tags = tags,
            Recurring = recurring.AsReadOnly(),
        };
    }

    private static bool TryReadOptions(
        RecurringAttribute definition, [NotNullWhen(true)] out RecurringJobOptions? options, [NotNullWhen(false)] out string? problem)
    {
        var read = new RecurringJobOptions
        {
            TimeMode = definition.TimeMode,
            TimeZone = definition.TimeZone,
            MisfirePolicy = definition.MisfirePolicy,
            MaxRunAllOccurrences = definition.MaxRunAllOccurrences,
            OverlapPolicy = definition.OverlapPolicy,
            MaxQueuedOccurrences = definition.MaxQueuedOccurrences,
            OrphanPolicy = definition.OrphanPolicy,
            AllowRuntimeOverride = definition.AllowRuntimeOverride,
        };

        try
        {
            read.Validate();
            options = read;
            problem = null;
            return true;
        }
        catch (ArgumentException exception)
        {
            options = null;
            problem = exception.Message;
            return false;
        }
    }

    private static bool TryParseSchedule(
        string text, [NotNullWhen(true)] out ISchedule? schedule, [NotNullWhen(false)] out string? problem)
    {
        try
        {
            schedule = Schedule.Parse(text);
            problem = null;
            return true;
        }
        catch (FormatException exception)
        {
            schedule = null;
            problem = exception.Message;
            return false;
        }
    }
}
