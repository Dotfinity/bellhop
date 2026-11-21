using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// Continuations and chains on real nodes on PostgreSQL: a client node adds them, and a worker node on a store of its
/// own runs the parents, as two processes would. Released continuations go to a queue no worker drains, so they stay
/// enqueued where the test can see them.
/// </summary>
public sealed class ContinuationNodeTests(PostgresServer server)
{
    private static readonly EnqueueOptions InElsewhere = new() { Queue = "elsewhere" };

    private static readonly EnqueueOptions OneAttempt = new() { MaxAttempts = 1 };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-108")]
    [Trait("Req", "REQ-170")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "TECH-37")]
    public async Task Scn108_AnOnFailureContinuation_IsEnqueued_WhenItsParentIsDeadLettered()
    {
        await using var nodes = await Nodes.CreateAsync(server);
        var p = (await nodes.Client.Client.EnqueueAsync(new ContinuationStepJob("p", FailTimes: 1), OneAttempt, Ct)).JobId;
        var c = (await nodes.Client.Client.ContinueWithAsync(p, new ContinuationStepJob("c"), ContinuationCondition.OnFailure, InElsewhere, Ct)).JobId;
        (await nodes.JobAsync(c)).State.Should().Be(JobState.Awaiting);

        var worker = await nodes.StartWorkerAsync();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(p)).State == JobState.DeadLettered, "p was claimed and dead-lettered");

        ((await nodes.JobAsync(p)).State, (await nodes.JobAsync(c)).State).Should().Be((JobState.DeadLettered, JobState.Enqueued));
        var released = (await nodes.HistoryAsync(c))[^1];
        (released.From, released.To, released.Reason, released.Node)
            .Should().Be((JobState.Awaiting, JobState.Enqueued, JobTransitionReason.ParentDeadLettered, worker.Id));
    }

    [Fact]
    [Trait("Req", "SCN-109")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "TECH-37")]
    public async Task Scn109_AnOnSuccessContinuation_IsNeverEnqueued_WhenItsParentIsDeadLettered()
    {
        await using var nodes = await Nodes.CreateAsync(server);
        var p = (await nodes.Client.Client.EnqueueAsync(new ContinuationStepJob("p", FailTimes: 1), OneAttempt, Ct)).JobId;
        var c = (await nodes.Client.Client.ContinueWithAsync(p, new ContinuationStepJob("c"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        var worker = await nodes.StartWorkerAsync();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(p)).State == JobState.DeadLettered, "p was claimed and dead-lettered");
        await worker.RunPromotionAsync();
        await worker.RunRecoveryAsync();

        (await nodes.JobAsync(c)).State.Should().Be(JobState.Awaiting, "an OnSuccess continuation is released only by its parent's success");
        (await nodes.HistoryAsync(c)).Should().ContainSingle().Which.To.Should().Be(JobState.Awaiting);
        nodes.Runs.Of("c").Should().Be(0, "it never ran");
    }

    [Fact]
    [Trait("Req", "SCN-118")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "TECH-37")]
    public async Task Scn118_CancellingAScheduledParent_CancelsItsOnCompletionContinuation_WhichIsNeverEnqueued()
    {
        await using var nodes = await Nodes.CreateAsync(server);
        var p = (await nodes.Client.Client.ScheduleAsync(new ContinuationStepJob("p"), TimeSpan.FromDays(1), ct: Ct)).JobId;
        var c = (await nodes.Client.Client.ContinueWithAsync(p, new ContinuationStepJob("c"), ContinuationCondition.OnCompletion, ct: Ct)).JobId;
        (await nodes.JobAsync(c)).State.Should().Be(JobState.Awaiting);

        (await nodes.Client.Client.CancelAsync(p, Ct)).Should().Be(JobState.Cancelled);

        ((await nodes.JobAsync(p)).State, (await nodes.JobAsync(c)).State).Should().Be((JobState.Cancelled, JobState.Cancelled));
        (await nodes.HistoryAsync(c)).Select(t => (t.From, t.To, t.Reason)).Should().Equal(
            (null, JobState.Awaiting, JobTransitionReason.Created), (JobState.Awaiting, JobState.Cancelled, JobTransitionReason.ParentCancelled));
    }

    [Fact]
    [Trait("Req", "SCN-121")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "TECH-37")]
    public async Task Scn121_RequeuingADeadLetteredChainStep_RevivesTheChain_WithoutTheOperatorTouchingTheNextStep()
    {
        await using var nodes = await Nodes.CreateAsync(server);
        var steps = await nodes.Client.Client.ChainAsync(
            [new ChainStep(new ContinuationStepJob("import", FailTimes: 1), OneAttempt), new ChainStep(new ContinuationStepJob("report"), InElsewhere)],
            Ct);
        var (import, report) = (steps[0].JobId, steps[1].JobId);
        ((await nodes.JobAsync(import)).State, (await nodes.JobAsync(report)).State).Should().Be((JobState.Enqueued, JobState.Awaiting));

        var worker = await nodes.StartWorkerAsync();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(import)).State == JobState.DeadLettered, "import threw and was dead-lettered");
        (await nodes.JobAsync(report)).State.Should().Be(JobState.Awaiting, "a dead-lettered step leaves the rest of the chain awaiting");

        (await nodes.Client.Client.RequeueAsync(import, Ct)).Should().BeTrue();
        await nodes.RunUntilAsync(async () => (await nodes.JobAsync(import)).State == JobState.Succeeded, "import was claimed again and succeeded");

        (await nodes.JobAsync(report)).State.Should().Be(JobState.Enqueued);
        var released = (await nodes.HistoryAsync(report))[^1];
        (released.From, released.To, released.Reason, released.Node)
            .Should().Be((JobState.Awaiting, JobState.Enqueued, JobTransitionReason.ParentSucceeded, worker.Id));
        nodes.Runs.Of("import").Should().Be(2);
    }

    [Fact]
    [Trait("Req", "SCN-123")]
    [Trait("Req", "INV-138")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    public async Task Scn123_AContinuationOfAParentRemovedByRetention_IsRefused_NamingTheParent_AndNothingIsStored()
    {
        await using var nodes = await Nodes.CreateAsync(server);
        var j1 = await PostgresJobs.InStateAsync(nodes.Db, nodes.Reader, JobState.Succeeded);
        await nodes.Db.ExecuteAsync($"UPDATE bellhop.job_transitions SET at = at - interval '8 days' WHERE job_id = {PostgresJobs.Number(j1)}");
        var week = TimeSpan.FromDays(7);
        (await nodes.Reader.RemoveExpiredJobsAsync(week, week, week, 100, Ct)).Select(j => j.Id).Should().Equal(j1);

        var add = () => nodes.Client.Client.ContinueWithAsync(j1, new ContinuationStepJob("c"), ContinuationCondition.OnSuccess, ct: Ct);

        var refused = (await add.Should().ThrowAsync<ParentJobNotFoundException>()).Which;
        refused.ParentId.Should().Be(j1);
        refused.Message.Should().Contain(j1.Value);
        (await nodes.Db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0, "nothing is stored");
        nodes.ClientEvents.All.Should().BeEmpty("no job was created");
    }

    [Fact]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "TECH-37")]
    public async Task AParentsSuccessOnTheWorkerNode_RaisesOnCancelledForItsOnFailureContinuation_OnThatNodeOnly_Once_AfterTheCommit()
    {
        await using var nodes = await Nodes.CreateAsync(server);
        var p = (await nodes.Client.Client.EnqueueAsync(new ContinuationStepJob("p"), ct: Ct)).JobId;
        var notMet = (await nodes.Client.Client.ContinueWithAsync(p, new ContinuationStepJob("not-met"), ContinuationCondition.OnFailure, ct: Ct)).JobId;
        var below = (await nodes.Client.Client.ContinueWithAsync(notMet, new ContinuationStepJob("below"), ContinuationCondition.OnSuccess, ct: Ct)).JobId;

        var worker = await nodes.StartWorkerAsync();
        await nodes.RunUntilAsync(
            () => Task.FromResult(nodes.WorkerEvents.Of(below).Count > 0), "the worker raised the continuations' cancellations");
        await worker.RunRecoveryAsync();

        foreach (var id in new[] { notMet, below })
        {
            nodes.WorkerEvents.Of(id).Should().Equal(
                [("OnCancelled", worker.Id, (JobState?)JobState.Cancelled)],
                "job {0} is cancelled by the worker's write, raised once there, and read cancelled by another session as it is raised", id);
            nodes.ClientEvents.Of(id).Should().Equal([("OnEnqueued", nodes.Client.Id, (JobState?)JobState.Awaiting)], "the client only created it");
        }

        var order = nodes.WorkerEvents.All.Select(e => (e.Event, e.JobId)).ToList();
        order.IndexOf(("OnCancelled", notMet)).Should().BeGreaterThan(order.IndexOf(("OnSucceeded", p)), "the parent's own event comes first");
        order.IndexOf(("OnCancelled", below)).Should().BeGreaterThan(order.IndexOf(("OnCancelled", notMet)));
        nodes.ClientEvents.All.Should().NotContain(e => e.Event == "OnCancelled", "the client node made no transition of the parent");
    }

    /// <summary>
    /// A client node on one store, and a worker node, started on demand, on another; both register the step job and record
    /// their events, and a third store reads what they wrote.
    /// </summary>
    private sealed class Nodes : IAsyncDisposable
    {
        private readonly PostgreSqlJobStore _clientStore;
        private readonly PostgreSqlJobStore _workerStore;
        private readonly DateTimeOffset _now;
        private JobNode? _worker;

        private Nodes(TestDatabase db, PostgreSqlJobStore clientStore, PostgreSqlJobStore workerStore, PostgreSqlJobStore reader, DateTimeOffset now)
        {
            Db = db;
            _clientStore = clientStore;
            _workerStore = workerStore;
            Reader = reader;
            _now = now;
            ClientEvents = new CommittedEventLog(reader);
            WorkerEvents = new CommittedEventLog(reader);
        }

        public TestDatabase Db { get; }

        public PostgreSqlJobStore Reader { get; }

        public ContinuationRuns Runs { get; } = new();

        public CommittedEventLog ClientEvents { get; }

        public CommittedEventLog WorkerEvents { get; }

        public JobNode Client { get; private set; } = null!;

        public static async Task<Nodes> CreateAsync(PostgresServer server)
        {
            var db = await server.CreateDatabaseAsync();
            var nodes = new Nodes(db, await db.CreateMigratedStoreAsync(), db.CreateStore(), db.CreateStore(), await db.NowAsync());
            nodes.Client = await JobNode.StartAsync(nodes._clientStore, configure: nodes.Jobs(nodes.ClientEvents), clock: nodes._now);
            return nodes;
        }

        public async Task<JobNode> StartWorkerAsync()
        {
            _worker = await JobNode.StartAsync(_workerStore, worker: true, configure: Jobs(WorkerEvents), clock: _now);
            return _worker;
        }

        /// <summary>Moves the worker's clock on by its PollInterval until the condition holds.</summary>
        public Task RunUntilAsync(Func<Task<bool>> condition, string what) =>
            Polling.UntilAsync(
                async () =>
                {
                    _worker!.Clock.Advance(_worker.PollInterval);
                    return await condition();
                },
                what);

        public async Task<JobInfo> JobAsync(JobId id) => (await Reader.GetJobAsync(id, Ct))!;

        public async Task<IReadOnlyList<JobTransition>> HistoryAsync(JobId id) => (await Reader.GetJobHistoryAsync(id, Ct))!;

        public async ValueTask DisposeAsync()
        {
            if (_worker is not null)
            {
                await _worker.DisposeAsync();
            }

            await Client.DisposeAsync();
            await _workerStore.DisposeAsync();
            await _clientStore.DisposeAsync();
            await Reader.DisposeAsync();
            await Db.DisposeAsync();
        }

        private Action<BellhopBuilder> Jobs(CommittedEventLog events) => bellhop =>
        {
            bellhop.Services.AddSingleton(Runs);
            bellhop.Services.AddSingleton(events);
            bellhop.Services.AddSingleton<IJobEvents, CommittedEventRecorder>();
            bellhop.AddJob<ContinuationStepJob, ContinuationStepJobHandler>();
        };
    }
}
