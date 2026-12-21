using System.Collections.Concurrent;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// The worker's retention cleanup: finished jobs go once their state's retention has passed, in paced batches of at
/// most 500, on every worker node at once and on no other node, with every removal logged.
/// </summary>
public sealed class RetentionCleanupTests
{
    private static readonly DateTimeOffset _ = JobNode.Start;
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, JobState> RetentionOptions => new()
    {
        { nameof(BellhopOptions.RetentionSucceeded), JobState.Succeeded },
        { nameof(BellhopOptions.RetentionCancelled), JobState.Cancelled },
        { nameof(BellhopOptions.RetentionDeadLettered), JobState.DeadLettered },
    };

    [Fact]
    [Trait("Req", "REQ-104")]
    [Trait("Req", "REQ-145")]
    public async Task WithNoRetentionConfigured_SucceededAndCancelledJobsStaySevenDays_AndDeadLettersThirty()
    {
        var (store, storeClock) = NewStore();
        var jobs = await FinishedOfEachStateAsync(store);
        await using var node = await StartAsync(store);
        var options = node.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;
        (options.RetentionSucceeded, options.RetentionCancelled, options.RetentionDeadLettered)
            .Should().Be((TimeSpan.FromDays(7), TimeSpan.FromDays(7), TimeSpan.FromDays(30)));

        storeClock.Now = _.AddDays(7);
        await RunCleanupAsync(node);
        jobs.Values.Should().OnlyContain(id => Stored(store, id), "nothing has been finished for longer than 7 days yet");

        storeClock.Now = _.AddDays(7) + _second;
        await RunCleanupAsync(node);
        (Stored(store, jobs[JobState.Succeeded]), Stored(store, jobs[JobState.Cancelled]), Stored(store, jobs[JobState.DeadLettered]))
            .Should().Be((false, false, true));

        storeClock.Now = _.AddDays(30);
        await RunCleanupAsync(node);
        Stored(store, jobs[JobState.DeadLettered]).Should().BeTrue("a dead letter is kept 30 days");

        storeClock.Now = _.AddDays(30) + _second;
        await RunCleanupAsync(node);
        Stored(store, jobs[JobState.DeadLettered]).Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "REQ-104")]
    [Trait("Req", "REQ-145")]
    [MemberData(nameof(RetentionOptions))]
    public async Task RetentionConfiguredAsOneDay_RemovesThatStatesJobsAfterADay_AndLeavesTheOthersToTheirDefaults(string option, JobState state)
    {
        var (store, storeClock) = NewStore();
        var jobs = await FinishedOfEachStateAsync(store);
        await using var node = await StartAsync(store, configuration: new Dictionary<string, string?> { [$"Bellhop:{option}"] = "1" });

        storeClock.Now = _.AddDays(1) + _second;
        await RunCleanupAsync(node);

        Stored(store, jobs[state]).Should().BeFalse($"{option} is 1 day, a bare number being days");
        jobs.Where(pair => pair.Key != state).Should().OnlyContain(pair => Stored(store, pair.Value), "the other states keep their defaults");

        storeClock.Now = _.AddDays(7) + _second;
        await RunCleanupAsync(node);
        jobs.Where(pair => pair.Key != state).Select(pair => Stored(store, pair.Value))
            .Should().Equal(state == JobState.DeadLettered ? [false, false] : [false, true], "the defaults then apply: 7 days, and 30 for a dead letter");
    }

    [Theory]
    [Trait("Req", "REQ-104")]
    [Trait("Req", "REQ-17")]
    [MemberData(nameof(RetentionOptions))]
    public async Task RetentionSetInCode_WinsOverConfiguration(string option, JobState state)
    {
        var (store, storeClock) = NewStore();
        var jobs = await FinishedOfEachStateAsync(store);
        var property = typeof(BellhopOptions).GetProperty(option)!;
        await using var node = await StartAsync(
            store,
            configure: b => b.Configure(o => property.SetValue(o, TimeSpan.FromDays(3))),
            configuration: new Dictionary<string, string?> { [$"Bellhop:{option}"] = "1" });

        storeClock.Now = _.AddDays(2);
        await RunCleanupAsync(node);
        Stored(store, jobs[state]).Should().BeTrue("the code's 3 days win over the configured 1 day");

        storeClock.Now = _.AddDays(3) + _second;
        await RunCleanupAsync(node);
        Stored(store, jobs[state]).Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "REQ-104")]
    [Trait("Req", "TECH-10")]
    [InlineData("RetentionSucceeded", "00:00:59", "Bellhop:RetentionSucceeded is 00:00:59; it must be at least 1 minute*7-day default*")]
    [InlineData("RetentionCancelled", "-1", "Bellhop:RetentionCancelled is -1.00:00:00; it must be at least 1 minute*")]
    [InlineData("RetentionDeadLettered", "3651", "Bellhop:RetentionDeadLettered is 3651.00:00:00; it must be at most 3650 days*30-day default*")]
    public async Task RetentionOutsideItsBounds_FailsTheHostsStart(string option, string value, string message)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { [$"Bellhop:{option}"] = value });

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
    }

    [Theory]
    [Trait("Req", "REQ-104")]
    [Trait("Req", "TECH-10")]
    [InlineData("00:01:00")]
    [InlineData("3650")]
    public void RetentionAtEitherBound_IsAccepted(string value)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Bellhop:RetentionSucceeded"] = value,
            ["Bellhop:RetentionCancelled"] = value,
            ["Bellhop:RetentionDeadLettered"] = value,
        };

        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), configuration);

        var options = host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;
        var expected = TimeSpan.Parse(value, CultureInfo.InvariantCulture);
        (options.RetentionSucceeded, options.RetentionCancelled, options.RetentionDeadLettered).Should().Be((expected, expected, expected));
    }

    [Fact]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "REQ-145")]
    public async Task MoreThanTwiceTheBatchSize_IsRemovedInBatchesOfAtMost500_EachAfterAPauseOnTheNodesClock()
    {
        var (store, storeClock) = NewStore();
        var ids = Enumerable.Range(0, (2 * RetentionCleanupDuty.BatchSize) + 7)
            .Select(_ => store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Succeeded))
            .ToHashSet();
        storeClock.Now = _.AddDays(8);
        var callStarts = new ConcurrentQueue<DateTimeOffset>();
        var observed = new ObservedStore(store);
        await using var node = JobNode.Create(observed, worker: true, claims: false, clock: _, recordTimers: true, configure: OtherPollInterval);
        observed.BeforeCleanup = () => callStarts.Enqueue(node.Clock.GetUtcNow());
        await node.Host.StartAsync(Ct);
        var pause = RetentionCleanupDuty.BatchPause;

        for (var batch = 1; batch <= 2; batch++)
        {
            await Eventually.Async(() => node.Timers!.StartsOf(pause).Count == batch, $"the pause after batch {batch} started");
            observed.CleanupCalls.Should().Be(batch);
            node.Clock.Advance(pause - TimeSpan.FromTicks(1));
            await Task.Delay(50, Ct);
            observed.CleanupCalls.Should().Be(batch, "the next batch waits for the whole pause");
            node.Clock.Advance(TimeSpan.FromTicks(1));
        }

        await Eventually.Async(() => observed.CleanupCalls == 3, "the third batch ran");
        await Task.Delay(50, Ct);
        observed.CleanupBatches.Select(b => b.Count).Should().Equal(500, 500, 7);
        node.Timers!.StartsOf(pause).Should().HaveCount(2, "a batch that is not full ends the run without a pause");
        var (pauses, starts) = (node.Timers.StartsOf(pause), callStarts.ToList());
        starts[1].Should().BeOnOrAfter(pauses[0] + pause, "the second batch starts a whole pause after the first ended");
        starts[2].Should().BeOnOrAfter(pauses[1] + pause);
        observed.CleanupBatches.SelectMany(b => b).Select(j => j.Id).Should().OnlyHaveUniqueItems().And.BeEquivalentTo(ids);
        var ran = node.Logged("RetentionCleanupRan").Should().ContainSingle().Which;
        (ran.EventId.Id, ran.Level, ran.Value("Succeeded"), ran.Value("Batches")).Should().Be((2142, LogLevel.Information, 1007, 3));
    }

    [Fact]
    [Trait("Req", "REQ-109")]
    public async Task FewerThanTheBatchSize_IsRemovedInOneBatch_AndTheNextRunComesAfterTheInterval()
    {
        var (store, storeClock) = NewStore();
        for (var i = 0; i < 499; i++)
        {
            store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.DeadLettered);
        }

        storeClock.Now = _.AddDays(31);
        await using var node = await StartAsync(store, recordTimers: true);

        await Eventually.Async(() => node.Store.CleanupCalls == 1, "the run at the start ran");
        await Eventually.Async(() => node.Timers!.StartsOf(RetentionCleanupDuty.Interval).Count == 1, "the wait for the next run started");
        node.Store.CleanupBatches.Should().ContainSingle().Which.Should().HaveCount(499);
        node.Timers!.StartsOf(RetentionCleanupDuty.BatchPause).Should().BeEmpty("one batch needs no pause");
        node.Clock.Advance(RetentionCleanupDuty.Interval - TimeSpan.FromTicks(1));
        await Task.Delay(50, Ct);
        node.Store.CleanupCalls.Should().Be(1, "the next run waits a whole minute");
    }

    [Fact]
    [Trait("Req", "INV-118")]
    [Trait("Req", "REQ-145")]
    public async Task EveryRemovedDeadLetter_IsLoggedWithItsIdAndName_AndEveryOtherRemovalAtDebug()
    {
        var (store, storeClock) = NewStore();
        var deadLetters = Enumerable.Range(0, 40)
            .ToDictionary(i => store.InsertForTest(new NewJob($"Report{i}", "{}", "default"), JobState.DeadLettered), i => $"Report{i}");
        var succeeded = Enumerable.Range(0, 5).Select(_ => store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Succeeded)).ToList();
        var cancelled = Enumerable.Range(0, 3).Select(_ => store.InsertForTest(new NewJob("BareJob", "{}", "default"), JobState.Cancelled)).ToList();
        storeClock.Now = _.AddDays(31);

        await using var node = await StartAsync(store);
        await RunCleanupAsync(node);

        var logged = node.Logged("RetentionDeadLetterRemoved");
        logged.Select(e => ((JobId)e.Value("JobId")!, (string)e.Value("JobName")!))
            .Should().BeEquivalentTo(deadLetters.Select(pair => (pair.Key, pair.Value)), "every dead letter removed is logged with its id and name");
        logged.Should().AllSatisfy(entry =>
        {
            (entry.EventId.Id, entry.Level, entry.Value("Node")).Should().Be((2140, LogLevel.Information, node.Id));
            entry.Message.Should().Contain("30.00:00:00").And.Contain(entry.Value("JobId")!.ToString()!);
        });
        var others = node.Logged("RetentionJobRemoved");
        others.Select(e => (JobId)e.Value("JobId")!).Should().BeEquivalentTo(succeeded.Concat(cancelled));
        others.Should().AllSatisfy(entry => (entry.EventId.Id, entry.Level).Should().Be((2141, LogLevel.Debug)));
        others.Where(e => (JobState)e.Value("State")! == JobState.Cancelled).Select(e => (string)e.Value("JobName")!)
            .Should().Equal("BareJob", "BareJob", "BareJob");
        var ran = node.Logged("RetentionCleanupRan").Should().ContainSingle().Which;
        (ran.Value("Succeeded"), ran.Value("Cancelled"), ran.Value("DeadLettered"), ran.Value("Batches")).Should().Be((5, 3, 40, 1));
    }

    [Fact]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-169")]
    public async Task ContinuationsOfADeadLetterRemovedByRetention_AreCancelled_AndReportedOnTheCleaningNode()
    {
        var (store, storeClock) = NewStore();
        var parent = await DeadLetters.CreateAsync(store);
        var c = (await store.CreateContinuationAsync(new NewJob("PlainJob", "{}", "later", parentId: parent), ContinuationCondition.OnSuccess, "client", Ct))!.JobId;
        var below = (await store.CreateContinuationAsync(new NewJob("BareJob", "{}", "later", parentId: c), ContinuationCondition.OnFailure, "client", Ct))!.JobId;
        storeClock.Now = _.AddDays(31);
        var events = new EventLog();
        await using var node = await StartAsync(store, configure: b => b.AddObserver<RecordingObserver>(events));

        await RunCleanupAsync(node);

        Stored(store, parent).Should().BeFalse();
        (store.Job(c).State, store.History(c)[^1].Reason, store.History(c)[^1].Node).Should().Be((JobState.Cancelled, JobTransitionReason.ParentRemoved, node.Id));
        (store.Job(below).State, store.History(below)[^1].Reason).Should().Be((JobState.Cancelled, JobTransitionReason.ParentCancelled));
        node.Logged("ContinuationCancelled").Select(e => (e.Value("JobId"), e.Value("ParentId"))).Should().Equal((c, parent), (below, c));
        events.All.Where(e => e.Event == "OnCancelled").Select(e => (e.Job.JobId, e.Job.Node)).Should().Equal((c, node.Id), (below, node.Id));
    }

    [Fact]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-343")]
    public async Task NodeWithoutTheWorker_NeverCleansUp_HoweverFarTheClocksMove()
    {
        var (store, storeClock) = NewStore();
        var jobs = await FinishedOfEachStateAsync(store);
        await NodeSampleRetentionTests.SeedAsync(store, _.AddDays(-30));
        await using var node = await JobNode.StartAsync(store, worker: false, clock: _);

        for (var i = 0; i < 50; i++)
        {
            storeClock.Now = storeClock.Now.AddDays(30);
            node.Clock.Advance(TimeSpan.FromDays(30));
            await Task.Delay(2, Ct);
        }

        node.Store.CleanupCalls.Should().Be(0, "a node without the worker runs no background duty");
        jobs.Values.Should().OnlyContain(id => Stored(store, id));
        node.Store.SampleRemovals.Should().Be(0, "nor does it prune node samples");
        (await NodeSampleRetentionTests.SeededAsync(store)).Should().Equal([_.AddDays(-30)], "however old a sample is");
    }

    [Fact]
    [Trait("Req", "INV-114")]
    [Trait("Req", "REQ-145")]
    public async Task WhileMaintenanceIsOn_CleanupStillRemovesExpiredJobs_AndNoJobIsClaimed()
    {
        var (store, storeClock) = NewStore();
        var expired = await DeadLetters.CreateAsync(store);
        await store.SetMaintenanceAsync(true, Ct);
        await using var node = await JobNode.StartAsync(store, worker: true, clock: _, recordTimers: true);
        var waiting = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId;

        // A pass that sent its heartbeat before the jump and sweeps after it finds the node lost, and marks the job.
        await Eventually.Async(() => node.Timers!.StartsOf(node.HeartbeatInterval).Count > 0, "the node ended its first heartbeat pass");
        storeClock.Now = _.AddDays(31);
        await RunCleanupAsync(node);

        Stored(store, expired).Should().BeFalse("maintenance stops claims, not cleanup");
        node.Store.ClaimCalls.Should().BeGreaterThan(0, "the worker kept asking");
        store.Job(waiting).State.Should().Be(JobState.Enqueued);
        store.History(waiting).Should().NotContain(t => t.Reason == JobTransitionReason.Claimed);
    }

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "INV-118")]
    [Trait("Req", "REQ-109")]
    public async Task StoreFailingPartWayThroughARun_IsLoggedWithTheRemovalsSoFar_AndTheNextRunRemovesTheRest()
    {
        var (store, storeClock) = NewStore();
        var ids = Enumerable.Range(0, RetentionCleanupDuty.BatchSize + 120)
            .Select(_ => store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.DeadLettered))
            .ToHashSet();
        storeClock.Now = _.AddDays(31);
        var failure = new IOException("connection reset");
        var observed = new ObservedStore(store);
        var calls = 0;
        observed.BeforeCleanup = () =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                throw failure;
            }
        };
        await using var node = await StartAsync(observed);

        await Eventually.Async(() => node.Logged("RetentionCleanupFailed").Count == 1, "the failure was logged", () => node.Clock.Advance(_second));
        var warning = node.Logged("RetentionCleanupFailed")[0];
        (warning.EventId.Id, warning.Level, warning.Exception, warning.Value("Removed")).Should().Be((2143, LogLevel.Warning, failure, 500));
        warning.Message.Should().Contain("failed runs in a row: 1");
        node.Logged("RetentionDeadLetterRemoved").Should().HaveCount(500, "the batch removed before the failure is logged");
        var partial = node.Logged("RetentionCleanupRan").Should().ContainSingle("the failed run's removals are counted too").Which;
        (partial.Value("DeadLettered"), partial.Value("Batches")).Should().Be((500, 1));
        ids.Count(id => Stored(store, id)).Should().Be(120);

        await RunCleanupAsync(node);

        ids.Should().OnlyContain(id => !Stored(store, id));
        node.Logged("RetentionDeadLetterRemoved").Select(e => (JobId)e.Value("JobId")!).Should().OnlyHaveUniqueItems().And.BeEquivalentTo(ids);
        var recovered = node.Logged("RetentionCleanupRecovered").Should().ContainSingle().Which;
        (recovered.EventId.Id, recovered.Level, recovered.Value("FailedRuns")).Should().Be((2144, LogLevel.Information, 1));
    }

    [Fact]
    [Trait("Req", "REQ-145")]
    public async Task StoreThatKeepsFailing_IsWarnedAboutAtEachRun_WithTheFailedRunsInARow_AndTheDutyKeepsRunning()
    {
        var (store, storeClock) = NewStore();
        var expired = await DeadLetters.CreateAsync(store);
        storeClock.Now = _.AddDays(31);
        var failure = new IOException("connection reset");
        var observed = new ObservedStore(store) { BeforeCleanup = () => throw failure };
        await using var node = await StartAsync(observed);

        await Eventually.Async(() => observed.CleanupCalls >= 4, "four runs failed", () => node.Clock.Advance(RetentionCleanupDuty.Interval));

        var warnings = node.Logged("RetentionCleanupFailed");
        warnings.Should().HaveCountGreaterThanOrEqualTo(4, "runs a minute apart are each warned about");
        warnings.Take(4).Select(w => w.Value("FailedRuns")).Should().Equal(1, 2, 3, 4);
        warnings.Should().AllSatisfy(entry => (entry.EventId.Id, entry.Level, entry.Exception).Should().Be((2143, LogLevel.Warning, failure)));
        Stored(store, expired).Should().BeTrue();

        observed.BeforeCleanup = null;
        await RunCleanupAsync(node);
        Stored(store, expired).Should().BeFalse("the duty kept running through the failures");
        node.Logged("RetentionCleanupRecovered").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "INV-118")]
    [Trait("Req", "REQ-145")]
    public async Task StoreThatRemovesAnUnfinishedJob_FailsTheRun_NamingTheJob_AndTheFinishedOnesAreLoggedAsUsual()
    {
        var (store, storeClock) = NewStore();
        var expired = await DeadLetters.CreateAsync(store);
        storeClock.Now = _.AddDays(31);
        var stray = new JobInfo
        {
            Id = new JobId("0000000000000000099"),
            Name = "PlainJob",
            Queue = "default",
            State = JobState.Enqueued,
            Payload = "{}",
            CreatedAt = _,
            MaxAttempts = 1,
            RetryDelays = [],
            Timeout = TimeSpan.FromMinutes(5),
            Parameters = JobParameters.None,
        };
        var observed = new ObservedStore(store) { CorruptCleanupBatch = removed => [.. removed, stray] };
        await using var node = await StartAsync(observed);

        await Eventually.Async(() => node.Logged("RetentionCleanupFailed").Count > 0, "the run failed");

        node.Logged("RetentionCleanupFailed")[0].Exception!.Message.Should().Contain("0000000000000000099 (Enqueued)").And.Contain(nameof(ObservedStore));
        node.Logged("RetentionDeadLetterRemoved").Should().ContainSingle().Which.Value("JobId").Should().Be(expired);
        node.Logged("RetentionJobRemoved").Should().BeEmpty("a job in another state is not logged as removed by retention");
    }

    [Fact]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "INV-118")]
    public async Task StoppingTheWorkerDuringThePauseBetweenBatches_EndsTheRun_AndEveryJobRemovedSoFarIsLogged()
    {
        var (store, storeClock) = NewStore();
        var ids = Enumerable.Range(0, (2 * RetentionCleanupDuty.BatchSize) + 1)
            .Select(_ => store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.DeadLettered))
            .ToList();
        storeClock.Now = _.AddDays(31);
        await using var node = await StartAsync(store, recordTimers: true);
        await Eventually.Async(() => node.Timers!.StartsOf(RetentionCleanupDuty.BatchPause).Count == 1, "the pause after the first batch started");

        await node.Host.StopAsync(Ct);
        node.Clock.Advance(TimeSpan.FromDays(1));
        await Task.Delay(50, Ct);

        node.Store.CleanupCalls.Should().Be(1, "no batch starts once the worker stopped");
        var removed = node.Store.CleanupBatches.Should().ContainSingle().Which.Select(j => j.Id).ToList();
        node.Logged("RetentionDeadLetterRemoved").Select(e => (JobId)e.Value("JobId")!).Should().BeEquivalentTo(removed);
        var ran = node.Logged("RetentionCleanupRan").Should().ContainSingle("the stopped run's removals are counted at Information").Which;
        (ran.Value("DeadLettered"), ran.Value("Batches")).Should().Be((500, 1));
        ids.Count(id => Stored(store, id)).Should().Be(ids.Count - 500);
    }

    [Fact]
    [Trait("Req", "REQ-164")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "INV-118")]
    [Trait("Req", "INV-119")]
    public async Task ThreeWorkerNodesCleaningUpAtOnce_RemoveAndLogEachExpiredJobExactlyOnce()
    {
        var (store, storeClock) = NewStore();
        var states = new[] { JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered };
        var ids = new HashSet<JobId>();
        for (var i = 0; i < 1600; i++)
        {
            ids.Add(await FinishedWithALineAsync(store, states[i % 3]));
        }

        storeClock.Now = _.AddDays(31);
        var nodes = new List<JobNode>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                nodes.Add(await StartAsync(new ObservedStore(store)));
            }

            await RunCleanupAsync([.. nodes]);

            var logged = nodes.SelectMany(n => n.Logged("RetentionDeadLetterRemoved").Concat(n.Logged("RetentionJobRemoved")))
                .Select(e => (JobId)e.Value("JobId")!)
                .ToList();
            logged.Should().OnlyHaveUniqueItems("each job is removed, and logged, by one node").And.BeEquivalentTo(ids);
            nodes.Sum(n => n.Store.CleanupBatches.Sum(b => b.Count)).Should().Be(ids.Count);
            ids.Should().OnlyContain(id => !Stored(store, id));
            foreach (var id in ids)
            {
                (await store.GetJobLogAsync(id, Ct)).Should().BeNull("the captured log of job {0} went with it", id);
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
    [Trait("Req", "INV-118")]
    [Trait("Req", "REQ-145")]
    public async Task Property_ADeadLetterLeavesOnlyByItsRetentionOrADelete_AndEachRemovalIsLoggedWithItsIdAndName()
    {
        var left = new Dictionary<string, int>(StringComparer.Ordinal);
        await RandomCases.ForAllAsync(10, async random =>
        {
            var (store, storeClock) = NewStore();
            await using var node = await StartAsync(store);
            var ids = new List<JobId>();
            var gone = new HashSet<JobId>();
            for (var step = 0; step < 30; step++)
            {
                var dead = new List<JobId>();
                foreach (var id in ids.Where(id => !gone.Contains(id)))
                {
                    if (store.Job(id).State == JobState.DeadLettered)
                    {
                        dead.Add(id);
                    }
                }

                switch (random.Next(8))
                {
                    case 0 or 1:
                        ids.Add(await DeadLetters.CreateAsync(store, name: $"Report{ids.Count}", queue: $"q{ids.Count}", attempts: 1));
                        break;
                    case 2 when dead.Count > 0:
                        var requeued = random.Pick(dead);
                        if (random.Chance())
                        {
                            (await node.Client.RequeueAsync(requeued, Ct)).Should().BeTrue();
                        }
                        else
                        {
                            (await node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Queue = store.Job(requeued).Queue }, Ct)).Requeued.Should().Be(1);
                        }

                        break;
                    case 3 when ids.Where(id => !gone.Contains(id) && store.Job(id).State == JobState.Enqueued).ToList() is [var waiting, ..]:
                        var job = store.Job(waiting);
                        var claimed = (await store.ClaimJobAsync(new JobClaim(DeadLetters.Node, [job.Queue], [job.Name], DeadLetters.Lease), Ct))!;
                        await store.MarkJobFailedAsync(waiting, claimed.LeaseToken, DeadLetters.Node, DeadLetters.Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct);
                        break;
                    case 4 when ids.Where(id => !gone.Contains(id)).ToList() is { Count: > 0 } live:
                        var deleted = random.Pick(live);
                        (await node.Client.DeleteAsync(deleted, Ct)).Should().BeTrue();
                        node.Logged("JobDeleted").Should().Contain(e => Equals(e.Value("JobId"), deleted), $"step {step}: a delete is logged");
                        gone.Add(deleted);
                        left["delete"] = left.GetValueOrDefault("delete") + 1;
                        break;
                    case 5:
                        storeClock.Now += TimeSpan.FromDays(random.Next(5, 40));
                        break;
                    default:
                        var now = storeClock.Now;
                        var expired = dead.Where(id => now - store.History(id)[^1].At > TimeSpan.FromDays(30)).ToHashSet();
                        var loggedBefore = node.Logged("RetentionDeadLetterRemoved").Count;
                        await RunCleanupAsync(node);
                        var logged = node.Logged("RetentionDeadLetterRemoved").Skip(loggedBefore).ToList();
                        logged.Select(e => (JobId)e.Value("JobId")!).Should().BeEquivalentTo(expired, $"step {step}: exactly the expired dead letters are removed, each logged");
                        logged.Should().AllSatisfy(e => e.Value("JobName").Should().Be($"Report{ids.IndexOf((JobId)e.Value("JobId")!)}"));
                        gone.UnionWith(expired);
                        left["retention"] = left.GetValueOrDefault("retention") + expired.Count;
                        break;
                }

                foreach (var id in ids)
                {
                    Stored(store, id).Should().Be(!gone.Contains(id), $"step {step}: job {id} left only by its retention or a delete");
                }
            }
        });

        left.GetValueOrDefault("delete").Should().BeGreaterThan(5);
        left.GetValueOrDefault("retention").Should().BeGreaterThan(5, "the runs must often remove dead letters by retention");
    }

    internal static (InMemoryJobStore Store, ManualClock Clock) NewStore()
    {
        var clock = new ManualClock(_);
        return (new InMemoryJobStore(clock), clock);
    }

    internal static Task<JobNode> StartAsync(
        IJobStore store,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null,
        bool recordTimers = true) =>
        JobNode.StartAsync(
            store,
            worker: true,
            configure: b =>
            {
                OtherPollInterval(b);
                configure?.Invoke(b);
            },
            configuration: configuration,
            clock: _,
            claims: false,
            recordTimers: recordTimers);

    /// <summary>A PollInterval unlike the batch pause, so the timers a test counts are the cleanup's own.</summary>
    internal static void OtherPollInterval(BellhopBuilder bellhop) => bellhop.Configure(o => o.PollInterval = TimeSpan.FromSeconds(7));

    /// <summary>A succeeded, a cancelled and a dead-lettered job, each finished at the store's current time.</summary>
    private static async Task<Dictionary<JobState, JobId>> FinishedOfEachStateAsync(InMemoryJobStore store)
    {
        var jobs = new Dictionary<JobState, JobId>();
        foreach (var state in new[] { JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered })
        {
            jobs[state] = await DeadLetters.FinishedAsync(store, state);
        }

        return jobs;
    }

    /// <summary>
    /// A job finished in <paramref name="state"/> at the store's current time by a run that captured one line. The job
    /// is written as processing under a lease of the test's own, so the run needs no claim.
    /// </summary>
    private static async Task<JobId> FinishedWithALineAsync(InMemoryJobStore store, JobState state)
    {
        const string token = "seeded-run";
        var id = store.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Processing, attempt: 1, leaseToken: token);
        await CapturedLog.AppendAsync(store, id, token, "ran");
        var ended = state switch
        {
            JobState.Succeeded => await store.MarkJobSucceededAsync(id, token, DeadLetters.Node, null, null, Ct),
            JobState.DeadLettered => await store.MarkJobFailedAsync(
                id, token, DeadLetters.Node, DeadLetters.Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct),
            JobState.Cancelled => await store.CancelJobAsync(id, "operator", Ct) is null
                ? null
                : await store.MarkJobCancelledAsync(id, token, DeadLetters.Node, null, null, Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Not a finished state."),
        };
        ended.Should().NotBeNull();
        return id;
    }

    internal static bool Stored(InMemoryJobStore store, JobId id) => store.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult() is not null;

    /// <summary>
    /// Moves each node's clock on until two more cleanup runs of each have ended, so at least one whole run began after
    /// this call did. A run has ended, its log entries written, once the duty starts its wait for the next. The clock
    /// moves once per wait the duty starts, for the next run or between batches, the one in progress included, and only
    /// while the node still has a run to go, so no run starts after this returns.
    /// </summary>
    internal static Task RunCleanupAsync(params JobNode[] nodes)
    {
        static int RunsEnded(JobNode node) => node.Timers!.StartsOf(RetentionCleanupDuty.Interval).Count;
        static int Waits(JobNode node) => RunsEnded(node) + node.Timers!.StartsOf(RetentionCleanupDuty.BatchPause).Count;

        var before = nodes.Select(RunsEnded).ToList();
        var advancedAt = nodes.Select(node => Waits(node) - 1).ToArray();
        bool Done(int i) => RunsEnded(nodes[i]) >= before[i] + 2;
        return Eventually.Async(
            () => Enumerable.Range(0, nodes.Length).All(Done),
            "every worker node ran retention cleanup",
            () =>
            {
                for (var i = 0; i < nodes.Length; i++)
                {
                    // The waits are read before the check, so a run that has just ended is never followed by one more.
                    var waits = Waits(nodes[i]);
                    if (waits > advancedAt[i] && !Done(i))
                    {
                        advancedAt[i] = waits;
                        nodes[i].Clock.Advance(RetentionCleanupDuty.Interval);
                    }
                }
            });
    }
}
