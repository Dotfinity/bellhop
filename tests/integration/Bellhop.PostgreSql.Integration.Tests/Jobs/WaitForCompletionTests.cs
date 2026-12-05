using Bellhop.Jobs;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Waiting on PostgreSQL for a job that another node finishes: the waiting node is not told, and returns at the outcome
/// it reads at its next poll. Each node has a store and a fake clock of its own, moved on in the background.
/// </summary>
public sealed class WaitForCompletionTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> Outcomes => new(JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled);

    [Theory]
    [Trait("Req", "REQ-155")]
    [Trait("Req", "TECH-12")]
    [MemberData(nameof(Outcomes))]
    public async Task AJobFinishedOnTheOtherNode_EndsTheWaitAtThatOutcome(JobState outcome)
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        await using var runningStore = await db.CreateMigratedStoreAsync();
        await using var waitingStore = await db.CreateMigratedStoreAsync();
        await using var running = await JobNode.StartAsync(
            runningStore, worker: true, clock: now, configure: b => b.AddJob<AlwaysFailingJob, AlwaysFailingJobHandler>());
        await using var waiting = await JobNode.StartAsync(waitingStore, clock: now, configure: b => b.AddJob<AlwaysFailingJob, AlwaysFailingJobHandler>());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pacing = Task.Run(
            async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    running.Clock.Advance(running.PollInterval);
                    waiting.Clock.Advance(TimeSpan.FromMilliseconds(100));
                    await Task.Delay(5, CancellationToken.None);
                }
            },
            CancellationToken.None);
        try
        {
            var id = outcome switch
            {
                JobState.Succeeded => (await waiting.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId,
                JobState.DeadLettered => (await waiting.Client.EnqueueAsync(new AlwaysFailingJob(), new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId,
                _ => (await waiting.Client.ScheduleAsync(new PlainJob("a", 1), TimeSpan.FromDays(1), ct: Ct)).JobId,
            };
            var wait = waiting.Client.WaitForCompletionAsync(id, TimeSpan.FromHours(1), Ct);
            if (outcome == JobState.Cancelled)
            {
                (await running.Client.CancelAsync(id, Ct)).Should().Be(JobState.Cancelled);
            }

            var job = await wait.WaitAsync(TimeSpan.FromSeconds(30), Ct);

            (job!.Id, job.State).Should().Be((id, outcome));
            (await runningStore.GetJobHistoryAsync(id, Ct))![^1].Node.Should().Be(running.Id, "the other node finished it");
        }
        finally
        {
            await stop.CancelAsync();
            await pacing;
        }
    }

    public sealed record AlwaysFailingJob : IJob;

    public sealed class AlwaysFailingJobHandler : IJobHandler<AlwaysFailingJob>
    {
        public Task HandleAsync(AlwaysFailingJob job, JobContext ctx, CancellationToken ct) => throw new InvalidOperationException("it always fails");
    }
}
