using System.Text;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Scheduling;

/// <summary>
/// Operators' and application code's changes to the stored recurring jobs. Each write is one compare-and-set on the job
/// as it was read; a write that loses is refused, not retried.
/// </summary>
/// <remarks>Names are checked before any message quotes them, so a message never carries a control character.</remarks>
internal sealed class RecurringJobManager(
    JobRegistry jobs,
    JobPayloads payloads,
    CodeRecurringJobs code,
    RecurringOccurrences occurrences,
    NodeStore node,
    NodeIdentity identity,
    IOptions<BellhopOptions> bellhopOptions,
    ILogger<RecurringJobManager> logger) : IRecurringJobManager
{
    private const int MaxOccurrences = 1000;

    public async Task AddAsync<TJob>(
        string name, string schedule, TJob? job = default, RecurringJobOptions? options = null, CancellationToken ct = default)
        where TJob : notnull
    {
        var (definition, parsed, zone) = Prepare(name, schedule, job, options);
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
        var (definition, parsed, zone) = Prepare(name, schedule, job, options);
        var store = node.Get();
        var action = $"add or update the recurring job \"{name}\"";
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

        var updated = stored with
        {
            Schedule = definition.Schedule,
            TimeMode = definition.TimeMode,
            TimeZone = definition.TimeZone,
            MisfirePolicy = definition.MisfirePolicy,
            OverlapPolicy = definition.OverlapPolicy,
            MaxQueuedOccurrences = definition.MaxQueuedOccurrences,
            Payload = definition.Payload,
        };
        if (updated == stored)
        {
            BellhopLog.RecurringJobUnchanged(logger, name, "stored with this definition");
            return false;
        }

        // A new schedule runs from now: nothing of the old one is caught up.
        var scheduleChanged = !updated.HasSameScheduleAs(stored);
        if (scheduleChanged)
        {
            var now = await CallStoreAsync(() => store.GetUtcNowAsync(ct), action, ct).ConfigureAwait(false);
            updated = updated with { NextRunAt = Schedule.NextOccurrence(parsed, now, zone) };
        }

        await ReplaceAsync(store, stored, updated, "edit", action, ct).ConfigureAwait(false);
        BellhopLog.RecurringJobEdited(logger, name, stored.Origin, updated.Schedule, updated.State, scheduleChanged, updated.NextRunAt);
        return false;
    }

    public async Task<bool> RemoveAsync(string name, CancellationToken ct = default)
    {
        RequireName(name);
        var store = node.Get();
        var action = $"remove the recurring job \"{name}\"";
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

        await ReplaceAsync(store, stored, null, "removal", action, ct).ConfigureAwait(false);
        BellhopLog.RecurringJobRemovedByOperator(logger, name, stored.Origin, stored.State);
        return true;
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
            ct,
            isRejection: static exception => exception is NotSupportedException).ConfigureAwait(false);
        await occurrences.ReportAsync(store, decision, ct).ConfigureAwait(false);
        return decision.Occurrence;
    }

    public async Task<bool> PauseAsync(string name, CancellationToken ct = default)
    {
        RequireName(name);
        var store = node.Get();
        var action = $"pause the recurring job \"{name}\"";
        var stored = await RequireStoredAsync(store, name, action, ct).ConfigureAwait(false);
        switch (stored.State)
        {
            case RecurringJobState.Paused:
                BellhopLog.RecurringJobUnchanged(logger, name, "paused");
                return false;
            case RecurringJobState.Orphaned:
                throw Orphaned(stored, "paused");
        }

        await ReplaceAsync(store, stored, stored with { State = RecurringJobState.Paused }, "pause", action, ct).ConfigureAwait(false);
        BellhopLog.RecurringJobPaused(logger, name);
        return true;
    }

    public async Task<bool> ResumeAsync(string name, CancellationToken ct = default)
    {
        RequireName(name);
        var store = node.Get();
        var action = $"resume the recurring job \"{name}\"";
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
        var resumed = stored with { State = RecurringJobState.Active, NextRunAt = nextRunAt };
        await ReplaceAsync(store, stored, resumed, "resume", action, ct).ConfigureAwait(false);
        BellhopLog.RecurringJobResumed(logger, name, nextRunAt);
        return true;
    }

    public Task<IReadOnlyList<RecurringJobRecord>> ListAsync(CancellationToken ct = default) =>
        ReadAsync(node.Get(), "read the recurring jobs", ct);

    public async Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string name, int count, CancellationToken ct = default)
    {
        RequireName(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, MaxOccurrences);
        var store = node.Get();
        var action = $"read the next occurrences of the recurring job \"{name}\"";
        var stored = await RequireStoredAsync(store, name, action, ct).ConfigureAwait(false);

        // An Active job's next run is its next occurrence even once it has passed; any other job would run from now.
        var from = stored.State == RecurringJobState.Active
            ? (DateTimeOffset?)null
            : await CallStoreAsync(() => store.GetUtcNowAsync(ct), action, ct).ConfigureAwait(false);
        return Evaluate(stored, (schedule, zone) =>
        {
            var occurrences = new List<DateTimeOffset>(count);
            var next = from is { } now ? Schedule.NextOccurrence(schedule, now, zone) : stored.NextRunAt;
            while (next is { } occurrence)
            {
                occurrences.Add(occurrence);
                if (occurrences.Count == count)
                {
                    break;
                }

                next = Schedule.NextOccurrence(schedule, occurrence, zone);
            }

            return occurrences;
        });
    }

    public async Task<RecurringJobOutcome?> GetLastOutcomeAsync(string name, CancellationToken ct = default)
    {
        RequireName(name);
        var store = node.Get();
        await RequireStoredAsync(store, name, $"read the last outcome of the recurring job \"{name}\"", ct).ConfigureAwait(false);

        // This version records no occurrence's outcome yet.
        return null;
    }

    /// <summary>Checks a call's arguments and builds the runtime-defined job they describe, with no NextRunAt yet.</summary>
    private (RecurringJobRecord Definition, ISchedule Schedule, TimeZoneInfo Zone) Prepare<TJob>(
        string name, string schedule, TJob? job, RecurringJobOptions? options)
        where TJob : notnull
    {
        RequireName(name);
        ArgumentNullException.ThrowIfNull(schedule);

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

        if (!jobs.TryGet(typeof(TJob), out var registration))
        {
            throw new InvalidOperationException(
                $"The job type {typeof(TJob).FullName} is not registered, so the recurring job \"{name}\" cannot create it. " +
                $"Register it with AddJob<{typeof(TJob).Name}, THandler>() or AddJobsFromAssemblyContaining<T>() in AddBellhop.");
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
            OverlapPolicy = options.OverlapPolicy,
            MaxQueuedOccurrences = options.MaxQueuedOccurrences,
            Payload = job is null ? null : WritePayload(registration, job),
        };
        return (definition, parsed, zone);
    }

    private string WritePayload(JobRegistration registration, object job)
    {
        var payload = payloads.Write(registration, job);
        var size = (long)Encoding.UTF8.GetByteCount(payload);
        var limit = bellhopOptions.Value.PayloadHardLimit;
        return size > limit ? throw new JobPayloadTooLargeException(registration.Name, size, limit) : payload;
    }

    /// <summary>Stores <paramref name="definition"/> as a new job next due after the store's now; false when the name is taken.</summary>
    private async Task<bool> InsertAsync(
        IJobStore store, RecurringJobRecord definition, ISchedule schedule, TimeZoneInfo zone, string action, CancellationToken ct)
    {
        var now = await CallStoreAsync(() => store.GetUtcNowAsync(ct), action, ct).ConfigureAwait(false);
        var created = definition with { NextRunAt = Schedule.NextOccurrence(schedule, now, zone) };
        if (!await CallStoreAsync(() => store.AddRecurringJobAsync(created, ct), action, ct).ConfigureAwait(false))
        {
            BellhopLog.RecurringWriteLost(logger, definition.Name, "creation");
            return false;
        }

        BellhopLog.RecurringJobAdded(logger, created.Name, created.Schedule, created.NextRunAt);
        return true;
    }

    /// <exception cref="RecurringJobRejectedException">The write lost to another; nothing changed.</exception>
    private async Task ReplaceAsync(
        IJobStore store, RecurringJobRecord read, RecurringJobRecord? replacement, string write, string action, CancellationToken ct)
    {
        if (!await CallStoreAsync(() => store.ReplaceRecurringJobAsync(read, replacement, ct), action, ct).ConfigureAwait(false))
        {
            BellhopLog.RecurringWriteLost(logger, read.Name, write);
            throw Changed(read.Name, write);
        }
    }

    /// <summary>
    /// What <paramref name="evaluate"/> computes from the job's stored schedule and zone, with any failure of the
    /// schedule wrapped in one that names the job.
    /// </summary>
    /// <exception cref="InvalidOperationException">This node cannot read or evaluate the stored schedule.</exception>
    private T Evaluate<T>(RecurringJobRecord stored, Func<ISchedule, TimeZoneInfo, T> evaluate)
    {
        try
        {
            var (schedule, zone) = code.ScheduleOf(stored);
            return evaluate(schedule, zone);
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

    private async Task<RecurringJobRecord?> FindAsync(IJobStore store, string name, string action, CancellationToken ct) =>
        (await ReadAsync(store, action, ct).ConfigureAwait(false)).FirstOrDefault(j => string.Equals(j.Name, name, StringComparison.Ordinal));

    private Task<IReadOnlyList<RecurringJobRecord>> ReadAsync(IJobStore store, string action, CancellationToken ct) =>
        CallStoreAsync(
            async () => await store.GetRecurringJobsAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from GetRecurringJobsAsync; it must return the recurring jobs."),
            action,
            ct);

    // isRejection picks out what the store's contract documents as refusing the call before it changed anything, which
    // is thrown without the entry that says the change may have been made.
    private async Task<T> CallStoreAsync<T>(Func<Task<T>> call, string action, CancellationToken ct, Func<Exception, bool>? isRejection = null)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception exception) when ((exception is not OperationCanceledException || !ct.IsCancellationRequested) &&
            isRejection?.Invoke(exception) != true)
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
            case { Origin: RecurringJobOrigin.Configuration }:
                throw new RecurringJobRejectedException(
                    stored.Name,
                    RecurringJobRejection.DefinedInConfiguration,
                    stored.Origin,
                    $"The recurring job \"{stored.Name}\" is defined in configuration, so its definition cannot be edited at " +
                    "runtime; nothing was changed. Change it in configuration.");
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
