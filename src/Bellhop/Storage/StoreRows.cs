using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Data.Common;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Throttling;
using Microsoft.Extensions.Logging;

namespace Bellhop.Storage;

/// <summary>
/// The row mappers the SQL stores share: the column order of each is the stores' own SQL's, which lists the columns
/// alike, and each mapper's <see cref="IStoreRows"/> struct reads the columns whose types differ between databases.
/// </summary>
internal static class StoreRows
{
    /// <summary>Reads a job from the job columns the stores' SQL lists, starting at <paramref name="first"/>.</summary>
    public static JobInfo ReadJob<TRows>(DbDataReader reader, int first)
        where TRows : struct, IStoreRows => new()
    {
        Id = SqlStoreIds.ToJobId(reader.GetInt64(first)),
        Name = reader.GetString(first + 1),
        Queue = reader.GetString(first + 2),
        Priority = reader.GetInt32(first + 3),
        State = (JobState)reader.GetInt32(first + 4),
        Payload = reader.GetString(first + 5),
        CreatedAt = TRows.Time(reader, first + 6),
        ScheduledAt = OptionalTime<TRows>(reader, first + 7),
        RetryAt = OptionalTime<TRows>(reader, first + 8),
        Attempt = reader.GetInt32(first + 9),
        MaxAttempts = reader.GetInt32(first + 10),
        RetryDelays = TRows.Ticks(reader, first + 11),
        Timeout = TimeSpan.FromTicks(reader.GetInt64(first + 12)),
        LeaseOwner = Text(reader, first + 13),
        LeaseExpiresAt = OptionalTime<TRows>(reader, first + 14),
        ParentId = Text(reader, first + 15) is { } parentId ? new JobId(parentId) : null,
        TraceParent = Text(reader, first + 16),
        TraceState = Text(reader, first + 17),
        Parameters = ReadParameters<TRows>(reader, first + 18),
        CancellationRequested = reader.GetBoolean(first + 19),
        UniqueKey = Text(reader, first + 21),
        ContinuationCondition = reader.IsDBNull(first + 23) ? null : (ContinuationCondition)reader.GetInt32(first + 23),
        ConcurrencyKey = Text(reader, first + 24),
        RateLimitKey = Text(reader, first + 25),
        IsLongRunning = reader.GetBoolean(first + 26),
        BatchId = reader.IsDBNull(first + 27) ? null : SqlStoreIds.ToBatchId(reader.GetInt64(first + 27)),
        Tags = TRows.Strings(reader, first + 28) is { Length: > 0 } tags ? Array.AsReadOnly(tags) : JobTags.None,
        CorrelationId = Text(reader, first + 29),
        Progress = ReadProgress<TRows>(reader, first + 30),
    };

    /// <summary>Reads a job's progress from its four columns, starting at <paramref name="first"/>; null when none was reported.</summary>
    public static JobProgress? ReadProgress<TRows>(DbDataReader reader, int first)
        where TRows : struct, IStoreRows => reader.IsDBNull(first)
        ? null
        : new JobProgress
        {
            Fraction = reader.GetDouble(first),
            Message = Text(reader, first + 1),
            Attempt = reader.GetInt32(first + 2),
            ReportedAt = TRows.Time(reader, first + 3),
        };

    /// <summary>Reads a job's parameters from the JSON object column; the shared empty set when it has none.</summary>
    public static IReadOnlyDictionary<string, string> ReadParameters<TRows>(DbDataReader reader, int ordinal)
        where TRows : struct, IStoreRows
    {
        var parameters = TRows.Map(reader, ordinal);
        return parameters.Count == 0 ? JobParameters.None : parameters;
    }

    /// <summary>Reads a log line from the columns the stores' job log read selects for one.</summary>
    public static JobLogLine ReadLogLine<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows
    {
        var keys = TRows.Strings(reader, 7);
        var values = TRows.NullableStrings(reader, 8);
        var properties = new KeyValuePair<string, string?>[keys.Length];
        for (var i = 0; i < keys.Length; i++)
        {
            properties[i] = new(keys[i], values[i]);
        }

        return new JobLogLine
        {
            Attempt = reader.GetInt32(2),
            At = TRows.Time(reader, 3),
            Level = (LogLevel)reader.GetInt16(4),
            Category = reader.GetString(5),
            Message = reader.GetString(6),
            Properties = properties,
            Exception = Text(reader, 9),
        };
    }

