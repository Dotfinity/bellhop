using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The store deleting a job for an application or operator: in any state but processing, with everything it holds, as
/// one atomic step against claims; and never a processing job.
/// </summary>
public sealed class DeleteStoreTests
{
    private const string _key = KeyTest.Key;
    private const string _tag = "team:billing";

    private static readonly IReadOnlyDictionary<string, string> _cursor = new Dictionary<string, string>(StringComparer.Ordinal) { ["cursor"] = "\"42\"" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> Deletable => new(
        JobState.Scheduled, JobState.Enqueued, JobState.Failed, JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled,
        JobState.Unroutable, JobState.Awaiting);

    [Theory]
    [Trait("Req", "REQ-144")]
    [MemberData(nameof(Deletable))]
    public async Task Delete_OfAJobInAnyStateButProcessing_RemovesItWithItsHistoryParametersLogsAndIndexEntries(JobState state)
    {
        var (store, clock) = NewStore();
        var (id, _) = await InStateAsync(store, clock, state);
        var bystander = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "elsewhere"), "client", Ct)).JobId;
        await store.AddAsync(bystander, IJobIndex.TagIndex, _tag, Ct);
        var bystanderRun = (await store.ClaimJobByIdAsync(bystander, "node-b", DeadLetters.Lease, Ct)).Claimed!;
        await CapturedLog.AppendAsync(store, bystander, bystanderRun.LeaseToken, "the bystander ran");
        var before = store.Job(id);

        var found = (await store.DeleteJobAsync(id, "operator", Ct))?.Job;

        found.Should().BeEquivalentTo(before, "the call answers the job as it found it");
        (await store.GetJobAsync(id, Ct)).Should().BeNull();
        (await store.GetJobHistoryAsync(id, Ct)).Should().BeNull("the history goes with the job");
        (await store.GetJobLogAsync(id, Ct)).Should().BeNull("the captured log goes with the job");
        (await store.QueryAsync(IJobIndex.TagIndex, _tag, new JobIndexPage(10), Ct)).Should().Equal(bystander);
        (await store.CountAsync("correlation", "order-7", Ct)).Should().Be(0, "every index entry of the job goes with it");
        (await store.GetJobAsync(bystander, Ct)).Should().NotBeNull();
        (await CapturedLog.MessagesAsync(store, bystander)).Should().Equal("the bystander ran");
        (await store.DeleteJobAsync(id, "operator", Ct)).Should().BeNull("repeating the delete finds no job");
    }

    [Theory]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-107")]
    [Trait("Req", "INV-100")]
    [MemberData(nameof(Deletable))]
    public async Task DeletedJobWithAKey_LeavesTheKeyFree_SoANewJobWithItIsCreated_UnderANewId(JobState state)
    {
        var (store, clock) = NewStore();
        var (id, _) = await InStateAsync(store, clock, state);

        await store.DeleteJobAsync(id, "operator", Ct);
        var created = await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: _key), "client", Ct);

        created.Outcome.Should().Be(JobCreationOutcome.Created);
        created.JobId.Should().NotBe(id, "a deleted job's id is never given to another job");
        (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: _key), "client", Ct)).JobId.Should().Be(created.JobId);
    }

    [Theory]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "REQ-130")]
    [InlineData(JobState.Scheduled)]
    [InlineData(JobState.Failed)]
    public async Task DeletedScheduledOrFailedJob_IsNeverPromotedOrClaimed_WhenItsTimePasses(JobState state)
    {
        var (store, clock) = NewStore();
        var (id, _) = await InStateAsync(store, clock, state);

        await store.DeleteJobAsync(id, "operator", Ct);
        clock.Now = JobNode.Start.AddDays(2);

        (await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted.Should().BeEmpty("nothing is left to promote");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
        (await store.GetJobAsync(id, Ct)).Should().BeNull("the job is not recreated");
    }

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-125")]
    public async Task DeletedUnroutableJob_DoesNotReturn_WhenAHandlerForItAppears()
    {
        var (store, clock) = NewStore();
        var (id, _) = await InStateAsync(store, clock, JobState.Unroutable);

        await store.DeleteJobAsync(id, "operator", Ct);

        (await store.ReturnUnroutableJobsAsync(new NodeHeartbeat("node-b", ["PlainJob"]), 100, Ct)).Should().BeEmpty();
        (await store.GetJobAsync(id, Ct)).Should().BeNull();
    }

    [Theory]
    [Trait("Req", "INV-130")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_OfAProcessingJob_LeavesItUnchanged_AndItsRunEndsAsUsual(bool requested)
    {
        var (store, clock) = NewStore();
        var (id, token) = await InStateAsync(store, clock, JobState.Processing);
        if (requested)
        {
            await store.CancelJobAsync(id, "operator", Ct);
        }

        var before = store.Job(id);
        var history = store.History(id);

        var found = (await store.DeleteJobAsync(id, "operator", Ct))?.Job;

        found!.State.Should().Be(JobState.Processing, "the caller reads the refusal from the state");
        found.Should().BeEquivalentTo(before);
        store.Job(id).Should().BeEquivalentTo(before, "still processing, with its lease and attempt");
        store.History(id).Should().BeEquivalentTo(history, o => o.WithStrictOrdering());
        (await CapturedLog.MessagesAsync(store, id)).Should().Equal("attempt 1 started");
        (await store.CountAsync(IJobIndex.TagIndex, _tag, Ct)).Should().Be(1);
        (await store.RenewLeaseAsync(id, token!, DeadLetters.Lease, Ct)).Should().NotBeNull("the run still holds the job");
        (await store.EndRunAsync(id, token!, DeadLetters.Node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull("its handler's outcome is written as usual");
    }

    [Fact]
    [Trait("Req", "INV-130")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-136")]
    public async Task RequestedJob_IsDeleted_OnceItHasLeftProcessingAsCancelled()
    {
        var (store, _) = NewStore();
        var (id, token) = await DeadLetters.ClaimedAsync(store, DeadLetters.Plain());
        await store.CancelJobAsync(id, "operator", Ct);
        (await store.DeleteJobAsync(id, "operator", Ct))!.Job.State.Should().Be(JobState.Processing);

        await store.EndRunAsync(id, token, DeadLetters.Node, RunOutcome.Cancelled(), Ct);
        var found = (await store.DeleteJobAsync(id, "operator", Ct))?.Job;

        found!.State.Should().Be(JobState.Cancelled);
        (await store.GetJobAsync(id, Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-31")]
    public async Task Delete_ForAnIdNoJobHas_ReturnsNull_RejectsANullId_AndHonoursCancellation()
    {
        var (store, _) = NewStore();
        var id = (await store.CreateJobAsync(DeadLetters.Plain(), "client", Ct)).JobId;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        (await store.DeleteJobAsync(new JobId("no-such-job"), "operator", Ct)).Should().BeNull();
        await FluentActions.Awaiting(() => store.DeleteJobAsync(null!, "operator", Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.DeleteJobAsync(id, "operator", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await store.GetJobAsync(id, Ct)).Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "INV-130")]
    public async Task DeleteRacingTheClaim_EndsRemovedAndNeverClaimed_OrProcessingAndRefused()
    {
        for (var round = 0; round < 200; round++)
        {
            var (store, _) = NewStore();
            var id = (await store.CreateJobAsync(DeadLetters.Plain(), "client", Ct)).JobId;
            var random = new Random(round);
            var (claimSpin, deleteSpin) = (random.Next(2000), random.Next(2000));
            using var start = new Barrier(2);

            var claim = Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    Thread.SpinWait(claimSpin);
                    return store.ClaimJobAsync(Claim(), Ct);
                },
                Ct);
            var delete = Task.Run(
                () =>
                {
                    start.SignalAndWait(Ct);
                    Thread.SpinWait(deleteSpin);
                    return store.DeleteJobAsync(id, "operator", Ct);
                },
                Ct);
            var (claimed, found) = (await claim, await delete);

            if (claimed is null)
            {
                found!.Job.State.Should().Be(JobState.Enqueued, $"round {round}: the delete came first");
                (await store.GetJobAsync(id, Ct)).Should().BeNull($"round {round}");
            }
            else
            {
                (claimed.Job.Id, found!.Job.State).Should().Be((id, JobState.Processing), $"round {round}: a claimed job is never removed");
                store.Job(id).State.Should().Be(JobState.Processing, $"round {round}");
                (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull($"round {round}");
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-130")]
    [Trait("Req", "REQ-144")]
    public async Task Property_NoDeleteEverRemovesAProcessingJob_AndEveryOtherDeleteRemovesItsJob()
    {
        var deletes = new Dictionary<JobState, int>();
        await RandomCases.ForAllAsync(60, async random =>
        {
            var (store, clock) = NewStore();
            var tokens = new Dictionary<JobId, string>();
            var ids = new List<JobId>();
            for (var step = 0; step < 60; step++)
            {
                var live = new List<JobInfo>();
                foreach (var known in ids)
                {
                    if (await store.GetJobAsync(known, Ct) is { } job)
                    {
                        live.Add(job);
                    }
                }

                JobInfo? Pick(params JobState[] states)
                {
                    var candidates = live.Where(job => states.Length == 0 || states.Contains(job.State)).ToList();
                    return candidates.Count == 0 ? null : random.Pick(candidates);
                }

                switch (random.Next(10))
                {
                    case 0 or 1:
                        ids.Add((await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: random.Next(1, 4)), "client", Ct)).JobId);
                        break;
                    case 2 or 3:
                        if (await store.ClaimJobAsync(Claim(), Ct) is { } claimed)
                        {
                            tokens[claimed.Job.Id] = claimed.LeaseToken;
                        }

                        break;
                    case 4 when Pick(JobState.Processing) is { } running:
                        if (random.Chance())
                        {
                            await store.EndRunAsync(running.Id, tokens[running.Id], "node-a", RunOutcome.Succeeded(), Ct);
                        }
                        else
                        {
                            var last = running.Attempt >= running.MaxAttempts;
                            await store.EndRunAsync(running.Id, tokens[running.Id], "node-a", RunOutcome.Failed(DeadLetters.Failure, last ? null : TimeSpan.FromMinutes(1), last ? JobTransitionReason.AttemptsExhausted : JobTransitionReason.Failed), Ct);
                        }

                        break;
                    case 5 when Pick() is { } cancelled:
                        await store.CancelJobAsync(cancelled.Id, "operator", Ct);
                        break;
                    case 6 when Pick(JobState.Processing) is { CancellationRequested: true } running:
                        await store.EndRunAsync(running.Id, tokens[running.Id], "node-a", RunOutcome.Cancelled(), Ct);
                        break;
                    case 7:
                        clock.Now += DeadLetters.Lease + TimeSpan.FromSeconds(1);
                        await store.RecoverExpiredLeasesAsync(100, "node-b", Ct);
                        await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "node-b", Ct);
                        break;
                    default:
                        if (Pick() is { } target)
                        {
                            var before = store.Job(target.Id);
                            var found = (await store.DeleteJobAsync(target.Id, "operator", Ct))?.Job;
                            found!.State.Should().Be(before.State);
                            deletes[before.State] = deletes.GetValueOrDefault(before.State) + 1;
                            if (before.State == JobState.Processing)
                            {
                                store.Job(target.Id).Should().BeEquivalentTo(before, $"step {step}: a processing job is never deleted");
                            }
                            else
                            {
                                (await store.GetJobAsync(target.Id, Ct)).Should().BeNull($"step {step}: a {before.State} job is deleted");
                            }
                        }

                        break;
                }
            }
        });

        deletes.GetValueOrDefault(JobState.Processing).Should().BeGreaterThan(20, "the runs must often try to delete a processing job");
        deletes.Keys.Should().Contain([JobState.Enqueued, JobState.Failed, JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled]);
    }

    private static (InMemoryJobStore Store, ManualClock Clock) NewStore()
    {
        var clock = new ManualClock(JobNode.Start);
        return (new InMemoryJobStore(clock), clock);
    }

    private static JobClaim Claim(string node = "node-a") => new(node, ["default"], ["PlainJob"], DeadLetters.Lease);

    /// <summary>
    /// A job holding <see cref="_key"/> brought into <paramref name="state"/> through the store's own operations, with a
    /// state history and entries in two indexes. A job that ran keeps parameters and a captured log line its run wrote too;
    /// a scheduled or unroutable one never ran, and an awaiting one is written directly, with no history, as nothing
    /// creates one yet.
    /// </summary>
    /// <returns>The job's id, and the lease token of its claim when it ran.</returns>
    private static async Task<(JobId Id, string? LeaseToken)> InStateAsync(InMemoryJobStore store, ManualClock clock, JobState state)
    {
        JobId id;
        string? token = null;
        switch (state)
        {
            case JobState.Awaiting:
                id = store.InsertForTest(Keyed(), JobState.Awaiting, parameters: _cursor);
                break;
            case JobState.Scheduled:
                id = (await store.CreateJobAsync(Keyed(scheduledAt: JobNode.Start.AddDays(1)), "client", Ct)).JobId;
                break;
            case JobState.Unroutable:
                id = (await store.CreateJobAsync(Keyed(), "client", Ct)).JobId;
                clock.Now += TimeSpan.FromMinutes(2);
                (await store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), 100, "node-a", Ct)).Should().ContainSingle();
                break;
            default:
                (id, token) = await DeadLetters.ClaimedAsync(store, Keyed(), parameters: _cursor);
                await CapturedLog.AppendAsync(store, id, token, "attempt 1 started");
                await EndRunAsync(store, id, token, state);
                store.Job(id).Parameters.Should().BeEquivalentTo(_cursor);
                break;
        }

        await store.AddAsync(id, IJobIndex.TagIndex, _tag, Ct);
        await store.AddAsync(id, "correlation", "order-7", Ct);
        store.Job(id).State.Should().Be(state);
        if (state != JobState.Awaiting)
        {
            store.History(id).Should().NotBeEmpty();
        }

        return (id, token);
    }

    private static async Task EndRunAsync(InMemoryJobStore store, JobId id, string token, JobState state)
    {
        var ended = state switch
        {
            JobState.Processing => true,
            JobState.Enqueued => await store.EndRunAsync(id, token, "node-a", RunOutcome.HandedBack, Ct) is not null,
            JobState.Succeeded => await store.EndRunAsync(id, token, "node-a", RunOutcome.Succeeded(_cursor), Ct) is not null,
            JobState.Failed => await store.EndRunAsync(id, token, "node-a", RunOutcome.Failed(DeadLetters.Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed, _cursor), Ct) is not null,
            JobState.DeadLettered => await store.EndRunAsync(id, token, "node-a", RunOutcome.Failed(DeadLetters.Failure, null, JobTransitionReason.AttemptsExhausted, _cursor), Ct) is not null,
            JobState.Cancelled => (await store.CancelJobAsync(id, "operator", Ct)) is not null
                && await store.EndRunAsync(id, token, "node-a", RunOutcome.Cancelled(parameters: _cursor), Ct) is not null,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
        };
        ended.Should().BeTrue();
    }

    private static NewJob Keyed(DateTimeOffset? scheduledAt = null) => new("PlainJob", "{}", "default", scheduledAt: scheduledAt, uniqueKey: _key);
}
