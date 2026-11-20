using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Tests.TestSupport.OccurrenceStore;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Random runs of occurrences mixed with every step of a job's life that worker nodes make through the store, each run
/// with one overlap policy held for the whole run, checked after every step against <c>specs/model/recurring/Recurring.tla</c>:
/// each decision is the one its policy makes for the store as it was, it changes no job but the ones it may, no two
/// occurrence jobs of a Skip or Queue job ever process at once, and no more occurrences wait than the maximum. Then the
/// races the store's single writes settle: several nodes starting one waiting occurrence, and a start racing a worker
/// that brings the earlier Unroutable job back.
/// </summary>
public sealed class OverlapProperties
{
    private const string Name = "nightly-sync";

    private static readonly (OverlapPolicy Policy, int Max)[] Policies =
    [
        (OverlapPolicy.Skip, 1),
        (OverlapPolicy.Queue, 1),
        (OverlapPolicy.Queue, 2),
        (OverlapPolicy.Queue, 3),
        (OverlapPolicy.Allow, 1),
        (OverlapPolicy.CancelPrevious, 1),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private enum Outcome
    {
        Started,
        Waited,
        SkippedForOverlap,
        SkippedAsQueueFull,
        StartedFromWaiting,
        Superseded,
        CancelledPrevious,
        CameBack,
    }

    [Fact]
    [Trait("Req", "INV-204")]
    [Trait("Req", "INV-205")]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-235")]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-240")]
    public async Task EveryDecision_IsThePolicys_ChangesOnlyWhatItMay_AndNoTwoJobsOfASkipOrQueueJobProcess_ForRandomRuns()
    {
        var outcomes = new Dictionary<Outcome, int>();
        await RandomCases.ForAllAsync(60, async random =>
        {
            var (policy, max) = Policies[random.Next(Policies.Length)];
            var run = new Run(policy, max);
            for (var step = 0; step < 150; step++)
            {
                var what = $"{policy}({max}), step {step}";
                foreach (var outcome in await run.StepAsync(random, what))
                {
                    outcomes[outcome] = outcomes.GetValueOrDefault(outcome) + 1;
                }

                await run.CheckAsync(what);
            }
        });

        foreach (var outcome in Enum.GetValues<Outcome>())
        {
            outcomes.GetValueOrDefault(outcome).Should().BeGreaterThan(10, $"the runs must often reach {outcome} for the property to say anything");
        }
    }

    [Fact]
    [Trait("Req", "REQ-224")]
    public async Task SeveralNodesStartingWaitingOccurrencesAtOnce_StartTheWaitingOneOnce_WithOneJob()
    {
        for (var round = 0; round < 200; round++)
        {
            var store = new OccurrenceStore();
            var first = await store.StartedAsync(Name, OverlapPolicy.Queue, JobState.Processing);
            var waiting = await store.CreateAsync(Name, OverlapPolicy.Queue);
            await store.MoveAsync(first, JobState.Succeeded);
            using var barrier = new Barrier(4);

            var starts = Enumerable.Range(0, 4)
                .Select(n => Task.Run(() => { barrier.SignalAndWait(Ct); return store.StartWaitingAsync($"node-{n}"); }, Ct))
                .ToList();
            var decisions = (await Task.WhenAll(starts)).SelectMany(d => d).ToList();

            decisions.Should().ContainSingle($"round {round}").Which.Occurrence.Id.Should().Be(waiting.Occurrence.Id);
            (await store.JobsAsync()).Should().HaveCount(2, $"round {round}: the waiting occurrence got exactly one job");
        }
    }

    [Theory]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "INV-204")]
    [Trait("Req", "REQ-125")]
    [InlineData(OverlapPolicy.Skip)]
    [InlineData(OverlapPolicy.Queue)]
    public async Task AStartRacingAWorkerThatRegistersTheHandler_EitherSupersedesTheOldJobOrIsDecidedAgainstIt(OverlapPolicy policy)
    {
        var seen = new HashSet<bool>();
        for (var round = 0; round < 200; round++)
        {
            var store = new OccurrenceStore();
            var old = await store.StartedAsync(Name, policy, JobState.Unroutable);
            var heartbeat = new NodeHeartbeat("late-worker", ["PlainJob"]);
            using var barrier = new Barrier(2);
            var jitter = new Random(round).Next(2000);

            var create = Task.Run(() => { barrier.SignalAndWait(Ct); Thread.SpinWait(jitter); return store.CreateAsync(Name, policy); }, Ct);
            var returns = Task.Run(() => { barrier.SignalAndWait(Ct); return store.Store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct); }, Ct);
            var (decision, returned) = (await create, await returns);

            var cameBackFirst = returned.Contains(old);
            seen.Add(cameBackFirst);
            if (cameBackFirst)
            {
                store.Memory.Job(old).State.Should().Be(JobState.Enqueued, $"round {round}");
                decision.Occurrence.State.Should().Be(
                    policy == OverlapPolicy.Skip ? RecurringOccurrenceState.Skipped : RecurringOccurrenceState.Waiting,
                    $"round {round}: the old job was unfinished again when the occurrence was decided");
            }
            else
            {
                decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, $"round {round}");
                store.Memory.History(old)[^1].Reason.Should().Be(JobTransitionReason.Superseded, $"round {round}");
            }

            var claim = new JobClaim("late-worker", [Name], ["PlainJob"], Lease);
            (await store.Store.ClaimJobAsync(claim, Ct)).Should().NotBeNull($"round {round}");
            (await store.Store.ClaimJobAsync(claim, Ct)).Should().BeNull($"round {round}: only one of the recurring job's jobs can run");
        }

        seen.Should().NotBeEmpty();
    }

    /// <summary>What a test can see of a stored job, compared by value.</summary>
    private readonly record struct Shape(JobState State, bool CancellationRequested, int Transitions);

    /// <summary>
    /// One run over its own store: occurrences of one recurring job with one policy, and the life of their jobs as three
    /// worker nodes would make it, through the store's own calls.
    /// </summary>
    private sealed class Run(OverlapPolicy policy, int max)
    {
        private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
        private static readonly string[] Nodes = ["node-a", "node-b", "node-c"];
        private static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

        private readonly OccurrenceStore _store = new();
        private readonly Dictionary<JobId, string> _tokens = [];

        private IJobStore Store => _store.Store;

        /// <summary>Makes one random step and checks the decisions it made; returns what happened.</summary>
        public async Task<IReadOnlyList<Outcome>> StepAsync(Random random, string what)
        {
            var jobs = await _store.JobsAsync();
            JobInfo? Pick(Func<JobInfo, bool> which)
            {
                var candidates = jobs.Where(which).ToList();
                return candidates.Count == 0 ? null : random.Pick(candidates);
            }

            var node = random.Pick(Nodes);
            switch (random.Next(18))
            {
                case 0 or 1 or 2:
                    return await CreateAsync(node, what);
                case 3 or 4:
                    if (await Store.ClaimJobAsync(new JobClaim(node, [Name], ["PlainJob"], Lease), Ct) is { } claimed)
                    {
                        _tokens[claimed.Job.Id] = claimed.LeaseToken;
                    }

                    break;
                case 5 when Pick(j => j.State == JobState.Processing) is { } running:
                    await Store.MarkJobSucceededAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, null, Ct);
                    break;
                case 6 when Pick(j => j.State == JobState.Processing) is { } running:
                    await Store.MarkJobFailedAsync(
                        running.Id, _tokens[running.Id], running.LeaseOwner!, Failure, TimeSpan.FromMinutes(random.Next(1, 5)), JobTransitionReason.Failed, null, Ct);
                    break;
                case 7 when Pick(j => j.State == JobState.Processing) is { } running:
                    await Store.MarkJobFailedAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct);
                    break;
                case 8 when Pick(j => j.State == JobState.Processing) is { } running:
                    // A timeout that abandons the handler: the job leaves Processing while the handler may still run.
                    await Store.RecordDetachmentAsync(running.Id, _tokens[running.Id], AttemptDetachment.Abandoned, Ct);
                    var retry = random.Chance() ? TimeSpan.FromMinutes(1) : (TimeSpan?)null;
                    await Store.MarkJobFailedAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, Failure, retry, JobTransitionReason.Timeout, null, Ct);
                    break;
                case 9:
                    _store.Clock.Now += Lease + TimeSpan.FromSeconds(1);
                    await Store.RecoverExpiredLeasesAsync(100, node, Ct);
                    break;
                case 10 when Pick(j => j.State is JobState.Enqueued or JobState.Processing or JobState.Failed or JobState.Unroutable) is { } cancelled:
                    await Store.CancelJobAsync(cancelled.Id, "operator", Ct);
                    break;
                case 11 when Pick(j => j is { State: JobState.Processing, CancellationRequested: true }) is { } running:
                    await Store.MarkJobCancelledAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, null, null, Ct);
                    break;
                case 12:
                    _store.Clock.Now += TimeSpan.FromMinutes(2);
                    await Store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 100, node, Ct);
                    break;
                case 13:
                    var heartbeat = new NodeHeartbeat(node, ["PlainJob"]);
                    await Store.RecordHeartbeatAsync(heartbeat, Ct);
                    if ((await Store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct)).Count > 0)
                    {
                        return [Outcome.CameBack];
                    }

                    break;
                case 14:
                    _store.Clock.Now += TimeSpan.FromMinutes(random.Next(1, 6));
                    await Store.PromoteDueJobsAsync(100, node, Ct);
                    break;
                case 15 or 16:
                    return await StartWaitingAsync(node, what);
                case 17 when Pick(j => j.State == JobState.Processing) is { } running:
                    await Store.ReleaseJobAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, Ct);
                    break;
            }

            return [];
        }

        /// <summary>The invariants that hold between any two steps.</summary>
        public async Task CheckAsync(string what)
        {
            var occurrences = await _store.OccurrencesAsync(Name);
            var processing = occurrences.Count(o => o.JobId is { } id && _store.Memory.Job(id).State == JobState.Processing);
            if (policy is OverlapPolicy.Skip or OverlapPolicy.Queue)
            {
                processing.Should().BeLessThanOrEqualTo(1, $"{what}: two occurrence jobs of a {policy} job never process at once");
            }

            occurrences.Count(o => o.State == RecurringOccurrenceState.Waiting)
                .Should().BeLessThanOrEqualTo(policy == OverlapPolicy.Queue ? max : 0, $"{what}: no more occurrences wait than the maximum");
        }

        private async Task<IReadOnlyList<Outcome>> CreateAsync(string node, string what)
        {
            var before = await SnapshotAsync();
            var earlier = await _store.OccurrencesAsync(Name);
            var inTheWay = earlier.Any(o => o.State == RecurringOccurrenceState.Waiting || (o.JobId is { } id && IsUnfinished(before[id].State)));
            var waiting = earlier.Count(o => o.State == RecurringOccurrenceState.Waiting);

            var decision = await Store.CreateOccurrenceAsync(Occurrence(Name, policy, max), node, Ct);

            var expected = !inTheWay || policy is OverlapPolicy.Allow or OverlapPolicy.CancelPrevious
                ? (RecurringOccurrenceState.Started, (RecurringOccurrenceSkipReason?)null)
                : policy == OverlapPolicy.Queue && waiting < max
                    ? (RecurringOccurrenceState.Waiting, null)
                    : (RecurringOccurrenceState.Skipped, policy == OverlapPolicy.Queue ? RecurringOccurrenceSkipReason.QueueFull : RecurringOccurrenceSkipReason.Overlap);
            (decision.Occurrence.State, decision.Occurrence.SkipReason).Should().Be(expected, $"{what}: in the way {inTheWay}, {waiting} waiting");
            var outcomes = await CheckChangesAsync(before, decision, what);
            outcomes.Add(decision.Occurrence switch
            {
                { State: RecurringOccurrenceState.Started } => Outcome.Started,
                { State: RecurringOccurrenceState.Waiting } => Outcome.Waited,
                { SkipReason: RecurringOccurrenceSkipReason.QueueFull } => Outcome.SkippedAsQueueFull,
                _ => Outcome.SkippedForOverlap,
            });
            return outcomes;
        }

        private async Task<IReadOnlyList<Outcome>> StartWaitingAsync(string node, string what)
        {
            var before = await SnapshotAsync();
            var earlier = await _store.OccurrencesAsync(Name);
            var first = earlier.FirstOrDefault(o => o.State == RecurringOccurrenceState.Waiting);
            var due = first is not null && !earlier.TakeWhile(o => o != first).Any(o => o.JobId is { } id && IsUnfinished(before[id].State));

            var decisions = await Store.StartWaitingOccurrencesAsync(100, node, Ct);

            decisions.Select(d => d.Occurrence.Id).Should().Equal(due ? [first!.Id] : [], $"{what}: only the earliest waiting occurrence starts, once nothing before it is unfinished");
            if (decisions.Count == 0)
            {
                (await SnapshotAsync()).Should().BeEquivalentTo(before, $"{what}: a pass that starts nothing changes nothing");
                return [];
            }

            decisions[0].Occurrence.State.Should().Be(RecurringOccurrenceState.Started, what);
            var outcomes = await CheckChangesAsync(before, decisions[0], what);
            outcomes.Add(Outcome.StartedFromWaiting);
            return outcomes;
        }

        /// <summary>
        /// Checks that the write changed only the job it enqueued, the Unroutable jobs it superseded and, under
        /// CancelPrevious, the unfinished jobs it cancelled, and that it failed none.
        /// </summary>
        private async Task<List<Outcome>> CheckChangesAsync(Dictionary<JobId, Shape> before, OccurrenceDecision decision, string what)
        {
            var after = await SnapshotAsync();
            var created = after.Keys.Except(before.Keys).ToList();
            created.Should().Equal(decision.Job is { } job ? [job.Id] : [], $"{what}: only a start enqueues a job, and only its own");
            if (decision.Job is { } started)
            {
                (after[started.Id].State, decision.Occurrence.JobId).Should().Be((JobState.Enqueued, (JobId?)started.Id), what);
            }

            var changed = before.Keys.Where(id => after[id] != before[id]).ToList();
            changed.Should().BeSubsetOf(decision.Cancellations.Where(c => c.Changed).Select(c => c.Job.Id), $"{what}: a decision changes no other job");
            var outcomes = new List<Outcome>();
            foreach (var cancellation in decision.Cancellations)
            {
                var id = cancellation.Job.Id;
                after[id].State.Should().NotBe(JobState.Failed, $"{what}: no decision fails a job");
                if (cancellation.PreviousState == JobState.Unroutable)
                {
                    decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, $"{what}: only a start supersedes");
                    _store.Memory.History(id)[^1].Reason.Should().Be(JobTransitionReason.Superseded, what);
                    outcomes.Add(Outcome.Superseded);
                }
                else
                {
                    policy.Should().Be(OverlapPolicy.CancelPrevious, $"{what}: only CancelPrevious cancels an unfinished job");
                    IsUnfinished(cancellation.PreviousState).Should().BeTrue(what);
                    (after[id].State == JobState.Cancelled || after[id] is { State: JobState.Processing, CancellationRequested: true })
                        .Should().BeTrue($"{what}: job {id} is cancelled, or asked to stop");
                    outcomes.Add(Outcome.CancelledPrevious);
                }
            }

            return outcomes;
        }

        private async Task<Dictionary<JobId, Shape>> SnapshotAsync() =>
            (await _store.JobsAsync()).ToDictionary(j => j.Id, j => new Shape(j.State, j.CancellationRequested, _store.Memory.History(j.Id).Count));

        private static bool IsUnfinished(JobState state) =>
            state is not (JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled or JobState.Unroutable);
    }
}
