using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// Random runs of creating calls and single and bulk requeues mixed with every lifecycle step the store has, checked
/// after each step against the rules of <c>specs/model/jobs/Jobs_Unique.tla</c> and <c>Jobs.tla</c>: which call creates
/// a job, which returns the holder, which fails, which moves a scheduled holder's time, which job a requeue changes, and
/// that no two active jobs ever hold one key.
/// </summary>
public sealed class UniqueKeyPropertyTests
{
    private static readonly string?[] _keys = [null, "k1", "k2", "k3"];

    private static readonly DuplicatePolicy?[] _policies = [null, DuplicatePolicy.Ignore, DuplicatePolicy.Error, DuplicatePolicy.ReplaceSchedule];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private enum Rule
    {
        Created,
        Ignored,
        Rejected,
        Rescheduled,
        Unchanged,
    }

    private enum RequeueRule
    {
        Requeued,
        StateRefused,
        KeyHeld,
        BulkRequeued,
        BulkKeyHeld,
    }

    [Fact]
    [Trait("Req", "INV-100")]
    [Trait("Req", "INV-135")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "REQ-107")]
    [Trait("Req", "INV-129")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "REQ-143")]
    public async Task EveryCreatingCallAndRequeue_FollowsTheRuleThatApplies_AndNoTwoActiveJobsHoldAKey_ForRandomRuns()
    {
        var rules = new Dictionary<Rule, int>();
        var requeueRules = new Dictionary<RequeueRule, int>();
        var duplicateHolderStates = new HashSet<JobState>();
        var freedKeysTaken = 0;

        await RandomCases.ForAllAsync(60, async random =>
        {
            await using var run = await Run.StartAsync();
            for (var step = 0; step < 150; step++)
            {
                var kind = random.Next(12);
                if (kind < 4)
                {
                    var (rule, holderState, freedKeyTaken) = await run.CreateAsync(random);
                    rules[rule] = rules.GetValueOrDefault(rule) + 1;
                    if (holderState is { } state)
                    {
                        duplicateHolderStates.Add(state);
                    }

                    freedKeysTaken += freedKeyTaken ? 1 : 0;
                }
                else if (kind < 6)
                {
                    foreach (var rule in await run.RequeueAsync(random))
                    {
                        requeueRules[rule] = requeueRules.GetValueOrDefault(rule) + 1;
                    }
                }
                else
                {
                    await run.LifecycleStepAsync(random);
                }

                var shared = (await run.ShapesAsync())
                    .Where(job => job.UniqueKey is not null && KeyHolders.IsActive(job.State))
                    .GroupBy(job => job.UniqueKey)
                    .Where(holders => holders.Count() > 1)
                    .Select(holders => holders.Key);
                shared.Should().BeEmpty($"no two active jobs hold one key (step {step})");
            }
        });

        foreach (var rule in Enum.GetValues<Rule>())
        {
            rules.GetValueOrDefault(rule).Should().BeGreaterThan(20, $"the runs must often reach {rule} for the property to say anything");
        }

        foreach (var rule in Enum.GetValues<RequeueRule>())
        {
            requeueRules.GetValueOrDefault(rule).Should().BeGreaterThan(20, $"the runs must often reach {rule} for the property to say anything");
        }

        duplicateHolderStates.Should().BeEquivalentTo(
            KeyHolders.ActiveStates.Select(row => row.Data), "duplicates must meet holders in every active state");
        freedKeysTaken.Should().BeGreaterThan(20, "keys freed by finished holders must often be taken again");
    }

    /// <summary>What a test can see of a stored job, compared by value.</summary>
    private readonly record struct Shape(
        JobId Id,
        JobState State,
        DateTimeOffset? ScheduledAt,
        DateTimeOffset? RetryAt,
        int Attempt,
        string? LeaseOwner,
        DateTimeOffset? LeaseExpiresAt,
        bool CancellationRequested,
        string Payload,
        string? UniqueKey,
        int Transitions);

    /// <summary>One run: a client node over its own store, and the lease tokens of the jobs it claimed.</summary>
    private sealed class Run : IAsyncDisposable
    {
        private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

        private readonly ManualClock _clock;
        private readonly InMemoryJobStore _store;
        private readonly JobNode _node;
        private readonly Dictionary<JobId, string> _tokens = [];

        private Run(ManualClock clock, InMemoryJobStore store, JobNode node)
        {
            _clock = clock;
            _store = store;
            _node = node;
        }

        public static async Task<Run> StartAsync()
        {
            var clock = new ManualClock(JobNode.Start);
            var store = new InMemoryJobStore(clock);
            return new Run(clock, store, await JobNode.StartAsync(store));
        }

        public async Task<IReadOnlyList<Shape>> ShapesAsync() =>
            [.. (await KeyHolders.AllJobsAsync(_store)).Select(job => new Shape(
                job.Id, job.State, job.ScheduledAt, job.RetryAt, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt,
                job.CancellationRequested, job.Payload, job.UniqueKey, _store.History(job.Id).Count))];

        /// <summary>
        /// Makes one random creating call and checks it did what the model's Create action says for the store as it was
        /// just before the call.
        /// </summary>
        /// <returns>The rule that applied, the holder's state when there was one, and whether the key had been held before.</returns>
        public async Task<(Rule Rule, JobState? HolderState, bool FreedKeyTaken)> CreateAsync(Random random)
        {
            var key = random.Pick(_keys);
            var policy = random.Pick(_policies);
            var kind = random.Next(4);
            var now = _clock.Now;
            var at = kind switch
            {
                1 => now.AddMinutes(random.Next(1, 31)),
                2 => now.AddMinutes(-random.Next(0, 31)),
                _ => (DateTimeOffset?)null,
            };
            var delay = kind == 3 ? TimeSpan.FromMinutes(random.Next(-10, 31)) : (TimeSpan?)null;
            var before = await ShapesAsync();
            var holder = before.Where(job => key is not null && job.UniqueKey == key && KeyHolders.IsActive(job.State)).Cast<Shape?>().SingleOrDefault();
            var options = new EnqueueOptions { UniqueKey = key, DuplicatePolicy = policy };
            var job = new PlainJob("call", before.Count);
            var what = $"key {key ?? "none"}, policy {policy?.ToString() ?? "none"}, kind {kind}, holder {holder?.State.ToString() ?? "none"}";

            EnqueueResult? result = null;
            DuplicateJobException? refused = null;
            try
            {
                result = at is { } time ? await _node.Client.ScheduleAsync(job, time, options, Ct)
                    : delay is { } wait ? await _node.Client.ScheduleAsync(job, wait, options, Ct)
                    : await _node.Client.EnqueueAsync(job, options, Ct);
            }
            catch (DuplicateJobException exception)
            {
                refused = exception;
            }

            var after = await ShapesAsync();
            var schedules = at is not null || delay is not null;
            var requested = at ?? (delay is { } d ? now + d : null);
            if (holder is not { } held)
            {
                result.Should().NotBeNull(what).And.Be(new EnqueueResult(Payloads.NthId(before.Count + 1), WasDuplicate: false), what);
                after.Take(before.Count).Should().Equal(before, what);
                var created = after.Should().HaveCount(before.Count + 1, what).And.Subject.Last();
                var state = requested > now ? JobState.Scheduled : JobState.Enqueued;
                (created.State, created.ScheduledAt, created.UniqueKey).Should().Be((state, requested, key), what);
                var freedKeyTaken = key is not null && before.Any(j => j.UniqueKey == key);
                return (Rule.Created, null, freedKeyTaken);
            }

            var effective = policy ?? DuplicatePolicy.Ignore;
            if (effective == DuplicatePolicy.Error)
            {
                refused.Should().NotBeNull(what).And.Subject.As<DuplicateJobException>().ExistingJobId.Should().Be(held.Id, what);
                after.Should().Equal(before, what);
                return (Rule.Rejected, held.State, false);
            }

            result.Should().Be(new EnqueueResult(held.Id, WasDuplicate: true), $"{what}: the holder at the moment of the call");
            if (effective == DuplicatePolicy.ReplaceSchedule && schedules && held.State == JobState.Scheduled)
            {
                after.Should().Equal(before.Select(j => j.Id == held.Id ? j with { ScheduledAt = requested } : j), what);
                return (Rule.Rescheduled, held.State, false);
            }

            after.Should().Equal(before, what);
            return (effective == DuplicatePolicy.ReplaceSchedule && schedules ? Rule.Unchanged : Rule.Ignored, held.State, false);
        }

        /// <summary>
        /// Requeues one random job, or every dead letter in bulk, through the client, and checks the call changed a job
        /// only when the model's Requeue and BulkRequeueOne actions allow it for the store as it was just before: the
        /// job is finished and no other active job holds its key.
        /// </summary>
        /// <returns>The rule that applied to each job the call considered.</returns>
        public async Task<IReadOnlyList<RequeueRule>> RequeueAsync(Random random)
        {
            var before = await ShapesAsync();
            bool KeyHeldByAnother(Shape job, IEnumerable<Shape> jobs) =>
                job.UniqueKey is { } key && jobs.Any(other => other.Id != job.Id && other.UniqueKey == key && KeyHolders.IsActive(other.State));
            Shape Requeued(Shape job) =>
                job with { State = JobState.Enqueued, Attempt = 0, RetryAt = null, CancellationRequested = false, Transitions = job.Transitions + 1 };

            if (random.Chance())
            {
                if (before.Count == 0)
                {
                    return [];
                }

                var job = random.Pick(before);
                var what = $"requeue of a {job.State} job with key {job.UniqueKey ?? "none"}";
                var refused = false;
                try
                {
                    (await _node.Client.RequeueAsync(job.Id, Ct)).Should().BeTrue(what);
                }
                catch (InvalidOperationException)
                {
                    refused = true;
                }

                var after = await ShapesAsync();
                if (IsFinished(job.State) && !KeyHeldByAnother(job, before))
                {
                    refused.Should().BeFalse(what);
                    after.Should().Equal(before.Select(j => j.Id == job.Id ? Requeued(j) : j), what);
                    return [RequeueRule.Requeued];
                }

                refused.Should().BeTrue(what);
                after.Should().Equal(before, $"{what}: a refused requeue changes nothing");
                return [IsFinished(job.State) ? RequeueRule.KeyHeld : RequeueRule.StateRefused];
            }

            DeadLetterFilter[] filters =
            [
                new() { Queue = "default" },
                new() { Name = "PlainJob" },
                new() { DeadLetteredFrom = DateTimeOffset.MinValue },
            ];
            var filter = random.Pick(filters);
            var expected = before.ToList();
            var rules = new List<RequeueRule>();
            for (var i = 0; i < expected.Count; i++)
            {
                if (expected[i].State != JobState.DeadLettered)
                {
                    continue;
                }

                if (KeyHeldByAnother(expected[i], expected))
                {
                    rules.Add(RequeueRule.BulkKeyHeld);
                }
                else
                {
                    expected[i] = Requeued(expected[i]);
                    rules.Add(RequeueRule.BulkRequeued);
                }
            }

            var result = await _node.Client.RequeueDeadLetteredAsync(filter, Ct);

            var counted = new DeadLetterRequeueResult(rules.Count(r => r == RequeueRule.BulkRequeued), 0, rules.Count(r => r == RequeueRule.BulkKeyHeld));
            result.Should().Be(counted, "every dead letter matches, and each is requeued unless an active job holds its key by then");
            (await ShapesAsync()).Should().Equal(expected);
            return rules;
        }

        /// <summary>One random step of a job's life, through the store as the nodes would make it.</summary>
        public async Task LifecycleStepAsync(Random random)
        {
            var jobs = await ShapesAsync();
            Shape? Pick(params JobState[] states)
            {
                var candidates = jobs.Where(job => states.Contains(job.State)).ToList();
                return candidates.Count == 0 ? null : random.Pick(candidates);
            }

            var failure = new JobFailure("System.InvalidOperationException", "it failed", "at Somewhere()");
            switch (random.Next(12))
            {
                case 0:
                    _clock.Now += TimeSpan.FromMinutes(random.Next(1, 20));
                    await _store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct);
                    break;
                case 1 or 2:
                    if (await _store.ClaimJobAsync(new JobClaim("node-a", ["default"], ["PlainJob"], _lease), Ct) is { } claimed)
                    {
                        _tokens[claimed.Job.Id] = claimed.LeaseToken;
                    }

                    break;
                case 3 when Pick(JobState.Processing) is { } running:
                    await _store.EndRunAsync(running.Id, _tokens[running.Id], "node-a", RunOutcome.Succeeded(), Ct);
                    break;
                case 4 when Pick(JobState.Processing) is { } running:
                    var retry = random.Chance() ? TimeSpan.FromMinutes(random.Next(1, 10)) : (TimeSpan?)null;
                    var reason = retry is null ? JobTransitionReason.AttemptsExhausted : JobTransitionReason.Failed;
                    await _store.EndRunAsync(running.Id, _tokens[running.Id], "node-a", RunOutcome.Failed(failure, retry, reason), Ct);
                    break;
                case 5 when Pick(JobState.Scheduled, JobState.Enqueued, JobState.Processing, JobState.Awaiting, JobState.Failed, JobState.Unroutable) is { } cancelled:
                    await _store.CancelJobAsync(cancelled.Id, "operator", Ct);
                    break;
                case 6 when Pick(JobState.Processing) is { CancellationRequested: true } running:
                    await _store.EndRunAsync(running.Id, _tokens[running.Id], "node-a", RunOutcome.Cancelled(), Ct);
                    break;
                case 7 when Pick(JobState.Processing) is { } running:
                    await _store.EndRunAsync(running.Id, _tokens[running.Id], "node-a", RunOutcome.HandedBack, Ct);
                    break;
                case 8:
                    _clock.Now += _lease + TimeSpan.FromSeconds(1);
                    await _store.RecoverExpiredLeasesAsync(100, "node-a", Ct);
                    break;
                case 9:
                    _clock.Now += TimeSpan.FromMinutes(2);
                    await _store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 100, "node-a", Ct);
                    break;
                case 10:
                    var heartbeat = new NodeHeartbeat("node-a", ["PlainJob"]);
                    await _store.RecordHeartbeatAsync(heartbeat, Ct);
                    await _store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct);
                    break;
                case 11:
                    // Nothing creates an awaiting job yet, so it is written directly, holding its key only when it is free.
                    var key = random.Pick(_keys);
                    var free = key is not null && !jobs.Any(job => job.UniqueKey == key && KeyHolders.IsActive(job.State));
                    _store.InsertForTest(new NewJob("PlainJob", "{}", "default", uniqueKey: free ? key : null), JobState.Awaiting);
                    break;
            }
        }

        public ValueTask DisposeAsync() => _node.DisposeAsync();

        private static bool IsFinished(JobState state) => state is JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled;
    }
}