    /// <summary>Reads a batch from the batch columns the stores' SQL lists, starting at <paramref name="first"/>.</summary>
    public static BatchInfo ReadBatch<TRows>(DbDataReader reader, int first)
        where TRows : struct, IStoreRows => new()
    {
        Id = SqlStoreIds.ToBatchId(reader.GetInt64(first)),
        Name = reader.GetString(first + 1),
        State = (BatchState)reader.GetInt32(first + 2),
        MemberCount = reader.GetInt32(first + 3),
        CreatedAt = TRows.Time(reader, first + 4),
    };

    /// <summary>Reads a job's summary from the columns the stores' job query selects.</summary>
    public static JobSummary ReadSummary<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows => new()
    {
        Id = SqlStoreIds.ToJobId(reader.GetInt64(0)),
        Name = reader.GetString(1),
        Queue = reader.GetString(2),
        Priority = reader.GetInt32(3),
        State = (JobState)reader.GetInt32(4),
        CreatedAt = TRows.Time(reader, 5),
        ScheduledAt = OptionalTime<TRows>(reader, 6),
        RetryAt = OptionalTime<TRows>(reader, 7),
        Attempt = reader.GetInt32(8),
        MaxAttempts = reader.GetInt32(9),
        ParentId = Text(reader, 10) is { } parentId ? new JobId(parentId) : null,
        Progress = ReadProgress<TRows>(reader, 11),
    };

    /// <summary>Reads a state transition from the columns the stores' history read selects.</summary>
    public static JobTransition ReadTransition<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows => new()
    {
        From = reader.IsDBNull(0) ? null : (JobState)reader.GetInt32(0),
        To = (JobState)reader.GetInt32(1),
        At = TRows.Time(reader, 2),
        Node = reader.GetString(3),
        Reason = (JobTransitionReason)reader.GetInt32(4),
        Failure = Text(reader, 5) is { } exceptionType
            ? new JobFailure(exceptionType, Text(reader, 6) ?? string.Empty, Text(reader, 7) ?? string.Empty)
            : null,
        Detachment = reader.IsDBNull(8) ? null : (AttemptDetachment)reader.GetInt32(8),
    };

    /// <summary>Reads a recurring job from the columns the stores' SQL lists for one.</summary>
    public static RecurringJobRecord ReadRecurringJob<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows => new()
    {
        Name = reader.GetString(0),
        Origin = (RecurringJobOrigin)reader.GetInt32(1),
        State = (RecurringJobState)reader.GetInt32(2),
        StateBeforeOrphan = reader.IsDBNull(3) ? null : (RecurringJobState)reader.GetInt32(3),
        JobName = reader.GetString(4),
        Schedule = reader.GetString(5),
        TimeMode = (TimeMode)reader.GetInt32(6),
        TimeZone = Text(reader, 7),
        MisfirePolicy = (MisfirePolicy)reader.GetInt32(8),
        OverlapPolicy = (OverlapPolicy)reader.GetInt32(9),
        OrphanPolicy = (OrphanPolicy)reader.GetInt32(10),
        AllowRuntimeOverride = reader.GetBoolean(11),
        Payload = Text(reader, 12),
        DefinitionHash = Text(reader, 13),
        NextRunAt = OptionalTime<TRows>(reader, 14),
        MaxQueuedOccurrences = reader.GetInt32(15),
        MaxRunAllOccurrences = reader.GetInt32(16),
        ActiveFrom = OptionalTime<TRows>(reader, 17),
        ActiveUntil = OptionalTime<TRows>(reader, 18),
        Version = reader.GetInt64(19),
    };

    /// <summary>Reads a recurring job's last outcome from the columns the stores' outcome read selects.</summary>
    public static RecurringJobOutcome ReadOutcome<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows => new()
    {
        Kind = (RecurringJobOutcomeKind)reader.GetInt32(0),
        OccurrenceId = reader.GetInt64(1),
        ScheduledFor = TRows.Time(reader, 2),
        JobId = reader.IsDBNull(3) ? null : SqlStoreIds.ToJobId(reader.GetInt64(3)),
        SkipReason = reader.IsDBNull(4) ? null : (RecurringOccurrenceSkipReason)reader.GetInt32(4),
        At = TRows.Time(reader, 5),
    };

    /// <summary>Reads a rate limit from its limit, window ticks and sliding columns, starting at <paramref name="first"/>; null when none is set.</summary>
    public static RateLimit? ReadRateLimit(DbDataReader reader, int first) =>
        reader.IsDBNull(first)
            ? null
            : new RateLimit(
                reader.GetInt32(first),
                TimeSpan.FromTicks(reader.GetInt64(first + 1)),
                reader.GetBoolean(first + 2) ? RateLimitWindow.Sliding : RateLimitWindow.Fixed);

