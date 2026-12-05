using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

/// <summary>A job's hash as the store reads it back: its fields by name, and the job they describe.</summary>
internal sealed class RedisJobRecord
{
    private readonly Dictionary<string, string> _fields;

    private RedisJobRecord(string id, Dictionary<string, string> fields)
    {
        Id = id;
        _fields = fields;
    }

    public string Id { get; }

    public JobState State => (JobState)int.Parse(Get(RedisJobFields.State), NumberStyles.None, CultureInfo.InvariantCulture);

    public string Queue => Get(RedisJobFields.Queue);

    public string Name => Get(RedisJobFields.Name);

    public int Priority => int.Parse(Get(RedisJobFields.Priority), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    /// <summary>Every field read, by name.</summary>
    public IReadOnlyDictionary<string, string> Fields => _fields;

    /// <summary>A field's value, or null when the hash does not have it.</summary>
    public string? this[string field] => _fields.GetValueOrDefault(field);

    /// <summary>The job of an HGETALL reply, or null when the reply is empty: the hash does not exist.</summary>
    public static RedisJobRecord? From(string id, HashEntry[] entries)
    {
        if (entries.Length == 0)
        {
            return null;
        }

        var fields = new Dictionary<string, string>(entries.Length, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            fields[(string)entry.Name!] = (string)entry.Value!;
        }

        return new RedisJobRecord(id, fields);
    }

    /// <summary>The job of a script's reply that is an HGETALL's flat list of fields and values; null when it is empty.</summary>
    public static RedisJobRecord? From(string id, RedisResult reply)
    {
        var values = (RedisResult[]?)reply ?? [];
        if (values.Length == 0)
        {
            return null;
        }

        var fields = new Dictionary<string, string>(values.Length / 2, StringComparer.Ordinal);
        for (var i = 0; i + 1 < values.Length; i += 2)
        {
            fields[(string)values[i]!] = (string)values[i + 1]!;
        }

        return new RedisJobRecord(id, fields);
    }

    /// <summary>The job of an HMGET reply: the values of <paramref name="fields"/>, in order; null when the hash has no state.</summary>
    public static RedisJobRecord? From(string id, IReadOnlyList<RedisValue> fields, RedisValue[] values)
    {
        var read = new Dictionary<string, string>(fields.Count, StringComparer.Ordinal);
        for (var i = 0; i < fields.Count; i++)
        {
            if (!values[i].IsNull)
            {
                read[(string)fields[i]!] = (string)values[i]!;
            }
        }

        return read.ContainsKey(RedisJobFields.State) ? new RedisJobRecord(id, read) : null;
    }

    /// <summary>The job as a list reports it, from the fields <see cref="SummaryFields"/> names.</summary>
    public JobSummary ToJobSummary() => new()
    {
        Id = new JobId(Id),
        Name = Name,
        State = State,
        Queue = Queue,
        Priority = Priority,
        CreatedAt = TimeOf(RedisJobFields.CreatedAt)!.Value,
        ScheduledAt = TimeOf(RedisJobFields.ScheduledAt),
        RetryAt = TimeOf(RedisJobFields.RetryAt),
        Attempt = (int)(IntegerOf(RedisJobFields.Attempt) ?? 0),
        MaxAttempts = (int)IntegerOf(RedisJobFields.MaxAttempts)!.Value,
        ParentId = this[RedisJobFields.ParentId] is { } parent ? new JobId(parent) : null,
        Progress = Progress(),
    };

    /// <summary>The fields <see cref="ToJobSummary"/> reads: no payload, parameters or tags.</summary>
    public static IReadOnlyList<RedisValue> SummaryFields { get; } =
    [
        RedisJobFields.Name, RedisJobFields.State, RedisJobFields.Queue, RedisJobFields.Priority, RedisJobFields.CreatedAt,
        RedisJobFields.ScheduledAt, RedisJobFields.RetryAt, RedisJobFields.Attempt, RedisJobFields.MaxAttempts, RedisJobFields.ParentId,
        RedisJobFields.Progress, RedisJobFields.ProgressMessage, RedisJobFields.ProgressAttempt, RedisJobFields.ProgressAt,
    ];

    /// <summary>The job as the store reports it.</summary>
    public JobInfo ToJobInfo()
    {
        Dictionary<string, string>? parameters = null;
        foreach (var (field, value) in _fields)
        {
            if (field.StartsWith(RedisJobFields.ParameterPrefix, StringComparison.Ordinal))
            {
                (parameters ??= new Dictionary<string, string>(StringComparer.Ordinal))[field[RedisJobFields.ParameterPrefix.Length..]] = value;
            }
        }

        return new JobInfo
        {
            Id = new JobId(Id),
            Name = Name,
            State = State,
            Queue = Queue,
            Priority = Priority,
            Payload = Get(RedisJobFields.Payload),
            CreatedAt = TimeOf(RedisJobFields.CreatedAt)!.Value,
            ScheduledAt = TimeOf(RedisJobFields.ScheduledAt),
            RetryAt = TimeOf(RedisJobFields.RetryAt),
            Attempt = (int)(IntegerOf(RedisJobFields.Attempt) ?? 0),
            MaxAttempts = (int)IntegerOf(RedisJobFields.MaxAttempts)!.Value,
            RetryDelays = RetryDelays(),
            Timeout = TimeSpan.FromTicks(IntegerOf(RedisJobFields.Timeout)!.Value),
            UniqueKey = this[RedisJobFields.UniqueKey],
            ConcurrencyKey = this[RedisJobFields.ConcurrencyKey],
            RateLimitKey = this[RedisJobFields.RateLimitKey],
            IsLongRunning = this[RedisJobFields.LongRunning] == "1",
            LeaseOwner = this[RedisJobFields.LeaseOwner],
            LeaseExpiresAt = TimeOf(RedisJobFields.LeaseExpiresAt),
            CancellationRequested = this[RedisJobFields.CancellationRequested] == "1",
            ParentId = this[RedisJobFields.ParentId] is { } parent ? new JobId(parent) : null,
            ContinuationCondition = IntegerOf(RedisJobFields.Condition) is { } condition ? (ContinuationCondition)condition : null,
            BatchId = this[RedisJobFields.BatchId],
            TraceParent = this[RedisJobFields.TraceParent],
            TraceState = this[RedisJobFields.TraceState],
            Parameters = parameters is null ? JobParameters.None : parameters.AsReadOnly(),
            Tags = this[RedisJobFields.Tags] is { } tags ? [.. RedisText.Unpack(tags).Select(t => t!)] : JobTags.None,
            CorrelationId = this[RedisJobFields.CorrelationId],
            Progress = Progress(),
        };
    }

    /// <summary>A time field, or null when the hash does not have it.</summary>
    public DateTimeOffset? TimeOf(string field) => IntegerOf(field) is { } microseconds ? RedisText.Time(microseconds) : null;

    /// <summary>An integer field, or null when the hash does not have it.</summary>
    public long? IntegerOf(string field) => this[field] is { } value ? RedisText.ParseInteger(value) : null;

    private string Get(string field) =>
        this[field] ?? throw new InvalidOperationException($"The Redis hash of job {Id} has no field {field}; it was not written by this store.");

    private IReadOnlyList<TimeSpan> RetryDelays()
    {
        var text = Get(RedisJobFields.RetryDelays);
        return [.. text.Split(',').Select(t => TimeSpan.FromTicks(RedisText.ParseInteger(t)))];
    }

    private JobProgress? Progress() =>
        this[RedisJobFields.Progress] is { } fraction
            ? new JobProgress
            {
                Fraction = double.Parse(fraction, NumberStyles.Float, CultureInfo.InvariantCulture),
                Message = this[RedisJobFields.ProgressMessage],
                Attempt = (int)(IntegerOf(RedisJobFields.ProgressAttempt) ?? 0),
                ReportedAt = TimeOf(RedisJobFields.ProgressAt) ?? RedisText.Time(0),
            }
            : null;
}
