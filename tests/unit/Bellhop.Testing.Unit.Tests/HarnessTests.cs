using Bellhop.Jobs;
using Bellhop.Queues;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Testing.Tests;

/// <summary>
/// The harness as an application's tests use it: jobs and handlers registered as in AddBellhop, the application's
/// services replaced by fakes, jobs enqueued through IJobClient and drained in the test's own calls.
/// </summary>
public sealed class HarnessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<BellhopTestHarness> StartWelcomeAsync(RecordingEmailSender sender) =>
        BellhopTestHarness.StartAsync(
            bellhop => bellhop.AddJob<SendWelcomeEmail, SendWelcomeEmailHandler>().AddJob<OtherJob, OtherJobHandler>(),
            services => services.AddSingleton<IEmailSender>(sender),
            ct: Ct);

    private static Task<BellhopTestHarness> StartScriptedAsync(Script script, Action<BellhopBuilder>? configure = null) =>
        BellhopTestHarness.StartAsync(
            bellhop =>
            {
                bellhop.AddJob<ScriptedJob, ScriptedJobHandler>();
                configure?.Invoke(bellhop);
            },
            services => services.AddSingleton(script),
            ct: Ct);

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task Enqueued_ContainsSingle_PassesForTheOneJobEnqueued_AndFailsForNoneOrTwo()
    {
        var userId = Guid.NewGuid();
        await using var harness = await StartWelcomeAsync(new RecordingEmailSender());

        FluentActions.Invoking(() => harness.Enqueued<SendWelcomeEmail>().Should().ContainSingle())
            .Should().Throw<Exception>("no job was enqueued yet");

        await harness.Client.EnqueueAsync(new SendWelcomeEmail(userId), ct: Ct);
        await harness.Client.EnqueueAsync(new OtherJob("not a welcome email"), ct: Ct);

        harness.Enqueued<SendWelcomeEmail>().Should().ContainSingle(job => job.UserId == userId);
        harness.Enqueued<OtherJob>().Should().ContainSingle(job => job.Text == "not a welcome email");

        await harness.Client.EnqueueAsync(new SendWelcomeEmail(Guid.NewGuid()), ct: Ct);

        FluentActions.Invoking(() => harness.Enqueued<SendWelcomeEmail>().Should().ContainSingle(job => job.UserId != Guid.Empty))
            .Should().Throw<Exception>("two jobs of the type were enqueued");
        harness.Enqueued<IJob>().Should().HaveCount(3, "a type the jobs implement finds them all");
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task RunPending_RunsEveryPendingJob_BeforeItsTaskCompletes_AndLeavesNothingRunning()
    {
        var sender = new RecordingEmailSender();
        await using var harness = await StartWelcomeAsync(sender);
        var users = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        await harness.Client.EnqueueAsync(new SendWelcomeEmail(users[0]), ct: Ct);
        await harness.Client.EnqueueAsync(new SendWelcomeEmail(users[1]), new EnqueueOptions { Queue = "emails" }, Ct);
        await harness.Client.EnqueueAsync(new SendWelcomeEmail(users[2]), new EnqueueOptions { Priority = 9 }, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);
        sender.Sent.Should().BeEmpty("nothing runs until the test drains the jobs");

        await harness.RunPendingAsync(Ct);

        sender.Sent.Should().Equal([users[2], users[0], users[1]], "one at a time: queues in name order, and by priority within each");
        harness.Jobs<SendWelcomeEmail>().Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));

        var before = harness.Jobs<IJob>();
        harness.Time.Advance(TimeSpan.FromDays(1));
        await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);
        harness.Jobs<IJob>().Should().BeEquivalentTo(before, "no Bellhop work runs in the background, however the clock moves");
        sender.Sent.Should().HaveCount(3);
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "TECH-43")]
    public async Task TheSameTest_RunTwice_RunsTheSameJobsInTheSameOrder_WithTheSameOutcomes()
    {
        var first = await RunScenarioAsync();
        var second = await RunScenarioAsync();

        second.Runs.Should().Equal(first.Runs);
        second.Histories.Should().Equal(first.Histories);
        first.Runs.Should().HaveCountGreaterThan(10, "the scenario ran jobs, children and retries");

        static async Task<(List<string> Runs, List<string> Histories)> RunScenarioAsync()
        {
            var script = new Script();
            await using var harness = await StartScriptedAsync(script);
            script.Throw(3, new InvalidOperationException("the third key fails"));
            script.On(4, async (_, _, client, ct) =>
            {
                await client.EnqueueAsync(new ScriptedJob(40), ct: ct);
                await client.EnqueueAsync(new ScriptedJob(41), new EnqueueOptions { Priority = 1 }, ct);
            });
            for (var key = 1; key <= 6; key++)
            {
                await harness.Client.EnqueueAsync(new ScriptedJob(key), new EnqueueOptions { Queue = key % 2 == 0 ? "even" : "odd", Priority = key % 3 }, Ct);
            }

            await harness.Client.ScheduleAsync(new ScriptedJob(7), TimeSpan.FromMinutes(2), ct: Ct);
            await harness.RunPendingAsync(Ct);
            await harness.AdvanceTimeAsync(TimeSpan.FromHours(1), Ct);

            var histories = new List<string>();
            foreach (var job in harness.Jobs<IJob>())
            {
                var history = await harness.Store.GetJobHistoryAsync(job.Id, Ct);
                histories.Add($"{job.Id} {job.State} {job.Attempt} " + string.Join(", ", history!.Select(t => $"{t.From}>{t.To} {t.Reason} {t.At:O}")));
            }

            return ([.. script.Runs.Select(run => $"{run.Key} {run.JobId} {run.Attempt}")], histories);
        }
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task AJobScheduledAnHourAhead_DoesNotRunOnRunPending_ButRunsAfterTheTimeIsAdvancedPastIt()
    {
        var sender = new RecordingEmailSender();
        await using var harness = await StartWelcomeAsync(sender);
        var userId = Guid.NewGuid();
        await harness.Client.ScheduleAsync(new SendWelcomeEmail(userId), TimeSpan.FromHours(1), ct: Ct);

        await harness.RunPendingAsync(Ct);
        sender.Sent.Should().BeEmpty();
        harness.Jobs<SendWelcomeEmail>().Should().ContainSingle(job => job.State == JobState.Scheduled);

        await harness.AdvanceTimeAsync(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1), Ct);
        await harness.RunPendingAsync(Ct);

        sender.Sent.Should().Equal(userId);
        harness.Jobs<SendWelcomeEmail>().Should().ContainSingle(job => job.State == JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "NFR-53")]
    public async Task TwoHarnesses_InOneProcess_ShareNoJobsAndNoTime()
    {
        var leftSender = new RecordingEmailSender();
        var rightSender = new RecordingEmailSender();
        await using var left = await StartWelcomeAsync(leftSender);
        await using var right = await StartWelcomeAsync(rightSender);
        var leftUser = Guid.NewGuid();

        await left.Client.EnqueueAsync(new SendWelcomeEmail(leftUser), ct: Ct);
        await right.Client.ScheduleAsync(new SendWelcomeEmail(Guid.NewGuid()), TimeSpan.FromMinutes(5), ct: Ct);
        await left.AdvanceTimeAsync(TimeSpan.FromHours(2), Ct);
        await right.RunPendingAsync(Ct);

        left.Enqueued<SendWelcomeEmail>().Should().ContainSingle(job => job.UserId == leftUser);
        right.Enqueued<SendWelcomeEmail>().Should().ContainSingle(job => job.UserId != leftUser);
        (leftSender.Sent.Count, rightSender.Sent.Count).Should().Be((1, 0), "the right harness's clock did not move");
        (left.Time.GetUtcNow() - right.Time.GetUtcNow()).Should().Be(TimeSpan.FromHours(2));
        right.Jobs<SendWelcomeEmail>().Should().ContainSingle(job => job.State == JobState.Scheduled);
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "NFR-53")]
    public async Task TwoHarnesses_DrivenAtTheSameTime_EachRunsAndSeesOnlyItsOwnJobs()
    {
        const int Rounds = 4;
        const int PerRound = 25;
        var scripts = new[] { new Script(), new Script() };
        await using var left = await StartScriptedAsync(scripts[0]);
        await using var right = await StartScriptedAsync(scripts[1]);
        var harnesses = new[] { left, right };
        var starts = harnesses.Select(h => h.Time.GetUtcNow()).ToArray();

        // A job of each side waits in its handler for the other side's, so both drains are running at once, in every
        // round's RunPendingAsync and AdvanceTimeAsync alike.
        var arrivals = Enumerable.Range(0, 2 * Rounds * 2)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        Task MeetAsync(int side, int meeting, CancellationToken ct)
        {
            arrivals[(side * Rounds * 2) + meeting].TrySetResult();
            return arrivals[((1 - side) * Rounds * 2) + meeting].Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }

        static int KeyOf(int side, int round, int index) => ((side + 1) * 100_000) + (round * 1_000) + index;

        async Task<List<int>> DriveAsync(int side)
        {
            var harness = harnesses[side];
            var own = new List<int>();
            for (var round = 0; round < Rounds; round++)
            {
                var meeting = round * 2;
                scripts[side].On(KeyOf(side, round, 0), (_, _, _, ct) => MeetAsync(side, meeting, ct));
                scripts[side].On(KeyOf(side, round, 1), (_, _, _, ct) => MeetAsync(side, meeting + 1, ct));
                for (var index = 0; index < PerRound; index++)
                {
                    var key = KeyOf(side, round, index);
                    own.Add(key);
                    if (index % 2 == 0)
                    {
                        await harness.Client.EnqueueAsync(new ScriptedJob(key), ct: Ct);
                    }
                    else
                    {
                        await harness.Client.ScheduleAsync(new ScriptedJob(key), TimeSpan.FromMinutes(1), ct: Ct);
                    }
                }

                await harness.RunPendingAsync(Ct);
                await harness.AdvanceTimeAsync(TimeSpan.FromMinutes(2), Ct);
            }

            return own;
        }

        var keys = await Task.WhenAll(Task.Run(() => DriveAsync(0), Ct), Task.Run(() => DriveAsync(1), Ct));

        keys[0].Should().NotIntersectWith(keys[1]);
        for (var side = 0; side < 2; side++)
        {
            var harness = harnesses[side];
            scripts[side].Runs.Select(run => run.Key).Should().BeEquivalentTo(keys[side], "each side's handler ran each of its own jobs once, and none of the other's");
            harness.Enqueued<ScriptedJob>().Select(job => job.Key).Should().BeEquivalentTo(keys[side]);
            harness.Enqueued<IJob>().Should().HaveCount(Rounds * PerRound, "the other side's jobs are not in this store");
            harness.Jobs<ScriptedJob>().Should().HaveCount(Rounds * PerRound)
                .And.AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
            harness.Time.GetUtcNow().Should().Be(starts[side] + (Rounds * TimeSpan.FromMinutes(2)), "each clock moved only by its own advances");
        }

        arrivals.Should().AllSatisfy(arrival => arrival.Task.IsCompletedSuccessfully.Should().BeTrue());
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task RunPending_AlsoRunsTheJobsThatTheDrainedJobsEnqueue_InTheSameCall()
    {
        var script = new Script();
        await using var harness = await StartScriptedAsync(script);
        script.On(1, (_, _, client, ct) => client.EnqueueAsync(new ScriptedJob(2), ct: ct));
        script.On(2, (_, _, client, ct) => client.EnqueueAsync(new ScriptedJob(3), ct: ct));
        await harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct);

        await harness.RunPendingAsync(Ct);

        script.Runs.Select(run => run.Key).Should().Equal(1, 2, 3);
        harness.Jobs<ScriptedJob>().Should().AllSatisfy(job => job.State.Should().Be(JobState.Succeeded));
        harness.Jobs<ScriptedJob>()[1].ParentId.Should().Be(harness.Jobs<ScriptedJob>()[0].Id, "a job a handler enqueues is its child");
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "TECH-103")]
    public async Task AFailingJob_StaysOnItsRetryPath_WithoutRunPendingThrowing_AndRetriesAtExactlyItsDelay()
    {
        var script = new Script();
        await using var harness = await StartScriptedAsync(script, bellhop => bellhop.Configure(o => o.RetryDelays = [TimeSpan.FromSeconds(10)]));
        var failure = new InvalidOperationException("not yet");
        script.Throw(1, failure);
        var id = (await harness.Client.EnqueueAsync(new ScriptedJob(1), new EnqueueOptions { MaxAttempts = 2 }, Ct)).JobId;
        var start = harness.Time.GetUtcNow();

        await harness.RunPendingAsync(Ct);

        var failed = (await harness.Client.GetAsync(id, Ct))!;
        (failed.State, failed.Attempt, failed.RetryAt).Should().Be((JobState.Failed, 1, start + TimeSpan.FromSeconds(10)), "a harness retries without jitter");
        (await harness.Store.GetJobHistoryAsync(id, Ct))![^1].Failure!.Message.Should().Be("not yet");

        await harness.AdvanceTimeAsync(TimeSpan.FromSeconds(9), Ct);
        script.RunsOf(1).Should().Be(1);
        await harness.AdvanceTimeAsync(TimeSpan.FromHours(1), Ct);

        script.RunsOf(1).Should().Be(2);
        (await harness.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.DeadLettered, "its second attempt was its last");
        harness.Time.GetUtcNow().Should().Be(start + TimeSpan.FromSeconds(9) + TimeSpan.FromHours(1));
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task AJobThatKeepsEnqueuingItself_StopsTheDrain_PastTheRunLimit_AndAnotherCallGoesOn()
    {
        var script = new Script();
        await using var harness = await StartScriptedAsync(script);
        script.On(1, (job, _, client, ct) => client.EnqueueAsync(job, ct: ct));
        await harness.Client.EnqueueAsync(new ScriptedJob(1), ct: Ct);

        var thrown = await FluentActions.Awaiting(() => harness.RunPendingAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Message.Should().Contain("still enqueued");
        script.RunsOf(1).Should().Be(BellhopTestHarness.MaxRunsBeyondPending + 1, "one was pending, and the limit more ran");
        harness.Jobs<ScriptedJob>().Should().ContainSingle(job => job.State == JobState.Enqueued, "the last child is left as it was");

        await FluentActions.Awaiting(() => harness.RunPendingAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();
        script.RunsOf(1).Should().Be((2 * BellhopTestHarness.MaxRunsBeyondPending) + 2);
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task ADrainCalledFromAHandler_Throws_SoThatJobFails_AndTheOuterDrainGoesOn()
    {
        var script = new Script();
        await using var harness = await StartScriptedAsync(script);
        script.On(1, (_, _, _, ct) => harness.RunPendingAsync(ct));
        var id = (await harness.Client.EnqueueAsync(new ScriptedJob(1), new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;
        await harness.Client.EnqueueAsync(new ScriptedJob(2), ct: Ct);

        await harness.RunPendingAsync(Ct);

        (await harness.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.DeadLettered);
        (await harness.Store.GetJobHistoryAsync(id, Ct))![^1].Failure!.Message.Should().Contain("already running jobs");
        script.RunsOf(2).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task APausedQueue_AndAJobWithNoHandler_StayEnqueued_AndRunOnceTheQueueResumes()
    {
        var script = new Script();
        await using var harness = await StartScriptedAsync(script);
        var queues = harness.Services.GetRequiredService<IQueueManager>();
        await queues.PauseAsync("held", Ct);
        await harness.Client.EnqueueAsync(new ScriptedJob(1), new EnqueueOptions { Queue = "held" }, Ct);
        var unhandled = (await harness.Store.CreateJobAsync(new NewJob("no-handler-here", "{}", "default"), null, "another-node", Ct)).JobId;

        await harness.RunPendingAsync(Ct);
        script.RunsOf(1).Should().Be(0);

        await queues.ResumeAsync("held", Ct);
        await harness.RunPendingAsync(Ct);

        script.RunsOf(1).Should().Be(1);
        (await harness.Store.GetJobAsync(unhandled, Ct))!.State.Should().Be(JobState.Enqueued, "no node here has its handler");
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task ADisposedHarness_RefusesEveryCall()
    {
        var harness = await StartScriptedAsync(new Script());
        await harness.DisposeAsync();
        await harness.DisposeAsync();

        await FluentActions.Awaiting(() => harness.RunPendingAsync(Ct)).Should().ThrowAsync<ObjectDisposedException>();
        await FluentActions.Awaiting(() => harness.AdvanceTimeAsync(TimeSpan.FromSeconds(1), Ct)).Should().ThrowAsync<ObjectDisposedException>();
        FluentActions.Invoking(() => harness.Enqueued<ScriptedJob>()).Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task StartAsync_RefusesAnotherStore_AndANegativeAdvance()
    {
        await FluentActions.Awaiting(() => BellhopTestHarness.StartAsync(bellhop => bellhop.UseInMemoryStore(), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>("the harness always uses its own store");

        await using var harness = await StartScriptedAsync(new Script());
        await FluentActions.Awaiting(() => harness.AdvanceTimeAsync(TimeSpan.FromTicks(-1), Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "TECH-103")]
    public async Task StartAsync_RefusesAClockOrStoreTheTestsServicesRegister_AndAClockThatAdvancesByItself()
    {
        var own = new FakeTimeProvider();
        await FluentActions.Awaiting(() => BellhopTestHarness.StartAsync(
                bellhop => bellhop.AddJob<OtherJob, OtherJobHandler>(), services => services.AddSingleton<TimeProvider>(own), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*TimeProvider of their own*");
        await FluentActions.Awaiting(() => BellhopTestHarness.StartAsync(
                bellhop => bellhop.AddJob<OtherJob, OtherJobHandler>(), services => services.AddSingleton<IJobStore>(new InMemoryJobStore(own)), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*job store of their own*");
        await FluentActions.Awaiting(() => BellhopTestHarness.StartAsync(
                bellhop => bellhop.AddJob<OtherJob, OtherJobHandler>(), time: new FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromSeconds(1) }, ct: Ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*AutoAdvanceAmount*");
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task TheHealthCheck_OfAHarness_IsHealthy_ThoughItsWorkerRunsNoLoop()
    {
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop => bellhop.AddJob<OtherJob, OtherJobHandler>(),
            services => services.AddHealthChecks().AddBellhopHealthCheck(),
            ct: Ct);

        var health = harness.Services.GetRequiredService<HealthCheckService>();
        var reports = new List<HealthReport>();
        for (var run = 0; run < 3; run++)
        {
            reports.Add(await health.CheckHealthAsync(Ct));
        }

        reports.Select(r => r.Status).Should().NotContain(HealthStatus.Unhealthy, "no worker loop or heartbeat is expected of a harness");
        reports[^1].Status.Should().Be(HealthStatus.Healthy, "a node reports Healthy after three passing runs in a row");
    }
}
