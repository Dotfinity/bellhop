using System.Diagnostics.CodeAnalysis;
using Bellhop.Hosting;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Scheduling;

/// <summary>
/// Keeps the stored recurring jobs defined in code or configuration in line with what the running worker nodes declare:
/// at this node's start for what it declares, when its configuration reloads for what that changes, and in each
/// scheduler pass for what every running worker node declares. A job defined in configuration is reconciled exactly as
/// one defined in code; a node's declaration counts only for a stored job of the same origin.
/// </summary>
/// <remarks>
/// <para>
/// Every write is one compare-and-set on the job as it was read, so nodes reconcile at once with no leader and never
/// store two jobs with one name. A node writes only its own declarations: a running worker node that declares a job runs
/// the pass too, so a job any running node declares is always one some node can write.
/// </para>
/// <para>
/// A running worker node is one of this node's namespace (<see cref="NodeRecord.BelongsTo"/>) whose heartbeat record
/// is live by NodeLostAfter; this node counts too, because the pass runs on it. Another namespace's nodes never decide
/// this one's recurring jobs. Only worker nodes publish heartbeats, so a node without the worker declares nothing.
/// </para>
/// </remarks>
internal sealed class RecurringReconciler(
    DeclaredRecurringJobs code, RecurringMissReports misses, IOptions<BellhopOptions> options, ILogger<RecurringReconciler> logger)
{
    /// <summary>
    /// How many writes one declared job may lose at this node's start before the start fails. Each loss means another
    /// write to the job landed, so only a store that refuses what it should keep gets near it.
    /// </summary>
    public const int MaxStartAttempts = 100;

    private const string _passDone = "Bellhop reconciled the other recurring jobs";

    // The problems of the last reload refused, so a reload that stays refused pass after pass is logged once.
    private string? _lastRefusal;

    /// <summary>
    /// Creates each declared job that is not stored, and updates each stored Active or Paused job of the declaration's
    /// origin whose hash differs from this node's declaration. Every other stored job, of any origin or state, is left
    /// as it is.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A write kept losing (see <see cref="MaxStartAttempts"/>), or the store refused a declared job, such as one whose
    /// name another application's namespace holds.
    /// </exception>
    public async Task ReconcileAtStartAsync(IJobStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (code.Declared.Count == 0)
        {
            return;
        }

        var stored = ByName(await ReadAsync(store, ct).ConfigureAwait(false));
        foreach (var job in code.Declared.Values.OrderBy(j => j.Name, StringComparer.Ordinal))
        {
            await ApplyAtStartAsync(store, job, stored.GetValueOrDefault(job.Name), refused: null, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One scheduler pass: first applies a reload of this node's configuration, then orphans or removes each stored job
    /// defined in code or configuration that no running worker node declares with its origin, restores each orphaned one
    /// this node declares, moves each one whose definition no running declaring node runs to this node's declaration,
    /// and creates each one this node declares that is not stored. A write that loses is left to the next pass, which
    /// reads again.
    /// </summary>
    /// <exception cref="RecurringJobsLeftException">
    /// A schedule could not be evaluated, or the store refused to add a declared job, such as one whose name another
    /// application's namespace holds: that job was left as it is, and every other job was reconciled first.
    /// </exception>
    public async Task ReconcilePassAsync(IJobStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        var refused = new List<(string Name, Exception Failure)>();
        await ApplyConfigurationChangeAsync(store, refused, ct).ConfigureAwait(false);
        var stored = await ReadAsync(store, ct).ConfigureAwait(false);
        if (code.Declared.Count == 0 && stored.All(j => j.Origin == RecurringJobOrigin.Runtime))
        {
            ThrowIfAnyLeft(_passDone, [], refused);
            return;
        }

        var nodes = await store.GetNodesAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from GetNodesAsync; it must return the node records.");
        var now = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
        var declared = Declarations(nodes, now);
        var unevaluable = new List<Exception>();

        foreach (var job in stored.Where(j => j.Origin != RecurringJobOrigin.Runtime))
        {
            await ReconcileStoredAsync(store, job, declared, now, unevaluable, ct).ConfigureAwait(false);
        }

        var storedNames = stored.Select(j => j.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var job in code.Declared.Values.Where(j => !storedNames.Contains(j.Name)).OrderBy(j => j.Name, StringComparer.Ordinal))
        {
            if (TryEvaluate(job.Name, () => job.Create(now), unevaluable, out var created))
            {
                await AddAsync(store, created, refused, ct).ConfigureAwait(false);
            }
        }

        ThrowIfAnyLeft(_passDone, unevaluable, refused);
    }

    /// <summary>
    /// Applies a reload of this node's configuration that changed its recurring jobs, if there is one not applied yet,
    /// as a start would: when every entry is valid and none has the name of a stored job defined at runtime, the
    /// configured jobs are declared anew, and each one added or changed is created or updated. Otherwise nothing
    /// changes; the reload stays pending and is tried again at the next call, and its refusal is logged only when its
    /// problems differ from the last refusal's. A job no longer configured is left to the pass, which orphans or removes
    /// it once no running worker node declares it. The heartbeat duty calls it before each heartbeat, so the node
    /// publishes what it applied before another node can judge the stored jobs by its record; the pass calls it too.
    /// </summary>
    /// <remarks>
    /// A reload that a failing store interrupts stays pending, so the next call applies it. A job the store refuses to
    /// add, such as one whose name another application's namespace holds, does not hold up the others: the reload is
    /// applied, the call throws once the rest are stored, and each pass tries to add the job again.
    /// </remarks>
    /// <exception cref="RecurringJobsLeftException">The store refused to add a configured job; every other one was applied first.</exception>
    public async Task ApplyConfigurationChangeAsync(IJobStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        var refused = new List<(string Name, Exception Failure)>();
        await ApplyConfigurationChangeAsync(store, refused, ct).ConfigureAwait(false);
        ThrowIfAnyLeft("Bellhop applied the rest of the reloaded configuration", [], refused);
    }

    /// <summary>
    /// Throws when a pass left jobs behind: those whose schedule could not be evaluated, and those the store refused to
    /// add, each of which its inner exception names.
    /// </summary>
    private static void ThrowIfAnyLeft(string done, List<Exception> unevaluable, List<(string Name, Exception Failure)> refused)
    {
        if (unevaluable.Count == 0 && refused.Count == 0)
        {
            return;
        }

        var reasons = new List<string>(2);
        if (unevaluable.Count > 0)
        {
            reasons.Add($"could not evaluate the schedule of {unevaluable.Count} of them on this node, so it left those as they are");
        }

        if (refused.Count > 0)
        {
            reasons.Add(
                $"the store refused to add {refused.Count} that this node declares " +
                $"({string.Join(", ", refused.Select(r => ConfigurationText.Quote(r.Name)))}), so they are not stored");
        }

        throw new RecurringJobsLeftException($"{done}, but {string.Join(", and ", reasons)}.", [.. unevaluable, .. refused.Select(r => r.Failure)]);
    }

    private async Task ApplyConfigurationChangeAsync(IJobStore store, List<(string Name, Exception Failure)> refused, CancellationToken ct)
    {
        if (code.TakeConfigurationChange() is not { } change)
        {
            // No reload is pending, also when a refused one settled because the configuration went back to what applies;
            // the same problem in a later reload is then reported again.
            _lastRefusal = null;
            return;
        }

        IReadOnlyDictionary<string, RecurringJobRecord> stored = new Dictionary<string, RecurringJobRecord>(StringComparer.Ordinal);
        var problems = change.Problems;
        if (change.Configured is { } configured)
        {
            stored = ByName(await ReadAsync(store, ct).ConfigureAwait(false));
            problems = [.. configured.Keys
                .Where(name => stored.GetValueOrDefault(name) is { Origin: RecurringJobOrigin.Runtime })
                .Order(StringComparer.Ordinal)
                .Select(name =>
                    $"The recurring job {ConfigurationText.Quote(name)} in configuration has the name of a recurring job " +
                    "already defined at runtime. Rename the entry, or remove the runtime-defined job with IRecurringJobManager.RemoveAsync.")];
        }

        if (change.Configured is not { } applied || problems.Count > 0)
        {
            var refusal = string.Join(" ", problems);
            if (!string.Equals(refusal, _lastRefusal, StringComparison.Ordinal))
            {
                _lastRefusal = refusal;
                BellhopLog.RecurringConfigurationRefused(logger, refusal);
            }

            return;
        }

        _lastRefusal = null;
        code.Apply(change);
        var previous = change.Previous;
        var changed = applied.Values
            .Where(job => !previous.TryGetValue(job.Name, out var before) ||
                !string.Equals(before.DefinitionHash, job.DefinitionHash, StringComparison.Ordinal))
            .OrderBy(job => job.Name, StringComparer.Ordinal)
            .ToList();
        if (logger.IsEnabled(LogLevel.Information))
        {
            var added = Names(changed.Where(job => !previous.ContainsKey(job.Name)).Select(job => job.Name));
            var updated = Names(changed.Where(job => previous.ContainsKey(job.Name)).Select(job => job.Name));
            var removed = Names(previous.Keys.Where(name => !applied.ContainsKey(name)).Order(StringComparer.Ordinal));
            BellhopLog.RecurringConfigurationApplied(logger, added, updated, removed);
        }

        foreach (var job in changed)
        {
            await ApplyAtStartAsync(store, job, stored.GetValueOrDefault(job.Name), refused, ct).ConfigureAwait(false);
        }
    }

    private static string Names(IEnumerable<string> names)
    {
        var quoted = string.Join(", ", names.Select(ConfigurationText.Quote));
        return quoted.Length == 0 ? "none" : quoted;
    }

    /// <summary>
    /// Stores the declared job as a start would. With <paramref name="refused"/>, a job the store refuses to add is
    /// collected there rather than thrown, so it cannot hold up the jobs after it.
    /// </summary>
    private async Task ApplyAtStartAsync(
        IJobStore store,
        DeclaredRecurringJob job,
        RecurringJobRecord? current,
        List<(string Name, Exception Failure)>? refused,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (current is null)
            {
                var now = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
                if (await AddAsync(store, job.Create(now), refused, ct).ConfigureAwait(false))
                {
                    return;
                }
            }
            else
            {
                if (current.Origin != job.Origin)
                {
                    BellhopLog.RecurringDeclarationNotApplied(logger, job.Name, job.Origin, current.Origin);
                    return;
                }

                // An orphaned job is the scheduler's to restore.
                if (current.State == RecurringJobState.Orphaned ||
                    string.Equals(current.DefinitionHash, job.DefinitionHash, StringComparison.Ordinal))
                {
                    return;
                }

                var now = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
                var updated = job.ApplyTo(current, now);
                var scheduleChanged = !updated.HasSameScheduleAs(current);
                if (await WriteAsync(store, current, updated, now, scheduleChanged ? RecurringMissDropReason.ScheduleChange : null, "update from this node's declaration", ct)
                    .ConfigureAwait(false))
                {
                    BellhopLog.RecurringJobUpdated(logger, job.Name, updated.Schedule, updated.State, scheduleChanged, updated.NextRunAt);
                    return;
                }
            }

            if (attempt == MaxStartAttempts)
            {
                throw new InvalidOperationException(
                    $"Bellhop could not store the recurring job \"{job.Name}\" as this node declares it: {MaxStartAttempts} writes " +
                    $"in a row lost to other writes. Check that the store {store.GetType().FullName} keeps the recurring jobs it accepts.");
            }

            current = (await ReadAsync(store, ct).ConfigureAwait(false))
                .FirstOrDefault(j => string.Equals(j.Name, job.Name, StringComparison.Ordinal));
        }
    }

    private async Task ReconcileStoredAsync(
        IJobStore store,
        RecurringJobRecord stored,
        Dictionary<(RecurringJobOrigin Origin, string Name), HashSet<string>> declared,
        DateTimeOffset now,
        List<Exception> unevaluable,
        CancellationToken ct)
    {
        if (!declared.TryGetValue((stored.Origin, stored.Name), out var hashes))
        {
            await LeaveAsync(store, stored, now, ct).ConfigureAwait(false);
            return;
        }

        // A job other nodes declare but this one does not is left to them: a node writes only its own declarations.
        if (!code.TryGet(stored.Name, out var job) || job.Origin != stored.Origin)
        {
            return;
        }

        if (stored.State == RecurringJobState.Orphaned)
        {
            await RestoreAsync(store, stored, job, now, unevaluable, ct).ConfigureAwait(false);
        }
        else if (stored.DefinitionHash is null || !hashes.Contains(stored.DefinitionHash))
        {
            await ReapplyAsync(store, stored, job, now, unevaluable, ct).ConfigureAwait(false);
        }
    }

    private async Task LeaveAsync(IJobStore store, RecurringJobRecord stored, DateTimeOffset now, CancellationToken ct)
    {
        if (stored.State == RecurringJobState.Orphaned)
        {
            return;
        }

        if (stored.OrphanPolicy == OrphanPolicy.Delete)
        {
            if (await WriteAsync(store, stored, null, now, RecurringMissDropReason.Removed, "removal", ct).ConfigureAwait(false))
            {
                BellhopLog.RecurringJobRemoved(logger, stored.Name);
            }

            return;
        }

        var orphaned = stored with { State = RecurringJobState.Orphaned, StateBeforeOrphan = stored.State };
        if (await WriteAsync(store, stored, orphaned, now, RecurringMissDropReason.Orphaned, "orphaning", ct).ConfigureAwait(false))
        {
            BellhopLog.RecurringJobOrphaned(logger, stored.Name, stored.State);
        }
    }

    private async Task RestoreAsync(
        IJobStore store, RecurringJobRecord stored, DeclaredRecurringJob job, DateTimeOffset now, List<Exception> unevaluable, CancellationToken ct)
    {
        var state = stored.StateBeforeOrphan ?? RecurringJobState.Active;
        var definitionChanged = !string.Equals(stored.DefinitionHash, job.DefinitionHash, StringComparison.Ordinal);
        // When the code is unchanged, the stored definition stays, with any edit an operator made under AllowRuntimeOverride.
        Func<RecurringJobRecord> restore = definitionChanged
            ? () => job.Definition with { Origin = stored.Origin, State = state, NextRunAt = job.NextAfter(now) }
            : () => stored with { State = state, StateBeforeOrphan = null, NextRunAt = NextAfterStored(stored, now) };
        if (!TryEvaluate(stored.Name, restore, unevaluable, out var restored))
        {
            return;
        }

        if (await WriteAsync(store, stored, restored, now, droppedBy: null, "restore", ct).ConfigureAwait(false))
        {
            BellhopLog.RecurringJobRestored(logger, stored.Name, state, definitionChanged, restored.NextRunAt);
        }
    }

    private async Task ReapplyAsync(
        IJobStore store, RecurringJobRecord stored, DeclaredRecurringJob job, DateTimeOffset now, List<Exception> unevaluable, CancellationToken ct)
    {
        if (!TryEvaluate(stored.Name, () => job.ApplyTo(stored, now), unevaluable, out var updated))
        {
            return;
        }

        var scheduleChanged = !updated.HasSameScheduleAs(stored);
        var droppedBy = scheduleChanged ? RecurringMissDropReason.ScheduleChange : (RecurringMissDropReason?)null;
        if (await WriteAsync(store, stored, updated, now, droppedBy, "update to a running release's declaration", ct).ConfigureAwait(false))
        {
            BellhopLog.RecurringJobReapplied(logger, stored.Name, updated.Schedule, updated.State, scheduleChanged, updated.NextRunAt);
        }
    }

    /// <summary>
    /// Adds the job; false when a job with its name was stored first. With <paramref name="refused"/>, a refusal of the
    /// store, such as a name another application's namespace holds, is collected there and settles the add (true)
    /// instead of being thrown.
    /// </summary>
    private async Task<bool> AddAsync(
        IJobStore store, RecurringJobRecord created, List<(string Name, Exception Failure)>? refused, CancellationToken ct)
    {
        bool added;
        try
        {
            added = await store.WriteRecurringJobAsync(RecurringJobWrite.Add(created), misses.Node, ct).ConfigureAwait(false) is not null;
        }
        catch (InvalidOperationException exception) when (refused is not null)
        {
            refused.Add((created.Name, exception));
            return true;
        }

        if (added)
        {
            BellhopLog.RecurringJobCreated(logger, created.Name, created.Schedule, created.NextRunAt);
            return true;
        }

        BellhopLog.RecurringWriteLost(logger, created.Name, "creation");
        return false;
    }

    /// <summary>
    /// The job <paramref name="evaluate"/> builds with a schedule's next occurrence; false, with the failure added to
    /// <paramref name="unevaluable"/>, when the schedule throws, so one job's schedule cannot hold up the rest of a pass.
    /// </summary>
    private static bool TryEvaluate(
        string name, Func<RecurringJobRecord> evaluate, List<Exception> unevaluable, [NotNullWhen(true)] out RecurringJobRecord? record)
    {
        try
        {
            record = evaluate();
            return true;
        }
        catch (Exception exception)
        {
            unevaluable.Add(new InvalidOperationException(
                $"The schedule of the recurring job \"{name}\" cannot be evaluated on this node, so Bellhop left the job as it is: {exception.Message}",
                exception));
            record = null;
            return false;
        }
    }

    /// <summary>
    /// Writes <paramref name="replacement"/> over <paramref name="read"/>. A write that moves the job's next run, or stops
    /// it, names what it is in <paramref name="droppedBy"/>: the instants it passes over are then recorded as missed in
    /// the same write, which lands only while that judgement holds. False when the write lost.
    /// </summary>
    private async Task<bool> WriteAsync(
        IJobStore store,
        RecurringJobRecord read,
        RecurringJobRecord? replacement,
        DateTimeOffset now,
        RecurringMissDropReason? droppedBy,
        string write,
        CancellationToken ct)
    {
        RecurringMissReports.PassOver passOver = default;
        if (droppedBy is { } reason)
        {
            // The pass's time can be well before this write on a slow store; the instants are judged from now.
            var at = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
            passOver = RecurringMissReports.PassedOver(read, at > now ? at : now, reason, () => code.ScheduleOf(read));
        }

        var request = new RecurringJobWrite(read, replacement, passOver.LandsBefore, passOver.Missed);
        if (await store.WriteRecurringJobAsync(request, misses.Node, ct).ConfigureAwait(false) is not { } result)
        {
            BellhopLog.RecurringWriteLost(logger, read.Name, write);
            return false;
        }

        await misses.PassedOverAsync(read.Name, passOver, write, result.Miss, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The next occurrence of the stored schedule, which an operator may have edited.</summary>
    private DateTimeOffset? NextAfterStored(RecurringJobRecord stored, DateTimeOffset now)
    {
        var (schedule, zone) = code.ScheduleOf(stored);
        return Schedule.NextOccurrence(schedule, now, zone);
    }

    /// <summary>
    /// The names every running worker node declares, by the origin that declares them, each with the hashes of the
    /// definitions declaring it. A hash tells its origin (<see cref="DeclaredRecurringJob.OriginOf"/>).
    /// </summary>
    private Dictionary<(RecurringJobOrigin Origin, string Name), HashSet<string>> Declarations(IReadOnlyList<NodeRecord> nodes, DateTimeOffset now)
    {
        var declared = new Dictionary<(RecurringJobOrigin Origin, string Name), HashSet<string>>();
        var (nodeLostAfter, namespaceName) = (options.Value.NodeLostAfter, options.Value.Namespace);
        var declarations = nodes
            .Where(node => node.BelongsTo(namespaceName) && node.IsAliveAt(now, nodeLostAfter))
            .SelectMany(node => node.RecurringJobs)
            .Concat(code.Declared.Select(d => KeyValuePair.Create(d.Key, d.Value.DefinitionHash)));
        foreach (var (name, hash) in declarations)
        {
            var key = (DeclaredRecurringJob.OriginOf(hash), name);
            if (!declared.TryGetValue(key, out var hashes))
            {
                hashes = new HashSet<string>(StringComparer.Ordinal);
                declared.Add(key, hashes);
            }

            hashes.Add(hash);
        }

        return declared;
    }

    private static async Task<IReadOnlyList<RecurringJobRecord>> ReadAsync(IJobStore store, CancellationToken ct) =>
        await store.GetRecurringJobsAsync(null, null, ct).ConfigureAwait(false)
        ?? throw new InvalidOperationException(
            $"The store {store.GetType().FullName} returned no list from GetRecurringJobsAsync; it must return the recurring jobs.");

    private static Dictionary<string, RecurringJobRecord> ByName(IReadOnlyList<RecurringJobRecord> jobs) =>
        jobs.ToDictionary(j => j.Name, StringComparer.Ordinal);
}