    /// <summary>Reads an API key from the columns the stores' SQL lists for one.</summary>
    public static ApiKeyInfo ReadApiKey<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows => new()
    {
        Name = reader.GetString(0),
        Scope = (ApiKeyScope)reader.GetInt32(1),
        KeyHash = reader.GetString(2),
        CreatedBy = reader.GetString(3),
        CreatedAt = TRows.Time(reader, 4),
        ExpiresAt = OptionalTime<TRows>(reader, 5),
        State = (ApiKeyState)reader.GetInt32(6),
        Dashboard = reader.GetString(7),
    };

    /// <summary>Reads a node's record from the columns the stores' node read lists.</summary>
    public static NodeRecord ReadNode<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows
    {
        var recurring = TRows.Map(reader, 2);
        return new NodeRecord
        {
            Node = reader.GetString(0),
            Names = TRows.Strings(reader, 1).ToFrozenSet(StringComparer.Ordinal),
            RecurringJobs = recurring.Count == 0 ? ReadOnlyDictionary<string, string>.Empty : recurring,
            LastHeartbeatAt = TRows.Time(reader, 3),
            Namespace = Text(reader, 4),
            StoppedAt = OptionalTime<TRows>(reader, 5),
        };
    }

    /// <summary>Reads a node sample from the columns the stores' SQL lists for one.</summary>
    public static NodeSample ReadNodeSample<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows => new()
    {
        Node = reader.GetString(0),
        TakenAt = TRows.Time(reader, 1),
        Cpu = reader.GetDouble(2),
        WorkingSet = reader.GetInt64(3),
        GcHeap = reader.GetInt64(4),
        ThreadPoolQueue = reader.GetInt64(5),
        InFlight = reader.GetInt32(6),
        Concurrency = reader.IsDBNull(7) ? null : reader.GetInt32(7),
        WorkerUtilisation = reader.IsDBNull(8) ? null : reader.GetDouble(8),
    };

    /// <summary>Reads a launch from the columns the stores' SQL lists for one.</summary>
    public static LaunchInfo ReadLaunch<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows => new()
    {
        Id = reader.GetInt64(0),
        Kind = (LaunchKind)reader.GetInt32(1),
        JobName = reader.GetString(2),
        JobId = reader.IsDBNull(3) ? null : SqlStoreIds.ToJobId(reader.GetInt64(3)),
        RecurringJobName = Text(reader, 4),
        LaunchedBy = reader.GetString(5),
        LaunchedAt = TRows.Time(reader, 6),
    };

    /// <summary>Reads a notification lease from the columns the alerts stores' lease reads select.</summary>
    public static NotificationLease ReadLease<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows =>
        new(reader.GetString(0), reader.GetString(1), TRows.Time(reader, 2));

    /// <summary>Reads a notification delivery from the columns the alerts stores' SQL lists for one.</summary>
    public static NotificationDelivery ReadDelivery<TRows>(DbDataReader reader)
        where TRows : struct, IStoreRows => new()
    {
        Id = reader.GetInt64(0),
        Rule = reader.GetString(1),
        Subject = reader.GetString(2),
        State = (NotificationDeliveryState)reader.GetInt32(3),
        IsTest = reader.GetBoolean(4),
        IsDigest = reader.GetBoolean(5),
        Attempts = reader.GetInt32(6),
        CreatedAt = TRows.Time(reader, 7),
        UpdatedAt = TRows.Time(reader, 8),
        Node = reader.GetString(9),
        NextAttemptAt = TRows.Time(reader, 10),
        LastError = Text(reader, 11),
        IsCapped = reader.GetBoolean(12),
        Digest = reader.GetBoolean(5) && !reader.IsDBNull(13)
            ? new NotificationDigest
            {
                SuppressedDeliveries = reader.GetInt32(13),
                SuppressedSubjects = reader.IsDBNull(14) ? 0 : reader.GetInt32(14),
                Subjects = reader.IsDBNull(15) ? [] : TRows.Strings(reader, 15),
            }
            : null,
    };

    /// <summary>Reads a time column that may be null.</summary>
    public static DateTimeOffset? OptionalTime<TRows>(DbDataReader reader, int ordinal)
        where TRows : struct, IStoreRows => reader.IsDBNull(ordinal) ? null : TRows.Time(reader, ordinal);

    /// <summary>Reads a text column that may be null.</summary>
    public static string? Text(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
