using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;

namespace Bellhop.Scheduling;

/// <summary>
/// The recurring jobs this node's code declares, with [Recurring] or AddRecurring, each built into the definition it
/// stores. Built once, on first use; the startup check uses it first, so a definition that cannot be built fails the
/// start before the store is touched.
/// </summary>
internal sealed class DeclaredRecurringJobs(JobRegistry jobs, JobPayloads payloads)
{
    private readonly Lazy<FrozenDictionary<string, DeclaredRecurringJob>> _declared = new(() => Build(jobs, payloads));

    /// <summary>The declared jobs by name.</summary>
    /// <exception cref="InvalidOperationException">A declared job is not valid; the message names each one and its problem.</exception>
    public FrozenDictionary<string, DeclaredRecurringJob> Declared => _declared.Value;

    /// <summary>Each declared job's name with the hash of its code definition, as the node's heartbeat publishes them.</summary>
    public IReadOnlyDictionary<string, string> Hashes() => Declared.ToDictionary(d => d.Key, d => d.Value.DefinitionHash, StringComparer.Ordinal);

    public bool TryGet(string name, [NotNullWhen(true)] out DeclaredRecurringJob? job) => Declared.TryGetValue(name, out job);

    /// <summary>
    /// The schedule and zone a stored job is evaluated with, limited to its stored validity window. While the stored
    /// schedule is this node's code's, it is the code's own schedule instance, because an application's schedule cannot
    /// be read back from its text.
    /// </summary>
    /// <exception cref="FormatException">The stored schedule is not text this node can read.</exception>
    /// <exception cref="ArgumentException">The stored time mode and zone do not resolve to a zone on this host.</exception>
    public (ISchedule Schedule, TimeZoneInfo Zone) ScheduleOf(RecurringJobRecord stored)
    {
        var (schedule, zone) = TryGet(stored.Name, out var job) && stored.HasSameRecurrenceAs(job.Definition)
            ? (job.RawSchedule, job.Zone)
            : (Scheduling.Schedule.Parse(stored.Schedule), ScheduleTimeZone.Resolve(stored.TimeMode, stored.TimeZone));
        return (ValidityWindow.Apply(schedule, stored.ActiveFrom, stored.ActiveUntil), zone);
    }

    /// <summary>
    /// A stored job's next occurrences, as UTC instants, with the zone they are evaluated in. An Active job's start at
    /// its next run, even once that has passed; any other job's at the schedule's first occurrence after
    /// <paramref name="now"/>, since it would run again from then.
    /// </summary>
    /// <param name="stored">The stored job.</param>
    /// <param name="now">The store's time; read only for a job that is not Active.</param>
    /// <param name="count">The most occurrences to compute, at least 1.</param>
    /// <exception cref="FormatException">The stored schedule is not text this node can read.</exception>
    /// <exception cref="ArgumentException">The stored time mode and zone do not resolve to a zone on this host.</exception>
    /// <exception cref="InvalidOperationException">The schedule returned an occurrence that does not move on.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than 1.</exception>
    public (IReadOnlyList<DateTimeOffset> Occurrences, TimeZoneInfo Zone) NextOccurrences(
        RecurringJobRecord stored, DateTimeOffset? now, int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        var (schedule, zone) = ScheduleOf(stored);
        var occurrences = new List<DateTimeOffset>(count);
        var next = stored.State == RecurringJobState.Active
            ? stored.NextRunAt
            : Scheduling.Schedule.NextOccurrence(
                schedule, now ?? throw new ArgumentNullException(nameof(now), "A job that is not Active runs again from now."), zone);
        while (next is { } occurrence)
        {
            occurrences.Add(occurrence);
            if (occurrences.Count == count)
            {
                break;
            }

            next = Scheduling.Schedule.NextOccurrence(schedule, occurrence, zone);
        }

        return (occurrences, zone);
    }

    private static FrozenDictionary<string, DeclaredRecurringJob> Build(JobRegistry jobs, JobPayloads payloads)
    {
        var declared = new Dictionary<string, DeclaredRecurringJob>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var registration in jobs.Registrations.OrderBy(r => r.JobType.FullName, StringComparer.Ordinal))
        {
            foreach (var (name, definition) in jobs.GetMetadata(registration).Recurring.OrderBy(d => d.Key, StringComparer.Ordinal))
            {
                if (TryBuild(registration, name, definition, payloads, out var job, out var problem))
                {
                    // A name declared by two job types is already a registration problem the start reports first.
                    declared.TryAdd(name, job);
                }
                else
                {
                    problems.Add($"The recurring job \"{name}\" of {registration.JobType.FullName} {problem}");
                }
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Bellhop's recurring jobs are not declared correctly: {string.Join(" ", problems)}");
        }

        return declared.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static bool TryBuild(
        JobRegistration registration,
        string name,
        RecurringDefinition definition,
        JobPayloads payloads,
        [NotNullWhen(true)] out DeclaredRecurringJob? job,
        [NotNullWhen(false)] out string? problem)
    {
        job = null;
        if (NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength) is { } nameProblem)
        {
            problem = $"has a name no store can keep: {nameProblem}";
            return false;
        }

        if (NewJob.FindIdentifierProblem(registration.Name, NewJob.MaxNameLength) is { } jobNameProblem)
        {
            problem = $"creates the job \"{registration.Name}\", whose name no store can keep: {jobNameProblem}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(definition.Schedule.ToString()))
        {
            problem = $"has an invalid schedule: its schedule {definition.Schedule.GetType().FullName} has no text, " +
                "which the stored definition and its hash need.";
            return false;
        }

        TimeZoneInfo zone;
        try
        {
            zone = definition.Options.Validate();
        }
        catch (ArgumentException exception)
        {
            problem = $"has invalid options: {exception.Message}";
            return false;
        }

        string? payload = null;
        if (definition.Job is { } instance)
        {
            try
            {
                payload = payloads.Write(registration, instance);
            }
            catch (Exception exception) when (exception is JobPayloadException or ArgumentException)
            {
                problem = $"has a payload that cannot be stored: {exception.Message}";
                return false;
            }
        }

        job = new DeclaredRecurringJob(name, registration.Name, definition.Schedule, zone, definition.Options, payload);
        problem = null;
        return true;
    }
}
