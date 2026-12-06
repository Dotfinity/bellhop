using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.PostgreSql.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.PostgreSql.Tests.TestSupport.PostgresOccurrences;

namespace Bellhop.PostgreSql.Tests.Recurring;

/// <summary>
/// The PostgreSQL store creating occurrences of recurring jobs and deciding each one, in one transaction under the
/// name's lock, against the earlier occurrences of the same name: what is in the way, what each overlap policy does
/// then, how waiting occurrences start, and how an earlier occurrence's Unroutable job is superseded by every start.
/// The maxima of a recurring job are kept with it.
/// </summary>
public sealed class OccurrenceStoreTests(PostgresServer server)
{
    private const string _name = "sync-crm";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<OverlapPolicy> Policies => new(Enum.GetValues<OverlapPolicy>());

    public static TheoryData<JobState, bool> EarlierJobStates => new()
    {
        { JobState.Enqueued, true },
        { JobState.Processing, true },
        { JobState.Failed, true },
        { JobState.Succeeded, false },
        { JobState.DeadLettered, false },
        { JobState.Cancelled, false },
        { JobState.Unroutable, false },
    };

    [Theory]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Policies))]
    public async Task TheFirstOccurrence_StartsUnderEveryPolicy_EnqueuingItsJobInTheSameWrite(OverlapPolicy policy)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var migrated = await db.CreateMigratedStoreAsync();
        var now = await FrozenNow.InstallAsync(db);
        await using var store = now.CreateStore();
        var occurrences = new PostgresOccurrences(db, store);

        var decision = await occurrences.CreateAsync(_name, policy, payload: "{\"To\":\"crm\",\"Count\":1}");

        var job = decision.Job.Should().NotBeNull().And.Subject.As<JobInfo>();
        (job.Name, job.Payload, job.Queue, job.State, job.UniqueKey).Should().Be(("PlainJob", "{\"To\":\"crm\",\"Count\":1}", _name, JobState.Enqueued, (string?)null));
        (decision.Occurrence.RecurringJobName, decision.Occurrence.State, decision.Occurrence.JobId, decision.Occurrence.SkipReason)
            .Should().Be((_name, RecurringOccurrenceState.Started, (JobId?)job.Id, (RecurringOccurrenceSkipReason?)null));
        decision.Occurrence.ScheduledFor.Should().Be(now.At, "an occurrence without an instant is for the database's now");
        decision.Cancellations.Should().BeEmpty();
        (await store.GetJobAsync(job.Id, Ct)).Should().BeEquivalentTo(job, "the decision answers the job as stored");
        var created = (await occurrences.HistoryAsync(job.Id)).Should().ContainSingle().Subject;
        (created.From, created.To, created.Reason, created.Node, created.At).Should().Be(
            ((JobState?)null, JobState.Enqueued, JobTransitionReason.Created, Trigger, decision.Occurrence.ScheduledFor), "one transaction, one now()");
        (await db.ScalarAsync<bool>(FormattableString.Invariant(
            $"SELECT (SELECT xmin FROM bellhop.jobs WHERE id = {PostgresJobs.Number(job.Id)}) = (SELECT xmin FROM bellhop.recurring_occurrences WHERE id = {decision.Occurrence.Id})")))
            .Should().BeTrue("one transaction wrote the occurrence and its job, which the frozen now() alone cannot show");
        (await occurrences.OccurrencesAsync(_name)).Should().Equal(decision.Occurrence);
    }

    [Fact]
    [Trait("Req", "REQ-221")]
    public async Task AnOccurrenceForAGivenInstant_KeepsThatInstantInUtc()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var instant = new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.FromHours(2));

        var decision = await store.CreateOccurrenceAsync(
            new NewOccurrence(_name, new NewJob("PlainJob", "{}", _name), OverlapPolicy.Skip, scheduledFor: instant), Trigger, Ct);

        (decision.Occurrence.ScheduledFor, decision.Occurrence.ScheduledFor.Offset).Should().Be((instant, TimeSpan.Zero));
        (await store.GetOccurrencesAsync(_name, Ct)).Single().ScheduledFor.Should().Be(instant);
    }

    [Theory]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "REQ-222")]
    [MemberData(nameof(EarlierJobStates))]
    public async Task UnderSkip_AnEarlierJobThatIsUnfinished_SkipsTheOccurrence_AndAFinishedOneLetsItStart(JobState state, bool unfinished)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync(_name, OverlapPolicy.Skip, state);

        var decision = await occurrences.CreateAsync(_name, OverlapPolicy.Skip);

        if (unfinished)
        {
            (decision.Occurrence.State, decision.Occurrence.SkipReason, decision.Occurrence.JobId, decision.Job).Should().Be(
                (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap, (JobId?)null, (JobInfo?)null),
                $"a {state} job is unfinished, so it is in the way");
            (await occurrences.JobsAsync()).Should().ContainSingle("no job was enqueued");
        }
        else
        {
            decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, $"a {state} job is finished for overlap");
            decision.Job!.State.Should().Be(JobState.Enqueued);
        }

        var expected = state == JobState.Unroutable ? JobState.Cancelled : state;
        (await occurrences.JobAsync(earlier)).State.Should().Be(expected, "only a start supersedes an Unroutable job, and nothing else changes the earlier one");
    }

    [Theory]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-221")]
    [MemberData(nameof(EarlierJobStates))]
    public async Task UnderQueue_AnEarlierJobThatIsUnfinished_MakesTheOccurrenceWait_AndAFinishedOneLetsItStart(JobState state, bool unfinished)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        await occurrences.StartedAsync(_name, OverlapPolicy.Queue, state);

        var decision = await occurrences.CreateAsync(_name, OverlapPolicy.Queue);

        decision.Occurrence.State.Should().Be(unfinished ? RecurringOccurrenceState.Waiting : RecurringOccurrenceState.Started, $"the earlier job is {state}");
        (decision.Job is not null).Should().Be(!unfinished, "only a started occurrence has a job");
    }

    [Fact]
    [Trait("Req", "REQ-239")]
    public async Task AnEarlierJobNoLongerStored_CountsAsFinished()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync(_name, OverlapPolicy.Skip, JobState.DeadLettered);
        (await store.DeleteJobAsync(earlier, "operator", Ct)).Should().NotBeNull();

        var decision = await occurrences.CreateAsync(_name, OverlapPolicy.Skip);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
    }

    [Fact]
    [Trait("Req", "REQ-221")]
    public async Task OccurrencesOfTwoRecurringJobsOfOneJobType_AreEachDecidedOnlyAgainstTheirOwn()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        await occurrences.StartedAsync("tenant-1-export", OverlapPolicy.Skip, JobState.Processing, payload: "{\"To\":\"tenant-1\",\"Count\":1}");

        var other = await occurrences.CreateAsync("tenant-2-export", OverlapPolicy.Skip, payload: "{\"To\":\"tenant-2\",\"Count\":2}");
        var same = await occurrences.CreateAsync("tenant-1-export", OverlapPolicy.Skip);

        (other.Occurrence.State, other.Job!.Payload).Should().Be((RecurringOccurrenceState.Started, "{\"To\":\"tenant-2\",\"Count\":2}"));
        same.Occurrence.State.Should().Be(RecurringOccurrenceState.Skipped);
        var first = (await occurrences.OccurrencesAsync("tenant-1-export")).Select(o => o.Id).ToList();
        first.Should().HaveCount(2).And.BeInAscendingOrder();
        (await occurrences.OccurrencesAsync("tenant-2-export")).Should().ContainSingle().Which.Id.Should().BeInRange(first[0] + 1, first[1] - 1, "ids count every recurring job's occurrences, in creation order");
        (await occurrences.OccurrencesAsync("never-triggered")).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-221")]
    public async Task UnderSkip_AWaitingEarlierOccurrence_IsInTheWay_ThoughNoEarlierJobIsUnfinished()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var first = await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        (await occurrences.CreateAsync(_name, OverlapPolicy.Queue)).Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);
        await occurrences.MoveAsync(first, JobState.Succeeded);

        var decision = await occurrences.CreateAsync(_name, OverlapPolicy.Skip);

        (decision.Occurrence.State, decision.Occurrence.SkipReason).Should().Be(
            (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap), "a new occurrence never starts ahead of a waiting one");
    }

    [Fact]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "REQ-235")]
    public async Task Queue3AndPlainQueue_EachHoldTheirOwnMaximumOfWaitingOccurrences_ThenSkipAsQueueFull()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync("queue-3", OverlapPolicy.Queue, JobState.Processing, max: 3);
        await occurrences.StartedAsync("plain-queue", OverlapPolicy.Queue, JobState.Processing);
        var processing = await occurrences.JobAsync(earlier);

        var three = new List<OccurrenceDecision>();
        var plain = new List<OccurrenceDecision>();
        for (var i = 0; i < 4; i++)
        {
            three.Add(await occurrences.CreateAsync("queue-3", OverlapPolicy.Queue, max: 3));
            plain.Add(await occurrences.CreateAsync("plain-queue", OverlapPolicy.Queue));
        }

        three.Select(d => (d.Occurrence.State, d.Occurrence.SkipReason, d.Job)).Should().Equal(
            (RecurringOccurrenceState.Waiting, null, null),
            (RecurringOccurrenceState.Waiting, null, null),
            (RecurringOccurrenceState.Waiting, null, null),
            (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull, null));
        plain.Select(d => (d.Occurrence.State, d.Occurrence.SkipReason)).Should().Equal(
            (RecurringOccurrenceState.Waiting, null),
            (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull),
            (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull),
            (RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull));
        three.Concat(plain).Should().OnlyContain(d => d.Cancellations.Count == 0 && d.Occurrence.JobId == null);
        (await occurrences.JobAsync(earlier)).Should().BeEquivalentTo(processing);
        (await occurrences.JobsAsync()).Should().HaveCount(2, "a waiting occurrence has no job yet");
    }

    [Fact]
    [Trait("Req", "REQ-224")]
    public async Task WaitingOccurrences_StartOneAtATime_InCreationOrder_EachWithTheJobItWasCreatedWith()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var first = await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        var second = await occurrences.CreateAsync(_name, OverlapPolicy.Queue, max: 2, payload: "{\"To\":\"second\",\"Count\":2}");
        var third = await occurrences.CreateAsync(_name, OverlapPolicy.Queue, max: 2, payload: "{\"To\":\"third\",\"Count\":3}");
        (await occurrences.StartWaitingAsync()).Should().BeEmpty("the first job still processes");

        await occurrences.MoveAsync(first, JobState.Succeeded);
        var started = (await occurrences.StartWaitingAsync("node-b")).Should().ContainSingle().Subject;

        started.Occurrence.Should().Be(second.Occurrence with { State = RecurringOccurrenceState.Started, JobId = started.Job!.Id });
        (started.Job.Payload, started.Job.State, started.Job.Queue).Should().Be(("{\"To\":\"second\",\"Count\":2}", JobState.Enqueued, _name));
        var created = (await occurrences.HistoryAsync(started.Job.Id)).Should().ContainSingle().Subject;
        (created.From, created.To, created.Reason, created.Node).Should().Be(((JobState?)null, JobState.Enqueued, JobTransitionReason.Created, "node-b"));
        started.Cancellations.Should().BeEmpty();
        (await occurrences.OccurrencesAsync(_name))[2].Should().Be(third.Occurrence, "the third waits behind the second's job");
        (await occurrences.StartWaitingAsync()).Should().BeEmpty("the second's job is unfinished");

        await occurrences.MoveAsync(started.Job.Id, JobState.Succeeded);
        var last = (await occurrences.StartWaitingAsync()).Should().ContainSingle().Subject;

        (last.Occurrence.Id, last.Job!.Payload).Should().Be((third.Occurrence.Id, "{\"To\":\"third\",\"Count\":3}"));
        (await occurrences.StartWaitingAsync()).Should().BeEmpty("no occurrence waits any more");
    }

    [Theory]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-239")]
    [InlineData(JobState.Succeeded, true)]
    [InlineData(JobState.DeadLettered, true)]
    [InlineData(JobState.Cancelled, true)]
    [InlineData(JobState.Unroutable, true)]
    [InlineData(JobState.Failed, false)]
    public async Task AWaitingOccurrence_StartsOnceTheEarlierJobFinishesAnyWay_ButNotWhileItWaitsForItsRetry(JobState end, bool starts)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var first = await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        var waiting = await occurrences.CreateAsync(_name, OverlapPolicy.Queue);

        await occurrences.MoveAsync(first, end);
        var started = await occurrences.StartWaitingAsync();

        started.Select(d => d.Occurrence.Id).Should().Equal(starts ? [waiting.Occurrence.Id] : [], $"the earlier job is {end}");
        (await occurrences.OccurrencesAsync(_name))[1].State.Should().Be(starts ? RecurringOccurrenceState.Started : RecurringOccurrenceState.Waiting);
    }

    [Fact]
    [Trait("Req", "REQ-224")]
    public async Task StartingWaitingOccurrences_StartsEachRecurringJobsEarliest_AndNoMoreThanAsked()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        foreach (var name in new[] { "a-job", "b-job" })
        {
            var first = await occurrences.StartedAsync(name, OverlapPolicy.Queue, JobState.Processing);
            await occurrences.CreateAsync(name, OverlapPolicy.Queue);
            await occurrences.MoveAsync(first, JobState.Succeeded);
        }

        var one = await occurrences.StartWaitingAsync(maxCount: 1);
        var rest = await occurrences.StartWaitingAsync(maxCount: 1);

        one.Concat(rest).Select(d => d.Occurrence.RecurringJobName).Should().BeEquivalentTo("a-job", "b-job");
        (one.Count, rest.Count).Should().Be((1, 1));
        (await occurrences.StartWaitingAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "INV-205")]
    public async Task WaitingStartsFromSeveralNodesAtOnce_StartTheWaitingOccurrenceOnce()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var nodes = new List<PostgreSqlJobStore>();
        for (var i = 0; i < 4; i++)
        {
            nodes.Add(await db.CreateMigratedStoreAsync());
        }

        try
        {
            var occurrences = new PostgresOccurrences(db, store);
            for (var round = 0; round < 10; round++)
            {
                var name = $"job-{round}";
                var first = await occurrences.StartedAsync(name, OverlapPolicy.Queue, JobState.Processing);
                var waiting = await occurrences.CreateAsync(name, OverlapPolicy.Queue);
                await occurrences.MoveAsync(first, JobState.Succeeded);
                using var barrier = new Barrier(nodes.Count);

                var decisions = await Task.WhenAll(nodes.Select((node, n) => Task.Run(
                    () => { barrier.SignalAndWait(Ct); return node.StartWaitingOccurrencesAsync(10, $"node-{n}", Ct); }, Ct)));

                decisions.SelectMany(d => d).Should().ContainSingle($"round {round}").Which.Occurrence.Id.Should().Be(waiting.Occurrence.Id);
                (await occurrences.OccurrencesAsync(name)).Select(o => o.State).Should().Equal(RecurringOccurrenceState.Started, RecurringOccurrenceState.Started);
                (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE queue = '{name}'")).Should().Be(2, $"round {round}: one job per start");
            }
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "INV-205")]
    public async Task OccurrencesOfOneNameCreatedFromSeveralNodesAtOnce_StartOneJob_AndSkipTheRest()
    {
        await using var db = await server.CreateDatabaseAsync();
        var nodes = new List<PostgreSqlJobStore>();
        for (var i = 0; i < 4; i++)
        {
            nodes.Add(await db.CreateMigratedStoreAsync());
        }

        try
        {
            for (var round = 0; round < 10; round++)
            {
                var name = $"job-{round}";
                using var barrier = new Barrier(nodes.Count);

                var decisions = await Task.WhenAll(nodes.Select((node, n) => Task.Run(
                    () => { barrier.SignalAndWait(Ct); return node.CreateOccurrenceAsync(Occurrence(name, OverlapPolicy.Skip), $"node-{n}", Ct); }, Ct)));

                decisions.Should().ContainSingle(d => d.Occurrence.State == RecurringOccurrenceState.Started, $"round {round}: decisions for a name are made one after another");
                decisions.Where(d => d.Occurrence.State != RecurringOccurrenceState.Started)
                    .Should().OnlyContain(d => d.Occurrence.SkipReason == RecurringOccurrenceSkipReason.Overlap, $"round {round}");
                (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE queue = '{name}'")).Should().Be(1, $"round {round}");
            }
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-225")]
    public async Task UnderAllow_AnOccurrenceStartsBesideAProcessingJob_AndLeavesItAlone()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync(_name, OverlapPolicy.Allow, JobState.Processing);
        var before = await occurrences.JobAsync(earlier);

        var decision = await occurrences.CreateAsync(_name, OverlapPolicy.Allow);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        decision.Cancellations.Should().BeEmpty();
        (await occurrences.JobAsync(earlier)).Should().BeEquivalentTo(before, "Allow asks nothing of the earlier run");
        await occurrences.MoveAsync(decision.Job!.Id, JobState.Processing);
        ((await occurrences.JobAsync(earlier)).State, (await occurrences.JobAsync(decision.Job.Id)).State)
            .Should().Be((JobState.Processing, JobState.Processing), "both may process at once");
    }

    [Fact]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-135")]
    public async Task UnderCancelPrevious_AnOccurrenceStarts_AndRequestsTheCancellationOfAProcessingEarlierJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync(_name, OverlapPolicy.CancelPrevious, JobState.Processing);
        var transitions = (await occurrences.HistoryAsync(earlier)).Count;

        var decision = await occurrences.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        var cancellation = decision.Cancellations.Should().ContainSingle().Subject;
        (cancellation.Job.Id, cancellation.PreviousState, cancellation.Changed, cancellation.Job.State, cancellation.Job.CancellationRequested)
            .Should().Be((earlier, JobState.Processing, true, JobState.Processing, true));
        (await occurrences.HistoryAsync(earlier)).Should().HaveCount(transitions, "a request is not a transition");
        (await store.GetCancellationRequestsAsync(Worker, Ct)).Should().Equal(earlier);
    }

    [Theory]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-134")]
    [InlineData(JobState.Enqueued)]
    [InlineData(JobState.Failed)]
    public async Task UnderCancelPrevious_AnEnqueuedOrFailedEarlierJob_IsCancelledAtOnce_WithReasonCancelled(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync(_name, OverlapPolicy.CancelPrevious, state);

        var decision = await occurrences.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        var cancellation = decision.Cancellations.Should().ContainSingle().Subject;
        (cancellation.Job.Id, cancellation.PreviousState, cancellation.Changed, cancellation.Job.State)
            .Should().Be((earlier, state, true, JobState.Cancelled));
        var cancelled = (await occurrences.HistoryAsync(earlier))[^1];
        (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node, cancelled.At)
            .Should().Be((state, JobState.Cancelled, JobTransitionReason.Cancelled, Trigger, (await occurrences.HistoryAsync(decision.Job!.Id))[0].At));
        (await occurrences.JobAsync(earlier)).RetryAt.Should().BeNull();
        await db.ExecuteAsync("UPDATE bellhop.jobs SET retry_at = retry_at - interval '2 hours'");
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), Worker, Ct)).Promoted.Should().BeEmpty("a cancelled job is never retried");
        (await store.ClaimJobAsync(new JobClaim(Worker, [_name], ["PlainJob"], Lease), Ct))!.Job.Id
            .Should().Be(decision.Job.Id, "only the new occurrence's job can be claimed");
    }

    [Fact]
    [Trait("Req", "REQ-225")]
    public async Task UnderCancelPrevious_EveryEarlierUnfinishedJob_IsAskedToStop()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var first = await occurrences.StartedAsync(_name, OverlapPolicy.CancelPrevious, JobState.Processing);
        var second = await occurrences.StartedAsync(_name, OverlapPolicy.CancelPrevious, JobState.Processing);

        var decision = await occurrences.CreateAsync(_name, OverlapPolicy.CancelPrevious);

        decision.Cancellations.Select(c => (c.Job.Id, c.PreviousState, c.Changed)).Should().BeEquivalentTo(
            [(first, JobState.Processing, false), (second, JobState.Processing, true)], "the first's request was already recorded");
        (await store.GetCancellationRequestsAsync(Worker, Ct)).Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "SCN-215")]
    [Trait("Req", "REQ-221")]
    public async Task AStartUnderSkip_SupersedesTheEarlierUnroutableJob_InTheSameWrite()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync(_name, OverlapPolicy.Skip, JobState.Unroutable);

        var decision = await occurrences.CreateAsync(_name, OverlapPolicy.Skip);

        decision.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        await ShouldBeSupersededAsync(occurrences, decision, earlier, Trigger);
    }

    [Theory]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-225")]
    [InlineData(OverlapPolicy.Allow)]
    [InlineData(OverlapPolicy.CancelPrevious)]
    public async Task AStartUnderAllowOrCancelPrevious_SupersedesAnEarlierUnroutableJob_WhateverElseIsInTheWay(OverlapPolicy policy)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var processing = await occurrences.StartedAsync(_name, policy, JobState.Processing);
        var unroutable = await occurrences.StartedAsync(_name, policy, JobState.Unroutable);

        var decision = await occurrences.CreateAsync(_name, policy);

        await ShouldBeSupersededAsync(occurrences, decision, unroutable, Trigger);
        (await occurrences.JobAsync(processing)).State.Should().Be(JobState.Processing, "a job that is not Unroutable is never superseded");
        (await occurrences.HistoryAsync(processing)).Should().NotContain(t => t.Reason == JobTransitionReason.Superseded);
    }

    [Fact]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-224")]
    public async Task AWaitingOccurrenceThatStarts_SupersedesTheEarlierUnroutableJob_InTheSameWrite()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var first = await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await occurrences.CreateAsync(_name, OverlapPolicy.Queue);

        // Released at a shutdown, then left without a live worker for its handler.
        await occurrences.MoveAsync(first, JobState.Unroutable);
        var started = (await occurrences.StartWaitingAsync("node-b")).Should().ContainSingle().Subject;

        await ShouldBeSupersededAsync(occurrences, started, first, "node-b");
    }

    [Fact]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-223")]
    public async Task AnOccurrenceThatIsSkippedOrWaits_SupersedesNothing_AndTheLaterStartDoes()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var processing = await occurrences.StartedAsync(_name, OverlapPolicy.Allow, JobState.Processing);
        var unroutable = await occurrences.StartedAsync(_name, OverlapPolicy.Allow, JobState.Unroutable);

        var skipped = await occurrences.CreateAsync(_name, OverlapPolicy.Skip);
        var waiting = await occurrences.CreateAsync(_name, OverlapPolicy.Queue);

        (skipped.Occurrence.State, waiting.Occurrence.State).Should().Be((RecurringOccurrenceState.Skipped, RecurringOccurrenceState.Waiting));
        (skipped.Cancellations.Count, waiting.Cancellations.Count).Should().Be((0, 0));
        (await occurrences.JobAsync(unroutable)).State.Should().Be(JobState.Unroutable, "nothing started, so nothing is superseded");

        await occurrences.MoveAsync(processing, JobState.Succeeded);
        var started = (await occurrences.StartWaitingAsync()).Should().ContainSingle().Subject;
        await ShouldBeSupersededAsync(occurrences, started, unroutable, "node-b");
    }

    [Theory]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "TECH-45")]
    [InlineData(1, 1)]
    [InlineData(3, 1)]
    [InlineData(1, 5)]
    [InlineData(10, 10)]
    public async Task ARecurringJobsMaxima_AreKeptByAddAndByReplace(int maxQueued, int maxRunAll)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var added = PostgresOccurrences.Recurring(_name, OverlapPolicy.Queue, maxQueued) with { MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = maxRunAll };

        (await store.AddRecurringJobAsync(added, Ct)).Should().BeTrue();

        var read = (await store.GetRecurringJobsAsync(Ct)).Single();
        (read.MaxQueuedOccurrences, read.MaxRunAllOccurrences).Should().Be((maxQueued, maxRunAll));
        (await store.ReplaceRecurringAsync(read, read with { MaxQueuedOccurrences = maxQueued + 1, MaxRunAllOccurrences = maxRunAll + 2 }, Ct)).Should().BeTrue();
        var replaced = (await store.GetRecurringJobsAsync(Ct)).Single();
        (replaced.MaxQueuedOccurrences, replaced.MaxRunAllOccurrences).Should().Be((maxQueued + 1, maxRunAll + 2));
        replaced.Should().BeEquivalentTo(read, o => o.Excluding(j => j.MaxQueuedOccurrences).Excluding(j => j.MaxRunAllOccurrences).Excluding(j => j.Version));
    }

    [Fact]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "REQ-226")]
    public async Task TheManager_AddsAQueue3RunAll5Job_AndTriggersItNow_OnTheStore()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());
        var manager = node.Host.Services.GetRequiredService<IRecurringJobManager>();

        await manager.AddAsync<PlainJob>(
            _name, "0 * * * *", options: new RecurringJobOptions
            {
                OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 3, MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 5,
            }, ct: Ct);
        var first = await manager.TriggerAsync(_name, ct: Ct);
        var second = await manager.TriggerAsync(_name, ct: Ct);

        var stored = (await store.GetRecurringJobsAsync(Ct)).Single();
        (stored.MaxQueuedOccurrences, stored.MaxRunAllOccurrences).Should().Be((3, 5));
        (first.State, second.State).Should().Be((RecurringOccurrenceState.Started, RecurringOccurrenceState.Waiting), "the first job is still enqueued");
        (await store.GetOccurrencesAsync(_name, Ct)).Select(o => o.Id).Should().Equal(first.Id, second.Id);
        node.Logged("RecurringManagementFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-240")]
    public async Task ADecision_WaitsForAnEarlierJobAnotherSessionIsChanging_AndDecidesOnWhatTheChangeLeft()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync(_name, OverlapPolicy.Skip, JobState.Unroutable);
        await using var session = await db.OpenAsync();
        await using var returning = await session.BeginTransactionAsync(Ct);
        await using (var command = new Npgsql.NpgsqlCommand($"SELECT id FROM bellhop.jobs WHERE id = {PostgresJobs.Number(earlier)} FOR UPDATE", session, returning))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        var decision = Task.Run(() => store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Skip), Trigger, Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            "the decision waits for the earlier job's row lock");

        // As a heartbeat's return from Unroutable does it, on the session that holds the lock.
        await using (var command = new Npgsql.NpgsqlCommand(
            $"UPDATE bellhop.jobs SET state = {(int)JobState.Enqueued}, enqueued_at = now(), enqueue_order = nextval('bellhop.enqueue_order') WHERE id = {PostgresJobs.Number(earlier)}",
            session,
            returning))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        decision.IsCompleted.Should().BeFalse();
        await returning.CommitAsync(Ct);
        var decided = await decision;

        (decided.Occurrence.State, decided.Occurrence.SkipReason, decided.Job, decided.Cancellations.Count).Should().Be(
            (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap, (JobInfo?)null, 0),
            "the earlier job was enqueued again, so it is in the way and nothing supersedes it");
        (await occurrences.JobAsync(earlier)).State.Should().Be(JobState.Enqueued);
        (await ActiveJobsAsync(db, _name)).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "INV-205")]
    public async Task AReturnFromUnroutableRacingASkipDecisionOnAnotherNode_LeavesOneActiveJobOfTheName()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var other = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        for (var round = 0; round < 25; round++)
        {
            var name = $"sync-{round}";
            var earlier = await occurrences.StartedAsync(name, OverlapPolicy.Skip, JobState.Unroutable);
            var heartbeat = new NodeHeartbeat($"late-worker-{round}", ["PlainJob"]);
            await store.RecordHeartbeatAsync(heartbeat, Ct);
            using var barrier = new Barrier(2);

            var returned = Task.Run(() => { barrier.SignalAndWait(Ct); return store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct); }, Ct);
            var decided = Task.Run(() => { barrier.SignalAndWait(Ct); return other.CreateOccurrenceAsync(Occurrence(name, OverlapPolicy.Skip), Trigger, Ct); }, Ct);
            var (back, decision) = (await returned, await decided);

            (await ActiveJobsAsync(db, name)).Should().Be(1, $"round {round}: the earlier job came back and the occurrence was skipped, or it started and superseded the earlier one");
            if (decision.Occurrence.State == RecurringOccurrenceState.Started)
            {
                back.Should().NotContain(earlier, $"round {round}: a superseded job never comes back");
                (await occurrences.JobAsync(earlier)).State.Should().Be(JobState.Cancelled, $"round {round}");
            }
            else
            {
                back.Should().Contain(earlier, $"round {round}");
                decision.Occurrence.SkipReason.Should().Be(RecurringOccurrenceSkipReason.Overlap, $"round {round}");
            }
        }
    }

    private static Task<long> ActiveJobsAsync(TestDatabase db, string queue) =>
        db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE queue = '{queue}' AND state IN (0, 1, 2, 4, 7, 8)");

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-221")]
    public async Task OccurrenceCalls_RejectBadArguments_AndACancelledToken_ChangingNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var occurrence = Occurrence(_name, OverlapPolicy.Skip);

        await FluentActions.Awaiting(() => store.CreateOccurrenceAsync(null!, Trigger, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.CreateOccurrenceAsync(occurrence, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.CreateOccurrenceAsync(occurrence, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.CreateOccurrenceAsync(occurrence, Trigger, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.StartWaitingOccurrencesAsync(0, Trigger, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.StartWaitingOccurrencesAsync(1, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.StartWaitingOccurrencesAsync(1, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.StartWaitingOccurrencesAsync(1, Trigger, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetOccurrencesAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.GetOccurrencesAsync(_name, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await store.GetOccurrencesAsync(_name, Ct)).Should().BeEmpty();
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
    }

    /// <summary>
    /// The earlier job was Cancelled with reason Superseded by the write that started the decision's occurrence, which
    /// reports it; a worker that registers the handler afterwards brings it back no more, and claims only the new job.
    /// </summary>
    private static async Task ShouldBeSupersededAsync(PostgresOccurrences occurrences, OccurrenceDecision decision, JobId superseded, string node)
    {
        var cancellation = decision.Cancellations.Should().ContainSingle(c => c.Job.Id == superseded).Subject;
        (cancellation.PreviousState, cancellation.Changed, cancellation.Job.State).Should().Be((JobState.Unroutable, true, JobState.Cancelled));
        var last = (await occurrences.HistoryAsync(superseded))[^1];
        (last.From, last.To, last.Reason, last.Node, last.At).Should().Be(
            (JobState.Unroutable, JobState.Cancelled, JobTransitionReason.Superseded, node, (await occurrences.HistoryAsync(decision.Job!.Id))[0].At));

        var store = occurrences.Store;
        var heartbeat = new NodeHeartbeat("late-worker", ["PlainJob"]);
        await store.RecordHeartbeatAsync(heartbeat, Ct);
        (await store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct)).Should().NotContain(superseded);
        (await occurrences.JobAsync(superseded)).State.Should().Be(JobState.Cancelled);
        var claimed = await store.ClaimJobAsync(new JobClaim("late-worker", [_name], ["PlainJob"], Lease), Ct);
        claimed.Should().NotBeNull().And.Subject.As<ClaimedJob>().Job.Id.Should().NotBe(superseded);
    }
}
