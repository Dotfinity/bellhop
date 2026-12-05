using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

/// <summary>
/// How the store keeps a recurring job's occurrences, last outcome and misses, as docs/redis-key-layout.md lays them out.
/// An occurrence's record is its state, scheduled time, job id and skip reason, separated by colons, each empty when it
/// has none; the scripts write it, so it holds only digits, ids and colons. A waiting occurrence keeps its job, packed,
/// in the field <c>job:</c> and its id beside it. A miss's record is its time, its occurrences' records (each with its id
/// in front) separated by commas, and its name and instants packed, separated by semicolons.
/// </summary>
internal static class RedisOccurrences
{
    /// <summary>The start of the field that holds a waiting occurrence's job, before the occurrence's id.</summary>
    public const string JobPrefix = "job:";

    /// <summary>The id of the job an occurrence's record names; null when it names none.</summary>
    public static string? JobOf(string record)
    {
        var parts = record.Split(':');
        return parts.Length >= 3 && parts[2].Length > 0 ? parts[2] : null;
    }

    /// <summary>The occurrence a record describes.</summary>
    /// <exception cref="FormatException">The record is not one the scripts write.</exception>
    public static RecurringOccurrence Occurrence(string name, string id, string record)
    {
        var parts = record.Split(':');
        if (parts.Length != 4)
        {
            throw new FormatException($"The stored occurrence {id} of the recurring job \"{name}\" is \"{record}\", not an occurrence's record.");
        }

        return new RecurringOccurrence
        {
            Id = RedisText.ParseInteger(id),
            RecurringJobName = name,
            State = (RecurringOccurrenceState)RedisText.ParseInteger(parts[0]),
            ScheduledFor = RedisText.Time(RedisText.ParseInteger(parts[1])),
            JobId = parts[2].Length > 0 ? new JobId(parts[2]) : null,
            SkipReason = parts[3].Length > 0 ? (RecurringOccurrenceSkipReason)RedisText.ParseInteger(parts[3]) : null,
        };
    }

    /// <summary>Every occurrence of an occurrences hash, oldest first.</summary>
    public static IReadOnlyList<RecurringOccurrence> All(string name, HashEntry[] entries) =>
    [
        .. entries
            .Where(e => !((string)e.Name!).StartsWith(JobPrefix, StringComparison.Ordinal))
            .Select(e => Occurrence(name, (string)e.Name!, (string)e.Value!))
            .OrderBy(o => o.Id),
    ];

    /// <summary>The last outcome an outcome hash holds; null when it holds none.</summary>
    public static RecurringJobOutcome? Outcome(HashEntry[] entries)
    {
        if (entries.Length == 0)
        {
            return null;
        }

        var values = entries.ToDictionary(e => (string)e.Name!, e => (string)e.Value!, StringComparer.Ordinal);
        return new RecurringJobOutcome
        {
            Kind = (RecurringJobOutcomeKind)RedisText.ParseInteger(values["kind"]),
            OccurrenceId = RedisText.ParseInteger(values["occurrence"]),
            ScheduledFor = RedisText.Time(RedisText.ParseInteger(values["scheduled"])),
            JobId = values.TryGetValue("job", out var job) ? new JobId(job) : null,
            SkipReason = values.TryGetValue("skip", out var skip) ? (RecurringOccurrenceSkipReason)RedisText.ParseInteger(skip) : null,
            At = RedisText.Time(RedisText.ParseInteger(values["at"])),
        };
    }

