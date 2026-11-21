using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Bellhop.Scheduling;

/// <summary>
/// A recurring job as this node's code or configuration declares it: the definition it stores, with the hash every node
/// with the same declaration computes alike, and the schedule instance it evaluates.
/// </summary>
internal sealed class DeclaredRecurringJob
{
    /// <summary>
    /// What the hash of a configuration definition starts with, so a heartbeat, which publishes only each name's hash,
    /// tells which origin declares the name. A code definition's hash is the bare hex digest, as before configuration.
    /// </summary>
    public const string ConfigurationHashPrefix = "configuration:";

    public DeclaredRecurringJob(
        string name,
        string jobName,
        ISchedule schedule,
        TimeZoneInfo zone,
        RecurringJobOptions options,
        string? payload,
        RecurringJobOrigin origin = RecurringJobOrigin.Code)
    {
        Origin = origin;
        Name = name;
        RawSchedule = schedule;
        Schedule = ValidityWindow.Apply(schedule, options.ActiveFrom, options.ActiveUntil);
        Zone = zone;

        var definition = new RecurringJobRecord
        {
            Name = name,
            Origin = origin,
            State = RecurringJobState.Active,
            JobName = jobName,
            Schedule = schedule.ToString() ?? string.Empty,
            TimeMode = options.TimeMode,
            TimeZone = options.TimeZone,
            MisfirePolicy = options.MisfirePolicy,
            MaxRunAllOccurrences = options.MaxRunAllOccurrences,
            OverlapPolicy = options.OverlapPolicy,
            MaxQueuedOccurrences = options.MaxQueuedOccurrences,
            OrphanPolicy = options.OrphanPolicy,
            AllowRuntimeOverride = options.AllowRuntimeOverride,
            ActiveFrom = options.ActiveFrom,
            ActiveUntil = options.ActiveUntil,
            Payload = payload,
        };
        var hash = Hash(definition);
        Definition = definition with { DefinitionHash = origin == RecurringJobOrigin.Configuration ? ConfigurationHashPrefix + hash : hash };
    }

    public string Name { get; }

    /// <summary>Where the job is declared: <see cref="RecurringJobOrigin.Code"/> or <see cref="RecurringJobOrigin.Configuration"/>.</summary>
    public RecurringJobOrigin Origin { get; }

    /// <summary>The schedule as declared, without the validity window.</summary>
    public ISchedule RawSchedule { get; }

    /// <summary>The schedule limited to the declared validity window, which every evaluation of this definition uses.</summary>
    public ISchedule Schedule { get; }

    /// <summary>The zone the schedule is evaluated in: UTC, or the job's IANA zone.</summary>
    public TimeZoneInfo Zone { get; }

    /// <summary>The declared definition as a new Active job with no NextRunAt yet.</summary>
    public RecurringJobRecord Definition { get; }

    public string DefinitionHash => Definition.DefinitionHash!;

    /// <summary>The job to create from this declaration, Active and next due after <paramref name="now"/>.</summary>
    public RecurringJobRecord Create(DateTimeOffset now) => Definition with { NextRunAt = NextAfter(now) };

    /// <summary>
    /// <paramref name="stored"/> with this declaration's definition and hash. Its origin and state are kept, and its
    /// NextRunAt too unless the schedule, time mode, zone or validity window changed, when it is the new schedule's next
    /// occurrence after <paramref name="now"/>.
    /// </summary>
    public RecurringJobRecord ApplyTo(RecurringJobRecord stored, DateTimeOffset now) =>
        Definition with
        {
            Origin = stored.Origin,
            State = stored.State,
            StateBeforeOrphan = stored.StateBeforeOrphan,
            NextRunAt = Definition.HasSameScheduleAs(stored) ? stored.NextRunAt : NextAfter(now),
        };

    /// <summary>
    /// The first occurrence of this declaration's schedule strictly after <paramref name="after"/>, within its validity
    /// window; null when there is none.
    /// </summary>
    public DateTimeOffset? NextAfter(DateTimeOffset after) => Scheduling.Schedule.NextOccurrence(Schedule, after, Zone);

    /// <summary>The origin that declares a definition whose hash a node published.</summary>
    public static RecurringJobOrigin OriginOf(string hash) =>
        hash.StartsWith(ConfigurationHashPrefix, StringComparison.Ordinal) ? RecurringJobOrigin.Configuration : RecurringJobOrigin.Code;

    // Each field is written with its length, so no two definitions give the same text; null is written as length -1.
    // The leading version lets a later release change what is hashed on purpose.
    private static string Hash(RecurringJobRecord definition)
    {
        var text = new StringBuilder("bellhop-recurring-3;");
        Append(text, definition.JobName);
        Append(text, definition.Schedule);
        Append(text, ((int)definition.TimeMode).ToString(CultureInfo.InvariantCulture));
        Append(text, definition.TimeZone);
        Append(text, ((int)definition.MisfirePolicy).ToString(CultureInfo.InvariantCulture));
        Append(text, definition.MaxRunAllOccurrences.ToString(CultureInfo.InvariantCulture));
        Append(text, ((int)definition.OverlapPolicy).ToString(CultureInfo.InvariantCulture));
        Append(text, definition.MaxQueuedOccurrences.ToString(CultureInfo.InvariantCulture));
        Append(text, ((int)definition.OrphanPolicy).ToString(CultureInfo.InvariantCulture));
        Append(text, definition.AllowRuntimeOverride ? "1" : "0");
        Append(text, definition.Payload);

        // Only a definition with a window hashes it, so every hash of a job without one stays what earlier releases computed.
        if (definition.ActiveFrom is not null || definition.ActiveUntil is not null)
        {
            Append(text, definition.ActiveFrom?.UtcTicks.ToString(CultureInfo.InvariantCulture));
            Append(text, definition.ActiveUntil?.UtcTicks.ToString(CultureInfo.InvariantCulture));
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void Append(StringBuilder text, string? value)
    {
        text.Append((value?.Length ?? -1).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append(';');
    }
}
