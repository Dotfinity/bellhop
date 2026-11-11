using System.Diagnostics.CodeAnalysis;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Scheduling;

/// <summary>
/// Keeps the stored code-defined recurring jobs in line with the code of the running worker nodes: at this node's start
/// for what it declares, and in each scheduler pass for what every running worker node declares.
/// </summary>
/// <remarks>
/// <para>
/// Every write is one compare-and-set on the job as it was read, so nodes reconcile at once with no leader and never
/// store two jobs with one name. A node writes only its own code: a running worker node that declares a job runs the
/// pass too, so a job any running node declares is always one some node can write.
/// </para>
/// <para>
/// A running worker node is one whose heartbeat record is live by NodeLostAfter; this node counts too, because the pass
/// runs on it. Only worker nodes publish heartbeats, so a node without the worker declares nothing.
/// </para>
/// </remarks>
internal sealed class RecurringReconciler(CodeRecurringJobs code, IOptions<BellhopOptions> options, ILogger<RecurringReconciler> logger)
{
    /// <summary>
    /// How many writes one declared job may lose at this node's start before the start fails. Each loss means another
    /// write to the job landed, so only a store that refuses what it should keep gets near it.
    /// </summary>
    public const int MaxStartAttempts = 100;

    /// <summary>
    /// Creates each declared job that is not stored, and updates each stored code-defined Active or Paused job whose
    /// hash differs from this node's code. Every other stored job, of any origin or state, is left as it is.
    /// </summary>
    /// <exception cref="InvalidOperationException">A write kept losing; see <see cref="MaxStartAttempts"/>.</exception>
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
            await ApplyAtStartAsync(store, job, stored.GetValueOrDefault(job.Name), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One scheduler pass: orphans or removes each stored code-defined job no running worker node declares, restores
    /// each orphaned one this node declares, moves each one whose definition no running declaring node runs to this
    /// node's code, and creates each one this node declares that is not stored. A write that loses is left to the next
    /// pass, which reads again.
    /// </summary>
    /// <exception cref="AggregateException">
    /// A schedule could not be evaluated: its job was left as it is, and every other job was reconciled first.
    /// </exception>
    public async Task ReconcilePassAsync(IJobStore store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        var stored = await ReadAsync(store, ct).ConfigureAwait(false);
        if (code.Declared.Count == 0 && !stored.Any(j => j.Origin == RecurringJobOrigin.Code))
        {
            return;
        }

        var nodes = await store.GetNodesAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from GetNodesAsync; it must return the node records.");
        var now = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
        var declared = Declarations(nodes, now);
        var unevaluable = new List<Exception>();

        foreach (var job in stored.Where(j => j.Origin == RecurringJobOrigin.Code))
        {
            await ReconcileStoredAsync(store, job, declared, now, unevaluable, ct).ConfigureAwait(false);
        }

        var storedNames = stored.Select(j => j.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var job in code.Declared.Values.Where(j => !storedNames.Contains(j.Name)).OrderBy(j => j.Name, StringComparer.Ordinal))
        {
            if (TryEvaluate(job.Name, () => job.Create(now), unevaluable, out var created))
            {
                await AddAsync(store, created, ct).ConfigureAwait(false);
            }
        }

        if (unevaluable.Count > 0)
        {
            throw new AggregateException(
                $"Bellhop reconciled the other recurring jobs, but could not evaluate the schedule of {unevaluable.Count} " +
                "of them on this node, so it left those as they are.",
                unevaluable);
        }
    }

    private async Task ApplyAtStartAsync(IJobStore store, CodeRecurringJob job, RecurringJobRecord? current, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (current is null)
            {
                var now = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
                if (await AddAsync(store, job.Create(now), ct).ConfigureAwait(false))
                {
                    return;
                }
            }
            else
            {
                // Another origin is the name check's case; an orphaned job is the scheduler's to restore.
                if (current is not { Origin: RecurringJobOrigin.Code, State: RecurringJobState.Active or RecurringJobState.Paused } ||
                    string.Equals(current.DefinitionHash, job.DefinitionHash, StringComparison.Ordinal))
                {
                    return;
                }

                var now = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
                var updated = job.ApplyTo(current, now);
                var scheduleChanged = !updated.HasSameScheduleAs(current);
                if (await ReplaceAsync(store, current, updated, "update from this node's code", ct).ConfigureAwait(false))
                {
                    BellhopLog.RecurringJobUpdated(logger, job.Name, updated.Schedule, updated.State, scheduleChanged, updated.NextRunAt);
                    return;
                }
            }

            if (attempt == MaxStartAttempts)
            {
                throw new InvalidOperationException(
                    $"Bellhop could not store the recurring job \"{job.Name}\" from this node's code: {MaxStartAttempts} writes " +
                    $"in a row lost to other writes. Check that the store {store.GetType().FullName} keeps the recurring jobs it accepts.");
            }

            current = (await ReadAsync(store, ct).ConfigureAwait(false))
                .FirstOrDefault(j => string.Equals(j.Name, job.Name, StringComparison.Ordinal));
        }
    }

