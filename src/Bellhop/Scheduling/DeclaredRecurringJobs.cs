using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.Options;

namespace Bellhop.Scheduling;

/// <summary>
/// The recurring jobs this node declares, each built into the definition it stores: in code, with [Recurring] or
/// AddRecurring, and in configuration section <c>Bellhop:RecurringJobs</c>, read through IOptionsMonitor. Built on first
/// use; the startup check uses it first, so a declaration that cannot be built fails the start before the store is
/// touched.
/// </summary>
/// <remarks>
/// <para>
/// The code is built once. A reload of the configuration is only noted when it happens; the heartbeat duty's loop takes
/// it (<see cref="TakeConfigurationChange"/>), checks it and applies it (<see cref="Apply"/>), so a change is applied as
/// a whole, from one thread, and one that is not valid leaves every configured job as it was. A reload stays pending
/// until it is applied, or found to change nothing, so one that a failing store or a refusal held back is taken again.
/// </para>
/// <para>A name is declared once: in code or in configuration, never both.</para>
/// </remarks>
internal sealed class DeclaredRecurringJobs : IDisposable
{
    private readonly JobRegistry _jobs;
    private readonly JobPayloads _payloads;
    private readonly IOptionsMonitor<RecurringJobsConfiguration>? _configuration;
    private readonly IDisposable? _subscription;
    private readonly Lazy<Declarations> _atStart;
    private Declarations? _reloaded;
    private int _changes;
    private int _settled;

    public DeclaredRecurringJobs(JobRegistry jobs, JobPayloads payloads, IOptionsMonitor<RecurringJobsConfiguration>? configuration = null)
    {
        _jobs = jobs;
        _payloads = payloads;
        _configuration = configuration;
        _subscription = configuration?.OnChange((_, _) => Interlocked.Increment(ref _changes));
        _atStart = new Lazy<Declarations>(BuildAtStart);
    }

    /// <summary>The declared jobs by name, of both origins.</summary>
    /// <exception cref="InvalidOperationException">At first use: a declared job is not valid; the message names each one and its problem.</exception>
    public FrozenDictionary<string, DeclaredRecurringJob> Declared => Current.All;

    private Declarations Current => Volatile.Read(ref _reloaded) ?? _atStart.Value;

    /// <summary>Each declared job's name with the hash of its definition, as the node's heartbeat publishes them.</summary>
    public IReadOnlyDictionary<string, string> Hashes() => Declared.ToDictionary(d => d.Key, d => d.Value.DefinitionHash, StringComparer.Ordinal);

    public bool TryGet(string name, [NotNullWhen(true)] out DeclaredRecurringJob? job) => Declared.TryGetValue(name, out job);

    /// <summary>
    /// The configuration's recurring jobs as they are now, built and checked, while a reload since the last one applied
    /// is pending; null when none is, or when the reload left every configured job as it was, which settles it. Nothing
    /// changes until <see cref="Apply"/>. Only one thread calls it at a time: the heartbeat duty's loop.
    /// </summary>
    /// <exception cref="InvalidOperationException">The declarations at start are not valid, which already failed the start.</exception>
    public RecurringConfigurationChange? TakeConfigurationChange()
    {
        var current = Current;
        var changes = Volatile.Read(ref _changes);
        if (_configuration is null || changes == _settled)
        {
            return null;
        }

        var problems = new List<string>();
        var configured = BuildConfigured(_configuration.CurrentValue, current.Code, problems);
        if (problems.Count == 0 && IsSame(configured, current.Configured))
        {
            // A reload of other configuration, or one that rewrote the same entries.
            _settled = changes;
            return null;
        }

        return new RecurringConfigurationChange(changes, current.Configured, problems.Count == 0 ? configured : null, problems);
    }

    /// <summary>
    /// Declares the configured jobs of <paramref name="change"/> in place of the ones before, and settles the reloads it
    /// read; the code's jobs stay.
    /// </summary>
    /// <exception cref="ArgumentException">The change has problems, so it has nothing to apply.</exception>
    public void Apply(RecurringConfigurationChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var configured = change.Configured ?? throw new ArgumentException("A configuration change with problems is not applied.", nameof(change));
        Volatile.Write(ref _reloaded, new Declarations(Current.Code, configured));
        _settled = change.Changes;
    }

    public void Dispose() => _subscription?.Dispose();

    /// <summary>
    /// The schedule and zone a stored job is evaluated with, limited to its stored validity window. While the stored
    /// schedule is this node's declaration's, it is the declared schedule instance, because an application's schedule
    /// cannot be read back from its text.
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

    private Declarations BuildAtStart()
    {
        // The change count is read before the configuration, so a reload while this runs is taken again later.
        _settled = Volatile.Read(ref _changes);
        var problems = new List<string>();
        var code = BuildCode(_jobs, _payloads, problems);
        var configured = _configuration is null
            ? FrozenDictionary<string, DeclaredRecurringJob>.Empty
            : BuildConfigured(_configuration.CurrentValue, code, problems);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Bellhop's recurring jobs are not declared correctly: {string.Join(" ", problems)}");
        }

        return new Declarations(code, configured);
    }

    private static bool IsSame(FrozenDictionary<string, DeclaredRecurringJob> configured, FrozenDictionary<string, DeclaredRecurringJob> before) =>
        configured.Count == before.Count &&
        configured.All(d => before.TryGetValue(d.Key, out var job) && string.Equals(job.DefinitionHash, d.Value.DefinitionHash, StringComparison.Ordinal));

    private FrozenDictionary<string, DeclaredRecurringJob> BuildConfigured(
        RecurringJobsConfiguration configuration, FrozenDictionary<string, DeclaredRecurringJob> code, List<string> problems)
    {
        var configured = new Dictionary<string, DeclaredRecurringJob>(StringComparer.Ordinal);
        foreach (var entry in configuration.Entries)
        {
            if (!ConfiguredRecurringJobReader.TryBuild(entry, _jobs, _payloads, out var job, out var problem))
            {
                problems.Add(problem);
            }
            else if (code.ContainsKey(job.Name))
            {
                problems.Add(
                    $"The recurring job {ConfigurationText.Quote(job.Name)} is declared both in code and in configuration " +
                    $"section {RecurringJobsConfiguration.SectionPath}; a name is declared in one of them only, so remove the other.");
            }
            else
            {
                // Configuration keys ignore case, so two entries never share a name.
                configured.TryAdd(job.Name, job);
            }
        }

        return configured.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static FrozenDictionary<string, DeclaredRecurringJob> BuildCode(JobRegistry jobs, JobPayloads payloads, List<string> problems)
    {
        var declared = new Dictionary<string, DeclaredRecurringJob>(StringComparer.Ordinal);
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

    /// <summary>One set of declarations: the code's, the configuration's, and both by name.</summary>
    private sealed class Declarations(FrozenDictionary<string, DeclaredRecurringJob> code, FrozenDictionary<string, DeclaredRecurringJob> configured)
    {
        public FrozenDictionary<string, DeclaredRecurringJob> Code { get; } = code;

        public FrozenDictionary<string, DeclaredRecurringJob> Configured { get; } = configured;

        public FrozenDictionary<string, DeclaredRecurringJob> All { get; } =
            code.Concat(configured).ToFrozenDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal);
    }
}