    /// <summary>The miss a record describes.</summary>
    /// <exception cref="FormatException">The record is not one the write script writes.</exception>
    public static RecurringMiss Miss(string id, string record)
    {
        var first = record.IndexOf(';', StringComparison.Ordinal);
        var second = first < 0 ? -1 : record.IndexOf(';', first + 1);
        if (second < 0)
        {
            throw new FormatException($"The stored miss record {id} is not one the store writes.");
        }

        var packed = RedisText.Unpack(record[(second + 1)..]);
        var name = packed[0]!;
        var occurrences = record[(first + 1)..second];
        return new RecurringMiss
        {
            Id = RedisText.ParseInteger(id),
            RecurringJobName = name,
            FirstMissed = RedisText.Time(RedisText.ParseInteger(packed[1]!)),
            LastMissed = RedisText.Time(RedisText.ParseInteger(packed[2]!)),
            MissedCount = RedisText.ParseInteger(packed[3]!),
            DroppedCount = RedisText.ParseInteger(packed[4]!),
            DroppedBy = packed[5] is { } reason ? (RecurringMissDropReason)RedisText.ParseInteger(reason) : null,
            RecordedAt = RedisText.Time(RedisText.ParseInteger(record[..first])),
            Occurrences = occurrences.Length == 0
                ? []
                : [.. occurrences.Split(',').Select(o => (Id: o[..o.IndexOf(':', StringComparison.Ordinal)], Record: o[(o.IndexOf(':', StringComparison.Ordinal) + 1)..]))
                    .Select(o => Occurrence(name, o.Id, o.Record))],
        };
    }

    /// <summary>A miss's name and instants, packed, as its record keeps them after its occurrences.</summary>
    public static string PackMiss(string name, MissedInstants missed) => RedisText.Pack(
        name,
        RedisText.Integer(RedisText.Microseconds(missed.First)),
        RedisText.Integer(RedisText.Microseconds(missed.Last)),
        RedisText.Integer(missed.Count),
        RedisText.Integer(missed.Dropped),
        missed.DroppedBy is { } reason ? RedisText.Integer((int)reason) : null);

    /// <summary>A waiting occurrence's job, packed, as the store keeps it until the occurrence starts.</summary>
    public static string PackJob(NewJob job) => RedisText.Pack(
        job.Name,
        job.Payload,
        job.Queue,
        RedisText.Integer(job.Priority),
        RedisText.Integer(job.MaxAttempts),
        string.Join(',', job.RetryDelays.Select(d => RedisText.Integer(d.Ticks))),
        RedisText.Integer(job.Timeout.Ticks),
        job.ParentId?.Value,
        job.TraceParent,
        job.TraceState,
        job.ConcurrencyKey,
        job.RateLimitKey,
        job.IsLongRunning ? "1" : null,
        RedisText.Pack(job.Tags),
        job.CorrelationId,
        RedisText.Pack(job.Parameters.SelectMany(p => new[] { p.Key, p.Value })));

    /// <summary>The job a waiting occurrence keeps, from its packed text.</summary>
    /// <exception cref="FormatException">The text is not a packed job.</exception>
    public static NewJob UnpackJob(string packed)
    {
        var values = RedisText.Unpack(packed);
        if (values.Count != 16)
        {
            throw new FormatException($"A waiting occurrence's job has {values.Count} values rather than 16.");
        }

        var parameters = RedisText.Unpack(values[15]!);
        return new NewJob(
            values[0]!,
            values[1]!,
            values[2]!,
            (int)RedisText.ParseInteger(values[3]!),
            parentId: values[7] is { } parent ? new JobId(parent) : null,
            traceParent: values[8],
            traceState: values[9],
            maxAttempts: (int)RedisText.ParseInteger(values[4]!),
            retryDelays: values[5]!.Length == 0 ? [] : [.. values[5]!.Split(',').Select(t => TimeSpan.FromTicks(RedisText.ParseInteger(t)))],
            timeout: TimeSpan.FromTicks(RedisText.ParseInteger(values[6]!)),
            concurrencyKey: values[10],
            rateLimitKey: values[11],
            isLongRunning: values[12] == "1",
            tags: [.. RedisText.Unpack(values[13]!).Select(t => t!)],
            correlationId: values[14],
            parameters: Enumerable.Range(0, parameters.Count / 2).ToDictionary(p => parameters[2 * p]!, p => parameters[(2 * p) + 1]!, StringComparer.Ordinal));
    }

    /// <summary>The time an occurrence is for, as the decision record passes it: '' for the call's time.</summary>
    public static string ScheduledFor(DateTimeOffset? scheduledFor) =>
        scheduledFor is { } at ? RedisText.Integer(RedisText.Microseconds(at)) : "";
}
