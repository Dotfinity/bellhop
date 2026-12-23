using Bellhop.Execution;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Scheduling;

/// <summary>
/// Operators' and application code's changes to the stored recurring jobs. Each write is one compare-and-set on the job
/// as it was read; a write that loses reads the job again and decides anew, up to <see cref="MaxWriteAttempts"/> times.
/// </summary>
/// <remarks>Names are checked before any message quotes them, so a message never carries a control character.</remarks>
internal sealed class RecurringJobManager(
    JobRegistry jobs,
    JobPayloads payloads,
    DeclaredRecurringJobs code,
    RecurringOccurrences occurrences,
    RecurringMissReports misses,
    NodeStore node,
    NodeIdentity identity,
    IOptions<BellhopOptions> bellhopOptions,
    BellhopRegistration bellhop,
    IServiceProvider services,
    ILogger<RecurringJobManager> logger) : IRecurringJobManager
{
    /// <summary>
    /// How many writes in a row one call may lose before it gives up. Each loss means another write to the job landed,
    /// so only a job that keeps changing under the call gets near it.
    /// </summary>
    public const int MaxWriteAttempts = 10;

    private const int _maxOccurrences = 1000;

    public Task AddAsync<TJob>(
        string name, string schedule, TJob? job = default, RecurringJobOptions? options = null, CancellationToken ct = default)
        where TJob : notnull =>
        AddAsync(name, schedule, typeof(TJob), job, options, ct);

    /// <summary>
    /// Adds a runtime-defined recurring job of the registered <paramref name="jobType"/>, as
    /// <see cref="AddAsync{TJob}"/> does, for a caller that knows the job type only at run time, such as the dashboard.
    /// </summary>
    /// <param name="name">The recurring job's name.</param>
    /// <param name="schedule">The schedule's text.</param>
    /// <param name="jobType">The registered job type each run creates.</param>
    /// <param name="job">The payload each run gets, a <paramref name="jobType"/>, or null for none.</param>
    /// <param name="options">How the schedule is evaluated and the job's policies; UTC and the default policies when null.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="ArgumentException">The name, schedule, options or payload is not valid; nothing was stored.</exception>
    /// <exception cref="InvalidOperationException">The job type is not registered, or the node is not running.</exception>
    /// <exception cref="RecurringJobRejectedException">A recurring job with the name is stored; nothing was changed.</exception>
    internal async Task AddAsync(string name, string schedule, Type jobType, object? job, RecurringJobOptions? options, CancellationToken ct)
    {
        var (definition, parsed, zone) = Prepare(name, schedule, jobType, job, options);
        var store = node.Get();
        var action = $"add the recurring job \"{name}\"";
        if (await InsertAsync(store, definition, parsed, zone, action, ct).ConfigureAwait(false))
        {
            return;
        }

        var existing = await FindAsync(store, name, action, ct).ConfigureAwait(false);
        throw existing is null ? Changed(name, "creation") : NameTaken(existing);
    }

    public async Task<bool> AddOrUpdateAsync<TJob>(
        string name, string schedule, TJob? job = default, RecurringJobOptions? options = null, CancellationToken ct = default)
        where TJob : notnull
    {
        var (definition, parsed, zone) = Prepare(name, schedule, typeof(TJob), job, options);
        var store = node.Get();
        var action = $"add or update the recurring job \"{name}\"";
        for (var attempt = 1; ; attempt++)
        {
            var stored = await FindAsync(store, name, action, ct).ConfigureAwait(false);
            if (stored is null)
            {
                // Another call added the name after this one read: what it stored is not this call's to overwrite unseen.
                if (!await InsertAsync(store, definition, parsed, zone, action, ct).ConfigureAwait(false))
                {
                    throw Changed(name, "creation");
                }

                return true;
            }

            RequireEditable(stored);
            if (!string.Equals(stored.JobName, definition.JobName, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"The recurring job \"{name}\" creates the job \"{stored.JobName}\", not \"{definition.JobName}\", so nothing was " +
                    "changed. An edit keeps the job type; remove the recurring job and add it again to change it.",
                    nameof(job));
            }

            // Updated or already so: either way the job was stored before this call.
            if (await EditAsync(store, stored, definition, parsed, zone, action, attempt, ct).ConfigureAwait(false) is not null)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Changes only the schedule, time mode and zone of a stored job whose definition may be edited at runtime; its
    /// payload and policies stay as stored. A changed schedule runs from now, as any edit's does. Never adds a job.
    /// </summary>
    /// <returns>True when the edit was stored; false when the job already had this schedule, time mode and zone.</returns>
    /// <exception cref="ArgumentException">The name, schedule, time mode or zone is not valid; nothing was changed.</exception>
    /// <exception cref="RecurringJobRejectedException">
    /// No job with the name is stored, its definition may not be edited at runtime, it is orphaned, or it kept changing
    /// under the call; nothing was changed.
    /// </exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    internal async Task<bool> EditScheduleAsync(string name, string schedule, TimeMode timeMode, string? timeZone, CancellationToken ct)
    {
        RequireName(name);
        ArgumentNullException.ThrowIfNull(schedule);
        if (FindScheduleProblem(schedule, timeMode, timeZone) is { } problem)
        {
            throw new ArgumentException(
                $"The recurring job \"{name}\" cannot have this schedule, so nothing was changed: {problem}", nameof(schedule));
        }

        var parsed = Schedule.Parse(schedule);
        var zone = ScheduleTimeZone.Resolve(timeMode, timeZone);
        var store = node.Get();
        var action = $"edit the schedule of the recurring job \"{name}\"";
        for (var attempt = 1; ; attempt++)
        {
            // Read afresh on every attempt, so the edit keeps whatever payload and policies the job has by then.
            var stored = await RequireStoredAsync(store, name, action, ct).ConfigureAwait(false);
            RequireEditable(stored);
            var definition = stored with { Schedule = parsed.ToString() ?? schedule, TimeMode = timeMode, TimeZone = timeZone };
            if (await EditAsync(store, stored, definition, parsed, zone, action, attempt, ct).ConfigureAwait(false) is { } edited)
            {
                return edited;
            }
        }
    }

    /// <summary>
    /// What is wrong with a schedule, time mode and zone a job is to be stored with, or null when the schedule reads and
    /// the zone resolves on this host. The answer quotes the schedule or zone, so check them for control characters first.
    /// </summary>
    internal static string? FindScheduleProblem(string schedule, TimeMode timeMode, string? timeZone)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        try
        {
            Schedule.Parse(schedule);
        }
        catch (FormatException exception)
        {
            return exception.Message;
        }

        try
        {
            ScheduleTimeZone.Resolve(timeMode, timeZone);
        }
        catch (ArgumentException exception)
        {
            return WithoutParameterName(exception);
        }

        return null;
    }

    /// <summary>
    /// The message of <paramref name="exception"/> without the parameter's name it ends with, which means nothing to
    /// whoever reads the problem.
    /// </summary>
    internal static string WithoutParameterName(ArgumentException exception)
    {
        var message = exception.Message;
        var suffix = $" (Parameter '{exception.ParamName}')";
        return exception.ParamName is not null && message.EndsWith(suffix, StringComparison.Ordinal) ? message[..^suffix.Length] : message;
    }

    /// <summary>
    /// Stores <paramref name="definition"/> over <paramref name="stored"/>: true when the write landed, false when nothing
    /// needed to change, null when it lost and the job is to be read again.
    /// </summary>
    private async Task<bool?> EditAsync(
        IJobStore store,
        RecurringJobRecord stored,
        RecurringJobRecord definition,
        ISchedule parsed,
        TimeZoneInfo zone,
        string action,
        int attempt,
        CancellationToken ct)
    {
        var name = stored.Name;
        var updated = stored with
        {
            Schedule = definition.Schedule,
            TimeMode = definition.TimeMode,
            TimeZone = definition.TimeZone,
            MisfirePolicy = definition.MisfirePolicy,
            MaxRunAllOccurrences = definition.MaxRunAllOccurrences,
            OverlapPolicy = definition.OverlapPolicy,
            MaxQueuedOccurrences = definition.MaxQueuedOccurrences,
            ActiveFrom = definition.ActiveFrom,
            ActiveUntil = definition.ActiveUntil,
            Payload = definition.Payload,
        };
        if (updated == stored)
        {
            BellhopLog.RecurringJobUnchanged(logger, name, "stored with this definition");
            return false;
        }

        // A new schedule runs from now: nothing of the old one is caught up, and what of it is overdue is missed.
        var scheduleChanged = !updated.HasSameScheduleAs(stored);
        RecurringMissReports.PassOver passOver = default;
        if (scheduleChanged)
        {
            var now = await CallStoreAsync(() => store.GetUtcNowAsync(ct), action, ct).ConfigureAwait(false);
            updated = updated with { NextRunAt = Schedule.NextOccurrence(ValidityWindow.Apply(parsed, updated.ActiveFrom, updated.ActiveUntil), now, zone) };
            passOver = PassedOver(stored, now, RecurringMissDropReason.ScheduleChange);
        }

        var edit = new RecurringJobWrite(stored, updated, passOver.LandsBefore, passOver.Missed);
        if (await WriteAsync(store, edit, "edit", action, attempt, ct).ConfigureAwait(false) is not { } result)
        {
            return null;
        }

        BellhopLog.RecurringJobEdited(logger, name, stored.Origin, updated.Schedule, updated.State, scheduleChanged, updated.NextRunAt);
        await misses.PassedOverAsync(name, passOver, "schedule change", result.Miss, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> RemoveAsync(string name, CancellationToken ct = default)
    {
        RequireName(name);
        var store = node.Get();
        var action = $"remove the recurring job \"{name}\"";
        for (var attempt = 1; ; attempt++)
        {
            var stored = await FindAsync(store, name, action, ct).ConfigureAwait(false);
            if (stored is null)
            {
                BellhopLog.RecurringJobUnchanged(logger, name, "absent");
                return false;
            }

            if (stored is { Origin: not RecurringJobOrigin.Runtime, State: not RecurringJobState.Orphaned })
            {
                var defined = DefinedIn(stored.Origin);
                throw new RecurringJobRejectedException(
                    name,
                    RecurringJobRejection.WouldBeRecreated,
                    stored.Origin,
                    $"The recurring job \"{name}\" is defined {defined} and is not orphaned, so it was not removed: it would be " +
                    $"re-created at the next start. Remove its declaration {defined} instead; once no running worker node " +
                    "declares it, it is orphaned and can be removed. To stop its occurrences now, pause it.");
            }

            var now = await CallStoreAsync(() => store.GetUtcNowAsync(ct), action, ct).ConfigureAwait(false);
            var passOver = PassedOver(stored, now, RecurringMissDropReason.Removed);
            var removal = new RecurringJobWrite(stored, null, passOver.LandsBefore, passOver.Missed);
            if (await WriteAsync(store, removal, "removal", action, attempt, ct).ConfigureAwait(false) is { } result)
            {
                BellhopLog.RecurringJobRemovedByOperator(logger, name, stored.Origin, stored.State);
                await misses.PassedOverAsync(name, passOver, "removal", result.Miss, ct).ConfigureAwait(false);
                return true;
            }
        }
    }

    public async Task<RecurringOccurrence> TriggerAsync(string name, object? job = null, CancellationToken ct = default)
    {
        RequireName(name);
        var store = node.Get();
        var action = $"trigger the recurring job \"{name}\"";
        var stored = await RequireStoredAsync(store, name, action, ct).ConfigureAwait(false);

        // The definition is only read: a trigger now changes neither the job's state nor its next run.
        var request = occurrences.Prepare(stored, job);
        var decision = await CallStoreAsync(
            async () => await store.CreateOccurrenceAsync(request, identity.Id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned nothing from CreateOccurrenceAsync; it must return what it decided."),
            action,
            ct).ConfigureAwait(false);
        await occurrences.ReportAsync(store, decision, ct).ConfigureAwait(false);

        // Under Inline execution an occurrence that started runs in the call, as an enqueue's job does. Resolved here, as
        // only Inline execution needs the runner.
        if (bellhop.RunsJobsInline && decision.Job is { State: JobState.Enqueued } started)
        {
            await services.GetRequiredService<InlineRunner>().RunCreatedAsync(store, [InlineWork.Of(started)], ct).ConfigureAwait(false);
        }

        return decision.Occurrence;
    }

    public async Task<bool> PauseAsync(string name, CancellationToken ct = default)
    {
        RequireName(name);
        var store = node.Get();
        var action = $"pause the recurring job \"{name}\"";
        for (var attempt = 1; ; attempt++)
        {
            var stored = await RequireStoredAsync(store, name, action, ct).ConfigureAwait(false);
            switch (stored.State)
            {
                case RecurringJobState.Paused:
                    BellhopLog.RecurringJobUnchanged(logger, name, "paused");
                    return false;
                case RecurringJobState.Orphaned:
                    throw Orphaned(stored, "paused");
            }

            var now = await CallStoreAsync(() => store.GetUtcNowAsync(ct), action, ct).ConfigureAwait(false);
            var passOver = PassedOver(stored, now, RecurringMissDropReason.Paused);
            var pause = new RecurringJobWrite(stored, stored with { State = RecurringJobState.Paused }, passOver.LandsBefore, passOver.Missed);
            if (await WriteAsync(store, pause, "pause", action, attempt, ct).ConfigureAwait(false) is { } result)
            {
                BellhopLog.RecurringJobPaused(logger, name);
                await misses.PassedOverAsync(name, passOver, "pause", result.Miss, ct).ConfigureAwait(false);
                return true;
            }
        }
    }

    public async Task<bool> ResumeAsync(string name, CancellationToken ct = default)
    {
        RequireName(name);
        var store = node.Get();
        var action = $"resume the recurring job \"{name}\"";
        for (var attempt = 1; ; attempt++)
        {
            var stored = await RequireStoredAsync(store, name, action, ct).ConfigureAwait(false);
            switch (stored.State)
            {
                case RecurringJobState.Active:
                    BellhopLog.RecurringJobUnchanged(logger, name, "active");
                    return false;
                case RecurringJobState.Orphaned:
                    throw Orphaned(stored, "resumed");
            }

            var now = await CallStoreAsync(() => store.GetUtcNowAsync(ct), action, ct).ConfigureAwait(false);
            var nextRunAt = Evaluate(stored, (schedule, zone) => Schedule.NextOccurrence(schedule, now, zone));
            var resume = new RecurringJobWrite(stored, stored with { State = RecurringJobState.Active, NextRunAt = nextRunAt });
            if (await WriteAsync(store, resume, "resume", action, attempt, ct).ConfigureAwait(false) is not null)
            {
                BellhopLog.RecurringJobResumed(logger, name, nextRunAt);
                return true;
            }
        }
    }

    public Task<IReadOnlyList<RecurringJobRecord>> ListAsync(CancellationToken ct = default) =>
        ReadAsync(node.Get(), "read the recurring jobs", ct);

    public async Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string name, int count, CancellationToken ct = default)
    {
        RequireName(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _maxOccurrences);
        var store = node.Get();
        var action = $"read the next occurrences of the recurring job \"{name}\"";
        var stored = await RequireStoredAsync(store, name, action, ct).ConfigureAwait(false);

        // An Active job's next run is its next occurrence even once it has passed; any other job would run from now.
        var now = stored.State == RecurringJobState.Active
            ? (DateTimeOffset?)null
            : await CallStoreAsync(() => store.GetUtcNowAsync(ct), action, ct).ConfigureAwait(false);
        return Evaluate(stored, () => code.NextOccurrences(stored, now, count).Occurrences);
    }

    public async Task<RecurringJobOutcome?> GetLastOutcomeAsync(string name, CancellationToken ct = default)
    {
        RequireName(name);
        var store = node.Get();
        var action = $"read the last outcome of the recurring job \"{name}\"";
        await RequireStoredAsync(store, name, action, ct).ConfigureAwait(false);
        var outcomes = await CallStoreAsync(
            async () => await store.GetLastOutcomesAsync([name], ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned nothing from GetLastOutcomesAsync; it must return the outcomes by name."),
            action,
            ct).ConfigureAwait(false);
        return outcomes.GetValueOrDefault(name);
    }

    /// <summary>Checks a call's arguments and builds the runtime-defined job they describe, with no NextRunAt yet.</summary>
    private (RecurringJobRecord Definition, ISchedule Schedule, TimeZoneInfo Zone) Prepare(
        string name, string schedule, Type jobType, object? job, RecurringJobOptions? options)
    {
        RequireName(name);
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(jobType);

        ISchedule parsed;
        try
        {
            parsed = Schedule.Parse(schedule);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException(
                $"The recurring job \"{name}\" has an invalid schedule, so nothing was stored or changed: {exception.Message}",
                nameof(schedule),
                exception);
        }

        options ??= RecurringJobOptions.Default;
        TimeZoneInfo zone;
        try
        {
            zone = options.Validate();
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException(
                $"The recurring job \"{name}\" has invalid options, so nothing was stored or changed: {exception.Message}",
                nameof(options),
                exception);
        }

        if (!jobs.TryGet(jobType, out var registration))
        {
            throw new InvalidOperationException(
                $"The job type {jobType.FullName} is not registered, so the recurring job \"{name}\" cannot create it. " +
                $"Register it with AddJob<{jobType.Name}, THandler>() or AddJobsFromAssemblyContaining<T>() in AddBellhop.");
        }

        var definition = new RecurringJobRecord
        {
            Name = name,
            Origin = RecurringJobOrigin.Runtime,
            State = RecurringJobState.Active,
            JobName = registration.Name,
            Schedule = parsed.ToString() ?? schedule,
            TimeMode = options.TimeMode,
            TimeZone = options.TimeZone,
            MisfirePolicy = options.MisfirePolicy,
            MaxRunAllOccurrences = options.MaxRunAllOccurrences,
            OverlapPolicy = options.OverlapPolicy,
            MaxQueuedOccurrences = options.MaxQueuedOccurrences,
            ActiveFrom = options.ActiveFrom,
            ActiveUntil = options.ActiveUntil,
            Payload = job is null ? null : WritePayload(registration, job),
        };
        return (definition, parsed, zone);
    }

    private string WritePayload(JobRegistration registration, object job) =>
        payloads.WriteWithin(registration, job, bellhopOptions.Value.PayloadHardLimit).Payload;

    /// <summary>Stores <paramref name="definition"/> as a new job next due after the store's now; false when the name is taken.</summary>
    private async Task<bool> InsertAsync(
        IJobStore store, RecurringJobRecord definition, ISchedule schedule, TimeZoneInfo zone, string action, CancellationToken ct)
    {
        var now = await CallStoreAsync(() => store.GetUtcNowAsync(ct), action, ct).ConfigureAwait(false);
        var created = definition with
        {
            NextRunAt = Schedule.NextOccurrence(ValidityWindow.Apply(schedule, definition.ActiveFrom, definition.ActiveUntil), now, zone),
        };
        if (await CallStoreAsync(() => store.WriteRecurringJobAsync(RecurringJobWrite.Add(created), misses.Node, ct), action, ct).ConfigureAwait(false) is null)
        {
            BellhopLog.RecurringWriteLost(logger, definition.Name, "creation");
            return false;
        }

        BellhopLog.RecurringJobAdded(logger, created.Name, created.Schedule, created.NextRunAt);
        return true;
    }

    /// <summary>Makes the write; null when it lost, so the caller reads the job again and decides anew.</summary>
    /// <exception cref="RecurringJobRejectedException">The write lost for the last time allowed; nothing changed.</exception>
    private async Task<RecurringJobWriteResult?> WriteAsync(
        IJobStore store, RecurringJobWrite request, string write, string action, int attempt, CancellationToken ct)
    {
        if (await CallStoreAsync(() => store.WriteRecurringJobAsync(request, misses.Node, ct), action, ct).ConfigureAwait(false) is { } result)
        {
            return result;
        }

        BellhopLog.RecurringWriteLost(logger, request.Name, write);
        return attempt < MaxWriteAttempts ? null : throw Changed(request.Name, write);
    }

    /// <summary>
    /// The instants <paramref name="stored"/> is overdue for, which a write that moves its next run or stops it drops,
    /// and the store time from which that no longer holds.
    /// </summary>
    private RecurringMissReports.PassOver PassedOver(RecurringJobRecord stored, DateTimeOffset now, RecurringMissDropReason droppedBy) =>
        RecurringMissReports.PassedOver(stored, now, droppedBy, () => code.ScheduleOf(stored));

    /// <summary>
    /// What <paramref name="evaluate"/> computes from the job's stored schedule and zone, with any failure of the
    /// schedule wrapped in one that names the job.
    /// </summary>
    /// <exception cref="InvalidOperationException">This node cannot read or evaluate the stored schedule.</exception>
    private T Evaluate<T>(RecurringJobRecord stored, Func<ISchedule, TimeZoneInfo, T> evaluate) =>
        Evaluate(stored, () =>
        {
            var (schedule, zone) = code.ScheduleOf(stored);
            return evaluate(schedule, zone);
        });

    /// <inheritdoc cref="Evaluate{T}(RecurringJobRecord, Func{ISchedule, TimeZoneInfo, T})"/>
    private static T Evaluate<T>(RecurringJobRecord stored, Func<T> evaluate)
    {
        try
        {
            return evaluate();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"This node cannot evaluate the schedule of the recurring job \"{stored.Name}\" ({stored.Schedule}), so nothing " +
                $"was changed: {exception.Message}",
                exception);
        }
    }

    private async Task<RecurringJobRecord> RequireStoredAsync(IJobStore store, string name, string action, CancellationToken ct) =>
        await FindAsync(store, name, action, ct).ConfigureAwait(false)
        ?? throw new RecurringJobRejectedException(
            name, RecurringJobRejection.NotFound, origin: null, $"No recurring job named \"{name}\" is stored, so nothing was changed.");

    // One job by its name, so the cost does not grow with the recurring jobs stored.
    private Task<RecurringJobRecord?> FindAsync(IJobStore store, string name, string action, CancellationToken ct) =>
        CallStoreAsync(() => store.GetRecurringJobAsync(name, ct), action, ct);

    private Task<IReadOnlyList<RecurringJobRecord>> ReadAsync(IJobStore store, string action, CancellationToken ct) =>
        CallStoreAsync(
            async () => await store.GetRecurringJobsAsync(null, null, ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from GetRecurringJobsAsync; it must return the recurring jobs."),
            action,
            ct);

    // The store contract documents NotSupportedException as a refusal before anything changed, so it is thrown without
    // the entry that says the change may have been made.
    private async Task<T> CallStoreAsync<T>(Func<Task<T>> call, string action, CancellationToken ct)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not NotSupportedException &&
            (exception is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            BellhopLog.RecurringManagementFailed(logger, action, exception);
            throw;
        }
    }

    /// <exception cref="RecurringJobRejectedException">The stored job's definition may not be edited at runtime.</exception>
    private static void RequireEditable(RecurringJobRecord stored)
    {
        switch (stored)
        {
            case { Origin: RecurringJobOrigin.Configuration, AllowRuntimeOverride: false }:
                throw new RecurringJobRejectedException(
                    stored.Name,
                    RecurringJobRejection.DefinedInConfiguration,
                    stored.Origin,
                    $"The recurring job \"{stored.Name}\" is defined in configuration and not marked AllowRuntimeOverride, so its " +
                    "definition cannot be edited at runtime; nothing was changed. Change its entry in configuration section " +
                    "Bellhop:RecurringJobs, or set AllowRuntimeOverride to true there. It can still be paused and resumed.");
            case { Origin: RecurringJobOrigin.Code, AllowRuntimeOverride: false }:
                throw new RecurringJobRejectedException(
                    stored.Name,
                    RecurringJobRejection.DefinedInCode,
                    stored.Origin,
                    $"The recurring job \"{stored.Name}\" is defined in code and not marked AllowRuntimeOverride, so its " +
                    "definition cannot be edited at runtime; nothing was changed. Change it in the code, or mark it " +
                    "AllowRuntimeOverride there. It can still be paused and resumed.");
            case { State: RecurringJobState.Orphaned }:
                throw Orphaned(stored, "edited");
        }
    }

    private static RecurringJobRejectedException NameTaken(RecurringJobRecord existing) =>
        new(
            existing.Name,
            RecurringJobRejection.NameTaken,
            existing.Origin,
            $"A recurring job named \"{existing.Name}\" is already stored, with origin {existing.Origin}: it is defined " +
            $"{DefinedIn(existing.Origin)}. Nothing was stored. Recurring job names are unique across code, configuration " +
            "and runtime, so choose another name.");

    private static RecurringJobRejectedException Orphaned(RecurringJobRecord stored, string change) =>
        new(
            stored.Name,
            RecurringJobRejection.Orphaned,
            stored.Origin,
            $"The recurring job \"{stored.Name}\" is orphaned: no running worker node declares it, so it cannot be {change}. " +
            "Nothing was changed. It returns to the state it had when a worker node that declares it runs again, and it can be removed.");

    private static RecurringJobRejectedException Changed(string name, string write) =>
        new(
            name,
            RecurringJobRejection.Changed,
            origin: null,
            $"The recurring job \"{name}\" changed while Bellhop wrote its {write}, so the call changed nothing. Read it again and decide anew.");

    private static string DefinedIn(RecurringJobOrigin origin) => origin switch
    {
        RecurringJobOrigin.Code => "in code",
        RecurringJobOrigin.Configuration => "in configuration",
        _ => "at runtime",
    };

    private static void RequireName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength) is { } problem)
        {
            throw new ArgumentException(
                $"The name is not a valid recurring job name, so nothing was stored or changed. {problem}", nameof(name));
        }
    }
}
