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
/// occurrence jobs of a Skip or Queue job ever process at once, and no more occurrences wait than the maximum. The runs
/// also pause, resume, orphan, restore, remove and add the recurring job: a write that stops it skips exactly the
/// occurrences still waiting and changes no job, and the last outcome is always one recorded by the latest step that
/// recorded any. The runs also trigger the job on schedule, under a misfire policy held for the run, at random lateness,
/// and switch the maintenance pause: a trigger creates occurrences only for an active job with maintenance off, never a
/// second one for an instant, decides each by the overlap policy in order, and records exactly the instants it reached
/// late. Then the races the store's single writes settle: several nodes starting one waiting occurrence, and a start
/// racing a worker that brings the earlier Unroutable job back.
/// </summary>
public sealed class OverlapProperties
{
    private const string _name = "nightly-sync";

    private static readonly (OverlapPolicy Policy, int Max)[] _policies =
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
        SkippedWhenStopped,
        SkippedAsRemoved,
        EndedSucceeded,
        EndedDeadLettered,
        EndedCancelled,
        TriggeredOnSchedule,
        RecordedAMiss,
        HeldByMaintenance,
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
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-201")]
    [Trait("Req", "INV-203")]
    [Trait("Req", "INV-210")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "SCN-201")]
    [Trait("Req", "SCN-210")]
    [Trait("Req", "SCN-213")]
    public async Task EveryDecision_IsThePolicys_ChangesOnlyWhatItMay_AndNoTwoJobsOfASkipOrQueueJobProcess_ForRandomRuns()
    {
        var outcomes = new Dictionary<Outcome, int>();
        await RandomCases.ForAllAsync(60, async random =>
        {
            var (policy, max) = _policies[random.Next(_policies.Length)];
            var misfire = random.Pick([MisfirePolicy.RunOnce, MisfirePolicy.Skip, MisfirePolicy.RunAll]);
            var run = new Run(policy, max, misfire, misfire == MisfirePolicy.RunAll ? random.Next(1, 4) : 1);
            await run.StartAsync();
            for (var step = 0; step < 150; step++)
            {
                var what = $"{policy}({max}), {misfire}, step {step}";
                var happened = await run.StepAsync(random, what);
                foreach (var outcome in happened.Concat(await run.CheckAsync(what)))
                {
                    outcomes[outcome] = outcomes.GetValueOrDefault(outcome) + 1;
                }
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
            var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
            var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);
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
            var old = await store.StartedAsync(_name, policy, JobState.Unroutable);
            var heartbeat = new NodeHeartbeat("late-worker", ["PlainJob"]);
            using var barrier = new Barrier(2);
            var jitter = new Random(round).Next(2000);

            var create = Task.Run(() => { barrier.SignalAndWait(Ct); Thread.SpinWait(jitter); return store.CreateAsync(_name, policy); }, Ct);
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

            var claim = new JobClaim("late-worker", [_name], ["PlainJob"], Lease);
            (await store.Store.ClaimJobAsync(claim, Ct)).Should().NotBeNull($"round {round}");
            (await store.Store.ClaimJobAsync(claim, Ct)).Should().BeNull($"round {round}: only one of the recurring job's jobs can run");
        }

        seen.Should().NotBeEmpty();
    }

    /// <summary>What a test can see of a stored job, compared by value.</summary>
    private readonly record struct Shape(JobState State, bool CancellationRequested, int Transitions);

    /// <summary>What the last outcome says, but when, which a step's outcomes share.</summary>
    private readonly record struct Ended(RecurringJobOutcomeKind Kind, long OccurrenceId, DateTimeOffset ScheduledFor, JobId? JobId, RecurringOccurrenceSkipReason? SkipReason);

    /// <summary>
    /// One run over its own store: occurrences of one recurring job with one policy, and the life of their jobs as three
    /// worker nodes would make it, through the store's own calls.
    /// </summary>
    private sealed class Run(OverlapPolicy policy, int max, MisfirePolicy misfire, int maxRunAll)
    {
        private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan _threshold = new BellhopOptions().MisfireThreshold;
        private static readonly CronSchedule _hourly = CronSchedule.Parse("0 * * * *");
        private static readonly string[] _nodes = ["node-a", "node-b", "node-c"];
        private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

        private readonly OccurrenceStore _store = new();
        private readonly Dictionary<JobId, string> _tokens = [];

        // The instants every trigger so far created an occurrence for, and those its records cover.
        private readonly HashSet<DateTimeOffset> _scheduled = [];
        private readonly HashSet<DateTimeOffset> _recorded = [];
        private RecurringWriters? _writers;

        // What the previous check saw, to tell the outcomes the step since recorded.
        private IReadOnlyList<RecurringOccurrence> _seenOccurrences = [];
        private Dictionary<JobId, Shape> _seenJobs = [];
        private RecurringJobOutcome? _seenLast;

        private IJobStore Store => _store.Store;

        private RecurringWriters Writers => _writers ??= new Release().Writers(Store);

        public Task StartAsync() => StoreRecurringAsync();

        private Task StoreRecurringAsync() =>
            Store.AddRecurringJobAsync(_store.Recurring(_name, policy, max) with { MisfirePolicy = misfire, MaxRunAllOccurrences = maxRunAll }, Ct);

        /// <summary>Makes one random step and checks the decisions it made; returns what happened.</summary>
        public async Task<IReadOnlyList<Outcome>> StepAsync(Random random, string what)
        {
            // A tick per step, so the time an outcome is recorded at tells the step that recorded it.
            _store.Clock.Now += TimeSpan.FromMilliseconds(1);
            var jobs = await _store.JobsAsync();
            JobInfo? Pick(Func<JobInfo, bool> which)
            {
                var candidates = jobs.Where(which).ToList();
                return candidates.Count == 0 ? null : random.Pick(candidates);
            }

            var node = random.Pick(_nodes);
            switch (random.Next(23))
            {
                case 0 or 1 or 2:
                    return await CreateAsync(node, what);
                case 3 or 4:
                    // Trigger nows enqueue into the job's own queue, scheduled occurrences into their job type's.
                    if (await Store.ClaimJobAsync(new JobClaim(node, [_name, BellhopWorkerOptions.DefaultQueue], ["PlainJob"], _lease), Ct) is { } claimed)
                    {
                        _tokens[claimed.Job.Id] = claimed.LeaseToken;
                    }

                    break;
                case 5 when Pick(j => j.State == JobState.Processing) is { } running:
                    await Store.EndRunAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, RunOutcome.Succeeded(), Ct);
                    break;
                case 6 when Pick(j => j.State == JobState.Processing) is { } running:
                    await Store.EndRunAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, RunOutcome.Failed(_failure, TimeSpan.FromMinutes(random.Next(1, 5)), JobTransitionReason.Failed), Ct);
                    break;
                case 7 when Pick(j => j.State == JobState.Processing) is { } running:
                    await Store.EndRunAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct);
                    break;
                case 8 when Pick(j => j.State == JobState.Processing) is { } running:
                    // A timeout that abandons the handler: the job leaves Processing while the handler may still run.
                    await Store.RecordDetachmentAsync(running.Id, _tokens[running.Id], AttemptDetachment.Abandoned, Ct);
                    var retry = random.Chance() ? TimeSpan.FromMinutes(1) : (TimeSpan?)null;
                    await Store.EndRunAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, RunOutcome.Failed(_failure, retry, JobTransitionReason.Timeout), Ct);
                    break;
                case 9:
                    _store.Clock.Now += _lease + TimeSpan.FromSeconds(1);
                    await Store.RecoverExpiredLeasesAsync(100, node, Ct);
                    break;
                case 10 when Pick(j => j.State is JobState.Enqueued or JobState.Processing or JobState.Failed or JobState.Unroutable) is { } cancelled:
                    await Store.CancelJobAsync(cancelled.Id, "operator", Ct);
                    break;
                case 11 when Pick(j => j is { State: JobState.Processing, CancellationRequested: true }) is { } running:
                    await Store.EndRunAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, RunOutcome.Cancelled(), Ct);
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
                    await Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), node, Ct);
                    break;
                case 15 or 16:
                    return await StartWaitingAsync(node, what);
                case 17 when Pick(j => j.State == JobState.Processing) is { } running:
                    await Store.EndRunAsync(running.Id, _tokens[running.Id], running.LeaseOwner!, RunOutcome.HandedBack, Ct);
                    break;
                case 18 or 19:
                    return await ChangeStateAsync(random, what);
                case 20 or 21:
                    return await TriggerAsync(random, what);
                case 22:
                    await Store.SetMaintenanceAsync(random.Next(3) == 0, Ct);
                    break;
            }

            return [];
        }

        /// <summary>The invariants that hold between any two steps; returns the job outcomes the step recorded.</summary>
        public async Task<IReadOnlyList<Outcome>> CheckAsync(string what)
        {
            var occurrences = await _store.OccurrencesAsync(_name);
            var processing = occurrences.Count(o => o.JobId is { } id && _store.Memory.Job(id).State == JobState.Processing);
            if (policy is OverlapPolicy.Skip or OverlapPolicy.Queue)
            {
                processing.Should().BeLessThanOrEqualTo(1, $"{what}: two occurrence jobs of a {policy} job never process at once");
            }

            occurrences.Count(o => o.State == RecurringOccurrenceState.Waiting)
                .Should().BeLessThanOrEqualTo(policy == OverlapPolicy.Queue ? max : 0, $"{what}: no more occurrences wait than the maximum");

            var jobs = await SnapshotAsync();
            var ended = Recorded(occurrences);
            var last = await Store.LastOutcomeAsync(_name, Ct);
            if (ended.Count == 0)
            {
                last.Should().Be(_seenLast, $"{what}: a step that ends no occurrence leaves the last outcome as it was");
            }
            else
            {
                last.Should().NotBeNull(what);
                ended.Should().Contain(Of(last!), $"{what}: the last outcome is one the step recorded");
                last!.At.Should().Be(_store.Clock.Now, $"{what}: it is recorded by the store's clock, in the step's write");
            }

            _seenOccurrences = occurrences;
            _seenJobs = jobs;
            _seenLast = last;
            return Ends(ended);
        }

        private static List<Outcome> Ends(List<Ended> ended) =>
            ended.Select(e => e.Kind switch
            {
                RecurringJobOutcomeKind.Succeeded => Outcome.EndedSucceeded,
                RecurringJobOutcomeKind.DeadLettered => Outcome.EndedDeadLettered,
                RecurringJobOutcomeKind.Cancelled => Outcome.EndedCancelled,
                _ => (Outcome?)null,
            }).OfType<Outcome>().ToList();

        /// <summary>The outcomes recorded since the previous check: occurrences newly skipped, and jobs that newly ended.</summary>
        private List<Ended> Recorded(IReadOnlyList<RecurringOccurrence> occurrences)
        {
            var ended = new List<Ended>();
            foreach (var occurrence in occurrences)
            {
                var seen = _seenOccurrences.FirstOrDefault(o => o.Id == occurrence.Id);
                if (occurrence.State == RecurringOccurrenceState.Skipped && seen?.State != RecurringOccurrenceState.Skipped)
                {
                    ended.Add(new Ended(RecurringJobOutcomeKind.Skipped, occurrence.Id, occurrence.ScheduledFor, null, occurrence.SkipReason));
                }

                if (occurrence.JobId is not { } id)
                {
                    continue;
                }

                var since = _seenJobs.TryGetValue(id, out var shape) ? shape.Transitions : 0;
                foreach (var transition in _store.Memory.History(id).Skip(since))
                {
                    RecurringJobOutcomeKind? kind = transition.To switch
                    {
                        JobState.Succeeded => RecurringJobOutcomeKind.Succeeded,
                        JobState.DeadLettered => RecurringJobOutcomeKind.DeadLettered,
                        JobState.Cancelled => RecurringJobOutcomeKind.Cancelled,
                        _ => null,
                    };
                    if (kind is { } k)
                    {
                        ended.Add(new Ended(k, occurrence.Id, occurrence.ScheduledFor, id, null));
                    }
                }
            }

            return ended;
        }

        private static Ended Of(RecurringJobOutcome outcome) =>
            new(outcome.Kind, outcome.OccurrenceId, outcome.ScheduledFor, outcome.JobId, outcome.SkipReason);

        /// <summary>
        /// Pauses, resumes, orphans, restores or removes the recurring job, or adds it back once removed, as operators and
        /// the scheduler do, and checks that a write that stops it skips exactly the occurrences still waiting.
        /// </summary>
        private async Task<IReadOnlyList<Outcome>> ChangeStateAsync(Random random, string what)
        {
            var read = await _store.RecurringAsync(_name);
            if (read is null)
            {
                var left = await _store.OccurrencesAsync(_name);
                await StoreRecurringAsync();
                (await _store.OccurrencesAsync(_name)).Should().Equal(
                    left.Select(o => o.State == RecurringOccurrenceState.Waiting
                        ? o with { State = RecurringOccurrenceState.Skipped, SkipReason = RecurringOccurrenceSkipReason.Removed }
                        : o),
                    $"{what}: adding the name again skips what the removed job left waiting");
                return left.Any(o => o.State == RecurringOccurrenceState.Waiting) ? [Outcome.SkippedAsRemoved] : [];
            }

            var (replacement, reason) = (read.State, random.Next(3)) switch
            {
                (_, 0) => ((RecurringJobRecord?)null, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Removed),
                (RecurringJobState.Orphaned, _) => (read with { State = read.StateBeforeOrphan!.Value, StateBeforeOrphan = null }, null),
                (RecurringJobState.Active, 1) => (read with { State = RecurringJobState.Paused }, RecurringOccurrenceSkipReason.Paused),
                (RecurringJobState.Paused, 1) => (read with { State = RecurringJobState.Active }, null),
                _ => (read with { State = RecurringJobState.Orphaned, StateBeforeOrphan = read.State }, RecurringOccurrenceSkipReason.Orphaned),
            };
            var before = await SnapshotAsync();
            var earlier = await _store.OccurrencesAsync(_name);

            (await Store.ReplaceRecurringAsync(read, replacement, Ct)).Should().BeTrue($"{what}: nothing else writes {_name}");

            var after = await _store.OccurrencesAsync(_name);
            var expected = earlier.Select(o => reason is { } why && o.State == RecurringOccurrenceState.Waiting
                ? o with { State = RecurringOccurrenceState.Skipped, SkipReason = why }
                : o);
            after.Should().Equal(expected, $"{what}: {(reason is null ? "a write that does not stop the job skips nothing" : $"a write that stops it skips exactly the waiting occurrences, as {reason}")}");
            (await SnapshotAsync()).Should().BeEquivalentTo(before, $"{what}: stopping a recurring job changes none of its jobs");
            return earlier.Any(o => reason is not null && o.State == RecurringOccurrenceState.Waiting) ? [Outcome.SkippedWhenStopped] : [];
        }

        /// <summary>
        /// Moves the store's clock to the job's next run, mostly, at a random lateness, and runs a trigger pass, checking
        /// what it wrote against the job and the maintenance pause as they were.
        /// </summary>
        private async Task<IReadOnlyList<Outcome>> TriggerAsync(Random random, string what)
        {
            var read = await _store.RecurringAsync(_name);
            if (read?.NextRunAt is { } next && random.Next(4) > 0)
            {
                var lateness = TimeSpan.FromSeconds(random.Next(3) == 0 ? random.Next(0, 3 * 3600) : random.Next(0, 90));
                var at = next + lateness;
                _store.Clock.Now = at > _store.Clock.Now ? at : _store.Clock.Now;
            }

            var now = _store.Clock.Now;
            var maintenance = (await Store.GetProcessingControlsAsync(Ct)).MaintenanceOn;
            var before = await SnapshotAsync();
            var earlier = await _store.OccurrencesAsync(_name);
            var misses = await Store.GetRecurringMissesAsync(0, 10_000, Ct);

            await Writers.TriggerAsync(Ct);

            var created = (await _store.OccurrencesAsync(_name)).Skip(earlier.Count).ToList();
            var newMisses = (await Store.GetRecurringMissesAsync(0, 10_000, Ct)).Skip(misses.Count).ToList();
            var after = await _store.RecurringAsync(_name);
            if (read is not { State: RecurringJobState.Active, NextRunAt: { } due } || due > now || maintenance)
            {
                (created.Count, newMisses.Count).Should().Be((0, 0), $"{what}: no trigger for a job that is {read?.State.ToString() ?? "removed"}, not due or held by maintenance");
                after.Should().Be(read, $"{what}: nothing moves the next run then");
                (await SnapshotAsync()).Should().BeEquivalentTo(before, what);
                return maintenance && read is { State: RecurringJobState.Active } && read.NextRunAt <= now ? [Outcome.HeldByMaintenance] : [];
            }

            // The stored next run need not be on the hour; the schedule's instants after it are.
            var instants = new List<DateTimeOffset>();
            for (var instant = due; instant <= now; instant = _hourly.GetNextOccurrence(instant, TimeZoneInfo.Utc)!.Value)
            {
                instants.Add(instant);
            }

            var late = instants.Where(i => now - i > _threshold).ToList();
            var onTime = instants.Except(late).ToList();
            IEnumerable<DateTimeOffset> expected = misfire switch
            {
                MisfirePolicy.RunOnce => [instants[^1]],
                MisfirePolicy.Skip => onTime,
                _ => instants.TakeLast(Math.Max(maxRunAll, onTime.Count)),
            };
            created.Select(o => o.ScheduledFor).Should().Equal(expected, $"{what}: the misfire policy's occurrences, oldest first");
            after!.NextRunAt.Should().Be(_hourly.GetNextOccurrence(now, TimeZoneInfo.Utc), $"{what}: the next run is the first instant after now");
            CheckDecisions(earlier, before, created, what);
            foreach (var occurrence in created)
            {
                _scheduled.Add(occurrence.ScheduledFor).Should().BeTrue($"{what}: {occurrence.ScheduledFor:O} gets no second occurrence");
            }

            var outcomes = new List<Outcome> { Outcome.TriggeredOnSchedule };
            if (late.Count == 0)
            {
                newMisses.Should().BeEmpty($"{what}: a trigger that is on time records nothing");
                return outcomes;
            }

            var miss = newMisses.Should().ContainSingle($"{what}: one record per trigger").Subject;
            (miss.FirstMissed, miss.LastMissed, miss.MissedCount).Should().Be((late[0], late[^1], (long)late.Count), $"{what}: the record names exactly the late instants");
            foreach (var instant in late)
            {
                _recorded.Add(instant).Should().BeTrue($"{what}: {instant:O} is in at most one record");
            }

            outcomes.Add(Outcome.RecordedAMiss);
            return outcomes;
        }

        /// <summary>
        /// Checks that the trigger decided its occurrences one after another, each by the overlap policy against the
        /// earlier ones and those it created before, and changed no job a decision may not.
        /// </summary>
        private void CheckDecisions(
            IReadOnlyList<RecurringOccurrence> earlier, Dictionary<JobId, Shape> before, IReadOnlyList<RecurringOccurrence> created, string what)
        {
            var inTheWay = earlier.Any(o => o.State == RecurringOccurrenceState.Waiting || (o.JobId is { } id && IsUnfinished(before[id].State)));
            var waiting = earlier.Count(o => o.State == RecurringOccurrenceState.Waiting);
            foreach (var occurrence in created)
            {
                var expected = !inTheWay || policy is OverlapPolicy.Allow or OverlapPolicy.CancelPrevious
                    ? RecurringOccurrenceState.Started
                    : policy == OverlapPolicy.Queue && waiting < max ? RecurringOccurrenceState.Waiting : RecurringOccurrenceState.Skipped;
                occurrence.State.Should().Be(expected, $"{what}: {occurrence.ScheduledFor:O}, in the way {inTheWay}, {waiting} waiting");
                if (occurrence.State == RecurringOccurrenceState.Waiting)
                {
                    waiting++;
                }

                inTheWay |= occurrence.State is RecurringOccurrenceState.Started or RecurringOccurrenceState.Waiting;
            }

            var startedJobs = created.Where(o => o.JobId is not null).Select(o => o.JobId!).ToList();
            var jobs = _store.JobsAsync().GetAwaiter().GetResult();
            jobs.Select(j => j.Id).Except(before.Keys).Should().BeEquivalentTo(startedJobs, $"{what}: only a started occurrence enqueues a job");
            foreach (var job in jobs.Where(j => before.ContainsKey(j.Id)))
            {
                var shape = new Shape(job.State, job.CancellationRequested, _store.Memory.History(job.Id).Count);
                if (shape == before[job.Id])
                {
                    continue;
                }

                // Only a supersede, or CancelPrevious, changes an earlier job.
                (job.State == JobState.Cancelled || job.CancellationRequested).Should().BeTrue($"{what}: job {job.Id} was cancelled, if anything");
                (_store.Memory.History(job.Id)[^1].Reason == JobTransitionReason.Superseded || policy == OverlapPolicy.CancelPrevious)
                    .Should().BeTrue($"{what}: job {job.Id} was superseded or cancelled by CancelPrevious");
            }
        }

        private async Task<IReadOnlyList<Outcome>> CreateAsync(string node, string what)
        {
            var before = await SnapshotAsync();
            var earlier = await _store.OccurrencesAsync(_name);
            var inTheWay = earlier.Any(o => o.State == RecurringOccurrenceState.Waiting || (o.JobId is { } id && IsUnfinished(before[id].State)));
            var waiting = earlier.Count(o => o.State == RecurringOccurrenceState.Waiting);

            var decision = await Store.CreateOccurrenceAsync(Occurrence(_name, policy, max), node, Ct);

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
            var earlier = await _store.OccurrencesAsync(_name);
            if (await _store.RecurringAsync(_name) is null)
            {
                return await SkipRemovedAsync(before, earlier, node, what);
            }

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

        /// <summary>A waiting start for a recurring job no longer stored: it skips every occurrence still waiting, and starts none.</summary>
        private async Task<IReadOnlyList<Outcome>> SkipRemovedAsync(
            Dictionary<JobId, Shape> before, IReadOnlyList<RecurringOccurrence> earlier, string node, string what)
        {
            var waiting = earlier.Where(o => o.State == RecurringOccurrenceState.Waiting).ToList();

            var decisions = await Store.StartWaitingOccurrencesAsync(100, node, Ct);

            decisions.Select(d => (d.Occurrence.Id, d.Occurrence.State, d.Occurrence.SkipReason, d.Job, d.Cancellations.Count)).Should().Equal(
                waiting.Select(o => (o.Id, RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Removed, (JobInfo?)null, 0)),
                $"{what}: nothing starts for a recurring job that is no longer stored");
            (await SnapshotAsync()).Should().BeEquivalentTo(before, $"{what}: skipping them changes no job");
            return waiting.Count > 0 ? [Outcome.SkippedAsRemoved] : [];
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
