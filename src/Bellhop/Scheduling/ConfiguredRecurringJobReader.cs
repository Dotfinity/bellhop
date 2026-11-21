using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;

namespace Bellhop.Scheduling;

/// <summary>
/// Builds a recurring job from its entry under <c>Bellhop:RecurringJobs</c>: the definition it stores, as
/// <see cref="DeclaredRecurringJob"/> builds one from code, with origin Configuration.
/// </summary>
/// <remarks>
/// <para>
/// An entry's key is the job's name, and its settings are single values: <c>Job</c>, the job name or alias of a
/// registered job type, and <c>Schedule</c>, a cron expression or <c>@every</c> and an interval, are required; the rest
/// take the defaults of <see cref="RecurringJobOptions"/>. The enums are written by name, the bounds of the validity
/// window as instants with an offset, such as <c>2026-12-01T00:00:00Z</c>, and <c>Payload</c> as the JSON text of the
/// job each occurrence gets. Keys ignore case, as configuration does; a key Bellhop does not read is a problem, so a
/// misspelt setting is never silently left at its default.
/// </para>
/// <para>Values are quoted with their control characters escaped, so a problem's message never carries one into a log.</para>
/// </remarks>
internal static class ConfiguredRecurringJobReader
{
    public const string JobKey = "Job";
    public const string ScheduleKey = "Schedule";
    public const string PayloadKey = "Payload";

    private static readonly ImmutableArray<string> Keys =
    [
        JobKey,
        ScheduleKey,
        nameof(RecurringJobOptions.TimeMode),
        nameof(RecurringJobOptions.TimeZone),
        nameof(RecurringJobOptions.MisfirePolicy),
        nameof(RecurringJobOptions.MaxRunAllOccurrences),
        nameof(RecurringJobOptions.OverlapPolicy),
        nameof(RecurringJobOptions.MaxQueuedOccurrences),
        nameof(RecurringJobOptions.OrphanPolicy),
        nameof(RecurringJobOptions.AllowRuntimeOverride),
        nameof(RecurringJobOptions.ActiveFrom),
        nameof(RecurringJobOptions.ActiveUntil),
        PayloadKey,
    ];

    /// <summary>Builds the entry's job; false, with what is wrong, when the entry does not describe one this node can store.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="jobs">The registered job types.</param>
    /// <param name="payloads">Reads and writes the payload.</param>
    /// <param name="job">The job, when the entry is valid.</param>
    /// <param name="problem">The problem, a sentence that names the job, when it is not.</param>
    public static bool TryBuild(
        RecurringJobEntry entry,
        JobRegistry jobs,
        JobPayloads payloads,
        [NotNullWhen(true)] out DeclaredRecurringJob? job,
        [NotNullWhen(false)] out string? problem)
    {
        job = null;
        problem = FindProblem(entry, jobs, payloads, ref job) is { } found
            ? $"The recurring job {Quote(entry.Name)} in configuration section {RecurringJobsConfiguration.SectionPath} {found}"
            : null;
        return problem is null;
    }

