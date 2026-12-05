using System.Globalization;
using Bellhop.Scheduling;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

/// <summary>
/// A recurring job's definition hash, as docs/redis-key-layout.md lays it out: one field per value the job has, enums
/// and numbers as decimal strings and times as microseconds since the Unix epoch; a missing field is one it does not have.
/// </summary>
internal static class RedisRecurringRecord
{
    public const string Origin = "origin";
    public const string State = "state";
    public const string StateBeforeOrphan = "before-orphan";
    public const string JobName = "job";
    public const string Schedule = "schedule";
    public const string TimeMode = "time-mode";
    public const string TimeZone = "time-zone";
    public const string MisfirePolicy = "misfire";
    public const string MaxRunAllOccurrences = "run-all";
    public const string OverlapPolicy = "overlap";
    public const string MaxQueuedOccurrences = "max-queued";
    public const string OrphanPolicy = "orphan";
    public const string AllowRuntimeOverride = "override";
    public const string ActiveFrom = "active-from";
    public const string ActiveUntil = "active-until";
    public const string Payload = "payload";
    public const string DefinitionHash = "definition";
    public const string NextRunAt = "next-run";

    /// <summary>The version a write gave the job, from the namespace's version counter.</summary>
    public const string Version = "version";

    /// <summary>The fields a write stores for the job, but its version, which the script gives it.</summary>
    public static IReadOnlyList<(string Field, string Value)> Fields(RecurringJobRecord job)
    {
        var fields = new List<(string Field, string Value)>
        {
            (Origin, Number((int)job.Origin)),
            (State, Number((int)job.State)),
            (JobName, job.JobName),
            (Schedule, job.Schedule),
            (TimeMode, Number((int)job.TimeMode)),
            (MisfirePolicy, Number((int)job.MisfirePolicy)),
            (MaxRunAllOccurrences, Number(job.MaxRunAllOccurrences)),
            (OverlapPolicy, Number((int)job.OverlapPolicy)),
            (MaxQueuedOccurrences, Number(job.MaxQueuedOccurrences)),
            (OrphanPolicy, Number((int)job.OrphanPolicy)),
            (AllowRuntimeOverride, job.AllowRuntimeOverride ? "1" : "0"),
        };

        void Optional(string field, string? value)
        {
            if (value is not null)
            {
                fields.Add((field, value));
            }
        }

        Optional(StateBeforeOrphan, job.StateBeforeOrphan is { } before ? Number((int)before) : null);
        Optional(TimeZone, job.TimeZone);
        Optional(ActiveFrom, Time(job.ActiveFrom));
        Optional(ActiveUntil, Time(job.ActiveUntil));
        Optional(Payload, job.Payload);
        Optional(DefinitionHash, job.DefinitionHash);
        Optional(NextRunAt, Time(job.NextRunAt));
        return fields;
    }

    /// <summary>
    /// The NextRunAt the job is indexed by among the due ones, in microseconds: the job's while it is Active and has one;
    /// null otherwise.
    /// </summary>
    public static long? DueAt(RecurringJobRecord job) =>
        job is { State: RecurringJobState.Active, NextRunAt: { } next } ? RedisText.Microseconds(next) : null;

    /// <summary>The job a hash's fields describe, with the version given; as a read of the stored hash gives it back.</summary>
    public static RecurringJobRecord From(string name, IEnumerable<(string Field, string Value)> fields)
    {
        var values = fields.ToDictionary(f => f.Field, f => f.Value, StringComparer.Ordinal);
        return new RecurringJobRecord
        {
            Name = name,
            Origin = (RecurringJobOrigin)Integer(values, Origin),
            State = (RecurringJobState)Integer(values, State),
            StateBeforeOrphan = values.ContainsKey(StateBeforeOrphan) ? (RecurringJobState)Integer(values, StateBeforeOrphan) : null,
            JobName = values[JobName],
            Schedule = values[Schedule],
            TimeMode = (TimeMode)Integer(values, TimeMode),
            TimeZone = values.GetValueOrDefault(TimeZone),
            MisfirePolicy = (MisfirePolicy)Integer(values, MisfirePolicy),
            MaxRunAllOccurrences = (int)Integer(values, MaxRunAllOccurrences),
            OverlapPolicy = (OverlapPolicy)Integer(values, OverlapPolicy),
            MaxQueuedOccurrences = (int)Integer(values, MaxQueuedOccurrences),
            OrphanPolicy = (OrphanPolicy)Integer(values, OrphanPolicy),
            AllowRuntimeOverride = values[AllowRuntimeOverride] == "1",
            ActiveFrom = OptionalTime(values, ActiveFrom),
            ActiveUntil = OptionalTime(values, ActiveUntil),
            Payload = values.GetValueOrDefault(Payload),
            DefinitionHash = values.GetValueOrDefault(DefinitionHash),
            NextRunAt = OptionalTime(values, NextRunAt),
            Version = Integer(values, Version),
        };
    }

    /// <summary>The job of a stored hash; null when the hash does not exist.</summary>
    public static RecurringJobRecord? From(string name, HashEntry[] entries) =>
        entries.Length == 0 ? null : From(name, entries.Select(e => ((string)e.Name!, (string)e.Value!)));

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string? Time(DateTimeOffset? time) => time is { } value ? RedisText.Integer(RedisText.Microseconds(value)) : null;

    private static long Integer(Dictionary<string, string> values, string field) => RedisText.ParseInteger(values[field]);

    private static DateTimeOffset? OptionalTime(Dictionary<string, string> values, string field) =>
        values.TryGetValue(field, out var value) ? RedisText.Time(RedisText.ParseInteger(value)) : null;
}