    private async Task ReconcileStoredAsync(
        IJobStore store,
        RecurringJobRecord stored,
        Dictionary<string, HashSet<string>> declared,
        DateTimeOffset now,
        List<Exception> unevaluable,
        CancellationToken ct)
    {
        if (!declared.TryGetValue(stored.Name, out var hashes))
        {
            await LeaveAsync(store, stored, ct).ConfigureAwait(false);
            return;
        }

        // A job other nodes declare but this one does not is left to them: a node writes only its own code.
        if (!code.TryGet(stored.Name, out var job))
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

    private async Task LeaveAsync(IJobStore store, RecurringJobRecord stored, CancellationToken ct)
    {
        if (stored.State == RecurringJobState.Orphaned)
        {
            return;
        }

        if (stored.OrphanPolicy == OrphanPolicy.Delete)
        {
            if (await ReplaceAsync(store, stored, null, "removal", ct).ConfigureAwait(false))
            {
                BellhopLog.RecurringJobRemoved(logger, stored.Name);
            }

            return;
        }

        var orphaned = stored with { State = RecurringJobState.Orphaned, StateBeforeOrphan = stored.State };
        if (await ReplaceAsync(store, stored, orphaned, "orphaning", ct).ConfigureAwait(false))
        {
            BellhopLog.RecurringJobOrphaned(logger, stored.Name, stored.State);
        }
    }

    private async Task RestoreAsync(
        IJobStore store, RecurringJobRecord stored, CodeRecurringJob job, DateTimeOffset now, List<Exception> unevaluable, CancellationToken ct)
    {
        var state = stored.StateBeforeOrphan ?? RecurringJobState.Active;
        var definitionChanged = !string.Equals(stored.DefinitionHash, job.DefinitionHash, StringComparison.Ordinal);
        RecurringJobRecord? restored;
        if (definitionChanged)
        {
            if (!TryEvaluate(stored.Name, () => job.Definition with { Origin = stored.Origin, State = state, NextRunAt = job.NextAfter(now) }, unevaluable, out restored))
            {
                return;
            }
        }
        else if (TryNextAfterStored(stored, job, now, out var nextRunAt))
        {
            // The code is unchanged, so the stored definition stays, with any edit an operator made under AllowRuntimeOverride.
            restored = stored with { State = state, StateBeforeOrphan = null, NextRunAt = nextRunAt };
        }
        else
        {
            return;
        }

        if (await ReplaceAsync(store, stored, restored, "restore", ct).ConfigureAwait(false))
        {
            BellhopLog.RecurringJobRestored(logger, stored.Name, state, definitionChanged, restored.NextRunAt);
        }
    }

    private async Task ReapplyAsync(
        IJobStore store, RecurringJobRecord stored, CodeRecurringJob job, DateTimeOffset now, List<Exception> unevaluable, CancellationToken ct)
    {
        if (!TryEvaluate(stored.Name, () => job.ApplyTo(stored, now), unevaluable, out var updated))
        {
            return;
        }

        var scheduleChanged = !updated.HasSameScheduleAs(stored);
        if (await ReplaceAsync(store, stored, updated, "update to a running release's code", ct).ConfigureAwait(false))
        {
            BellhopLog.RecurringJobReapplied(logger, stored.Name, updated.Schedule, updated.State, scheduleChanged, updated.NextRunAt);
        }
    }

    private async Task<bool> AddAsync(IJobStore store, RecurringJobRecord created, CancellationToken ct)
    {
        if (await store.AddRecurringJobAsync(created, ct).ConfigureAwait(false))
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

    private async Task<bool> ReplaceAsync(IJobStore store, RecurringJobRecord read, RecurringJobRecord? replacement, string write, CancellationToken ct)
    {
        if (await store.ReplaceRecurringJobAsync(read, replacement, ct).ConfigureAwait(false))
        {
            return true;
        }

        BellhopLog.RecurringWriteLost(logger, read.Name, write);
        return false;
    }

    /// <summary>
    /// The next occurrence of the stored schedule, which an operator may have edited. It is this node's own schedule
    /// instance while the stored text is the code's, because an application's schedule cannot be read from its text.
    /// </summary>
    private bool TryNextAfterStored(RecurringJobRecord stored, CodeRecurringJob job, DateTimeOffset now, out DateTimeOffset? nextRunAt)
    {
        try
        {
            nextRunAt = stored.HasSameScheduleAs(job.Definition)
                ? job.NextAfter(now)
                : Schedule.NextOccurrence(Schedule.Parse(stored.Schedule), now, ScheduleTimeZone.Resolve(stored.TimeMode, stored.TimeZone));
            return true;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or InvalidOperationException)
        {
            BellhopLog.RecurringScheduleUnreadable(logger, stored.Name, exception.Message);
            nextRunAt = null;
            return false;
        }
    }

    /// <summary>The names every running worker node declares, each with the hashes of the code definitions declaring it.</summary>
    private Dictionary<string, HashSet<string>> Declarations(IReadOnlyList<NodeRecord> nodes, DateTimeOffset now)
    {
        var declared = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var nodeLostAfter = options.Value.NodeLostAfter;
        var declarations = nodes
            .Where(node => node.IsAliveAt(now, nodeLostAfter))
            .SelectMany(node => node.RecurringJobs)
            .Concat(code.Declared.Select(d => KeyValuePair.Create(d.Key, d.Value.DefinitionHash)));
        foreach (var (name, hash) in declarations)
        {
            if (!declared.TryGetValue(name, out var hashes))
            {
                hashes = new HashSet<string>(StringComparer.Ordinal);
                declared.Add(name, hashes);
            }

            hashes.Add(hash);
        }

        return declared;
    }

    private static async Task<IReadOnlyList<RecurringJobRecord>> ReadAsync(IJobStore store, CancellationToken ct) =>
        await store.GetRecurringJobsAsync(ct).ConfigureAwait(false)
        ?? throw new InvalidOperationException(
            $"The store {store.GetType().FullName} returned no list from GetRecurringJobsAsync; it must return the recurring jobs.");

    private static Dictionary<string, RecurringJobRecord> ByName(IReadOnlyList<RecurringJobRecord> jobs) =>
        jobs.ToDictionary(j => j.Name, StringComparer.Ordinal);
}
