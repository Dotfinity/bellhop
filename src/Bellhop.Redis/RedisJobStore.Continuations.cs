using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Redis;

// Continuations and chains: jobs that wait in Awaiting for the job before them, created by the create script.
internal sealed partial class RedisJobStore
{
    /// <inheritdoc/>
    /// <remarks>
    /// The create script reads the parent's state and decides the continuation's in the step that stores it; an
    /// awaiting one joins the parent's set of awaiting continuations, which every script that finishes or removes the
    /// parent resolves. An id of another namespace, or of no form this store gives, is an unknown parent.
    /// </remarks>
    public async Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        JobTransition.RequireNode(node, nameof(node));
        ContinuationRules.RequireJobCondition(condition, nameof(condition));
        if (job.ParentId is not { } parentId)
        {
            throw new ArgumentException("A continuation needs the parent id of the job it continues.", nameof(job));
        }

        ContinuationRules.RequireNoTime(job, nameof(job));
        ct.ThrowIfCancellationRequested();
        if (!_ids.TrySequence(parentId.Value, out _))
        {
            return null;
        }

        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);

        // A continuation has no time to reschedule, so a held key returns its holder whatever the policy.
        var planned = new PlannedJob(job, ContinuationCode, null, 'i') { Condition = condition, Continues = parentId.Value };
        var reply = await CreateAsync(database, now, [planned], null, node, ct).ConfigureAwait(false);
        return reply.IsNoParent ? null : Creation(reply.Outcomes[0], withState: true);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One create script call stores the whole chain: each step after the first continues the job the step before it
    /// stands for, the step itself or the active job that holds its key, as the store read it; when that changed before
    /// the script ran, the store reads again.
    /// </remarks>
    public async Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(steps);
        JobTransition.RequireNode(node, nameof(node));
        if (steps.Count == 0)
        {
            throw new ArgumentException("A chain has at least one step.", nameof(steps));
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i] ?? throw new ArgumentNullException(nameof(steps), $"Step {i} of the chain is null.");
            ContinuationRules.RequireNoTime(step, nameof(steps));
            if (i > 0 && step.ParentId is not null)
            {
                throw new ArgumentException(
                    $"Step {i} of the chain has a parent id; every step after the first continues the step before it.", nameof(steps));
            }
        }

        ct.ThrowIfCancellationRequested();
        var database = await _connection.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);

        // A chain step has no time to reschedule, so only DuplicatePolicy.Error differs from ignoring the held key.
        var planned = steps
            .Select((step, i) => new PlannedJob(
                step, i == 0 ? Code(JobState.Enqueued) : Code(JobState.Awaiting), null, step.DuplicatePolicy == DuplicatePolicy.Error ? 'e' : 'i')
            {
                Condition = i == 0 ? null : ContinuationCondition.OnSuccess,
                ContinuesStep = i,
            })
            .ToList();
        var reply = await CreateAsync(database, now, planned, null, node, ct).ConfigureAwait(false);
        if (reply.RefusedAt is { } refused)
        {
            return
            [
                .. reply.Outcomes.Select((o, i) => o[0] == 'c'
                    ? new JobCreation(new JobId(o[2..]), JobCreationOutcome.Created, i == 0 ? JobState.Enqueued : JobState.Awaiting)
                    : Creation(o, withState: false)),
                new JobCreation(new JobId(reply.Holder!), JobCreationOutcome.Duplicate),
            ];
        }

        return [.. reply.Outcomes.Select(o => Creation(o, withState: true))];
    }

    // The create script's record code of a continuation, whose state its parent's decides.
    private const char ContinuationCode = 'p';
}