    /// <summary>Quotes a value from configuration, with each control character written as an escape.</summary>
    public static string Quote(string value)
    {
        var quoted = new StringBuilder(value.Length + 2).Append('"');
        foreach (var c in value)
        {
            if (char.IsControl(c))
            {
                quoted.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
            else
            {
                quoted.Append(c);
            }
        }

        return quoted.Append('"').ToString();
    }

    private static string? FindProblem(RecurringJobEntry entry, JobRegistry jobs, JobPayloads payloads, ref DeclaredRecurringJob? job)
    {
        var settings = entry.Settings;
        if (NewJob.FindIdentifierProblem(entry.Name, NewJob.MaxNameLength) is { } nameProblem)
        {
            return $"has a name no store can keep: {nameProblem}";
        }

        if (settings.Keys.FirstOrDefault(key => !Keys.Contains(key, StringComparer.OrdinalIgnoreCase)) is { } unknown)
        {
            return $"has the setting {Quote(unknown)}, which Bellhop does not read. The settings of an entry are single values: " +
                $"{string.Join(", ", Keys)}; the {PayloadKey} is the JSON text of the job.";
        }

        if (!settings.TryGetValue(JobKey, out var jobName))
        {
            return $"has no {JobKey}: set it to the job name of a registered job type.";
        }

        if (!jobs.TryResolve(jobName, out var registration))
        {
            return $"has the {JobKey} {Quote(jobName)}, which is not the job name or alias of a job type registered on this node.";
        }

        if (!settings.TryGetValue(ScheduleKey, out var scheduleText))
        {
            return $"has no {ScheduleKey}: set it to a cron expression, or to @every and an interval such as @every 00:15:00.";
        }

        // The schedule's and zone's own problems quote them as they are, so a control character is refused first.
        foreach (var key in (string[])[ScheduleKey, nameof(RecurringJobOptions.TimeZone)])
        {
            if (settings.TryGetValue(key, out var text) && text.Any(char.IsControl))
            {
                return $"has the {key} {Quote(text)}, which holds a control character.";
            }
        }

        ISchedule schedule;
        try
        {
            schedule = Schedule.Parse(scheduleText);
        }
        catch (FormatException exception)
        {
            return $"has an invalid schedule: {exception.Message}";
        }

        if (FindOptionsProblem(settings, out var options) is { } optionsProblem)
        {
            return optionsProblem;
        }

        TimeZoneInfo zone;
        try
        {
            zone = options.Validate();
        }
        catch (ArgumentException exception)
        {
            return $"has invalid options: {exception.Message}";
        }

        string? payload = null;
        if (settings.TryGetValue(PayloadKey, out var payloadText))
        {
            // Read and written again, so the stored payload, and the hash, are the serializer's own form of the job.
            try
            {
                payload = payloads.Write(registration, payloads.Read(registration, payloadText));
            }
            catch (Exception exception) when (exception is JobPayloadException or ArgumentException)
            {
                return $"has a {PayloadKey} that is not a {registration.Name} job: {exception.Message}";
            }
        }

        job = new DeclaredRecurringJob(entry.Name, registration.Name, schedule, zone, options, payload, RecurringJobOrigin.Configuration);
        return null;
    }

    private static string? FindOptionsProblem(IReadOnlyDictionary<string, string> settings, out RecurringJobOptions options)
    {
        options = RecurringJobOptions.Default;
        string? problem = null;
        var timeMode = ReadEnum(settings, nameof(RecurringJobOptions.TimeMode), TimeMode.Utc, ref problem);
        var misfire = ReadEnum(settings, nameof(RecurringJobOptions.MisfirePolicy), MisfirePolicy.RunOnce, ref problem);
        var overlap = ReadEnum(settings, nameof(RecurringJobOptions.OverlapPolicy), OverlapPolicy.Skip, ref problem);
        var orphan = ReadEnum(settings, nameof(RecurringJobOptions.OrphanPolicy), OrphanPolicy.Orphan, ref problem);
        var maxRunAll = ReadInt(settings, nameof(RecurringJobOptions.MaxRunAllOccurrences), 1, ref problem);
        var maxQueued = ReadInt(settings, nameof(RecurringJobOptions.MaxQueuedOccurrences), 1, ref problem);
        var allowOverride = ReadBool(settings, nameof(RecurringJobOptions.AllowRuntimeOverride), ref problem);
        var activeFrom = ReadInstant(settings, nameof(RecurringJobOptions.ActiveFrom), ref problem);
        var activeUntil = ReadInstant(settings, nameof(RecurringJobOptions.ActiveUntil), ref problem);
        if (problem is not null)
        {
            return problem;
        }

        options = new RecurringJobOptions
        {
            TimeMode = timeMode,
            TimeZone = settings.GetValueOrDefault(nameof(RecurringJobOptions.TimeZone)),
            MisfirePolicy = misfire,
            MaxRunAllOccurrences = maxRunAll,
            OverlapPolicy = overlap,
            MaxQueuedOccurrences = maxQueued,
            OrphanPolicy = orphan,
            AllowRuntimeOverride = allowOverride,
            ActiveFrom = activeFrom,
            ActiveUntil = activeUntil,
        };
        return null;
    }

    // By name only: a number would bind any value, defined or not, and says nothing to whoever reads the entry.
    private static TEnum ReadEnum<TEnum>(IReadOnlyDictionary<string, string> settings, string key, TEnum fallback, ref string? problem)
        where TEnum : struct, Enum
    {
        if (problem is not null || !settings.TryGetValue(key, out var text))
        {
            return fallback;
        }

        // Matched against the names, since Enum.TryParse also reads a comma-separated list of names as their combination.
        var trimmed = text.Trim();
        if (Enum.GetNames<TEnum>().FirstOrDefault(n => string.Equals(n, trimmed, StringComparison.OrdinalIgnoreCase)) is { } name)
        {
            return Enum.Parse<TEnum>(name);
        }

        problem = $"has the {key} {Quote(text)}, which is not one of {string.Join(", ", Enum.GetNames<TEnum>())}.";
        return fallback;
    }

    private static int ReadInt(IReadOnlyDictionary<string, string> settings, string key, int fallback, ref string? problem)
    {
        if (problem is not null || !settings.TryGetValue(key, out var text))
        {
            return fallback;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        problem = $"has the {key} {Quote(text)}, which is not a whole number.";
        return fallback;
    }

    private static bool ReadBool(IReadOnlyDictionary<string, string> settings, string key, ref string? problem)
    {
        if (problem is not null || !settings.TryGetValue(key, out var text))
        {
            return false;
        }

        if (bool.TryParse(text, out var value))
        {
            return value;
        }

        problem = $"has the {key} {Quote(text)}, which is not true or false.";
        return false;
    }

    // An instant needs its offset: without one it would be read in the zone of whichever machine read it.
    private static DateTimeOffset? ReadInstant(IReadOnlyDictionary<string, string> settings, string key, ref string? problem)
    {
        if (problem is not null || !settings.TryGetValue(key, out var text))
        {
            return null;
        }

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var read) &&
            read.Kind != DateTimeKind.Unspecified &&
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
        {
            return instant;
        }

        problem = $"has the {key} {Quote(text)}, which is not an instant with its offset, such as 2026-12-01T00:00:00Z or " +
            "2026-12-01T00:00:00+01:00.";
        return null;
    }
}
