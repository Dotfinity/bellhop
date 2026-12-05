using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Storage;

/// <summary>
/// Node records, the Unroutable sweep and the return from Unroutable, on the in-memory store, and the options that
/// time them.
/// </summary>
public sealed class UnroutableStoreTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);
    private static readonly TimeSpan _fiveMinutes = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-60")]
    [Trait("Req", "TECH-10")]
    [Trait("Req", "TECH-12")]
    [InlineData(null, 5)]
    [InlineData("00:02:00", 2)]
    public async Task NodeWithoutAHeartbeat_CountsUntilNodeLostAfterHasPassed_AndIsLostFromThen(string? configured, int minutes)
    {
        var nodeLostAfter = Options(configured is null ? null : new() { ["Bellhop:NodeLostAfter"] = configured }).NodeLostAfter;
        nodeLostAfter.Should().Be(TimeSpan.FromMinutes(minutes));
        var clock = new FakeTimeProvider(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var j = (await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct)).JobId;
        await store.RecordHeartbeatAsync(new NodeHeartbeat("sweeper", []), Ct);
        clock.Advance(TimeSpan.FromHours(1));
        await store.RecordHeartbeatAsync(new NodeHeartbeat("sweeper", []), Ct);
        await store.RecordHeartbeatAsync(new NodeHeartbeat("b", ["old-report"]), Ct);
        var lastHeartbeat = clock.GetUtcNow();

        clock.Advance(nodeLostAfter - _tick);
        var records = await store.GetNodesAsync(Ct);
        records.Select(r => r.Node).Should().Equal("b", "sweeper");
        records[0].LastHeartbeatAt.Should().Be(lastHeartbeat, "the store's time of the heartbeat");
        records[0].IsAliveAt(clock.GetUtcNow(), nodeLostAfter).Should().BeTrue("less than NodeLostAfter has passed");
        (await store.MarkUnroutableJobsAsync(_fiveMinutes, nodeLostAfter, 10, "sweeper", Ct)).Should().BeEmpty("b still counts");

        clock.Advance(_tick);
        records[0].IsAliveAt(clock.GetUtcNow(), nodeLostAfter).Should().BeFalse("exactly NodeLostAfter has passed");
        (await store.MarkUnroutableJobsAsync(_fiveMinutes, nodeLostAfter, 10, "sweeper", Ct)).Select(job => job.Id)
            .Should().Equal([j], "b's handlers no longer count");
    }

    [Fact]
    [Trait("Req", "REQ-60")]
    [Trait("Req", "REQ-124")]
    public async Task NodeThatKeepsSendingHeartbeats_IsNeverLost_AndItsJobsAreNeverMarked_HoweverLongItRuns()
    {
        var clock = new FakeTimeProvider(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var j = (await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct)).JobId;

        for (var i = 0; i < 20_000; i++)
        {
            await store.RecordHeartbeatAsync(new NodeHeartbeat("b", ["old-report"]), Ct);
            clock.Advance(TimeSpan.FromSeconds(20));
            var now = clock.GetUtcNow();
            (await store.GetNodesAsync(Ct)).Single().IsAliveAt(now, _fiveMinutes).Should().BeTrue();
            (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "b", Ct)).Should().BeEmpty();
        }

        store.Job(j).State.Should().Be(JobState.Enqueued, "a live node lists its name, after more than four days");
    }

    [Theory]
    [Trait("Req", "REQ-183")]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "TECH-10")]
    [Trait("Req", "TECH-12")]
    [InlineData(null, 5)]
    [InlineData("00:01:00", 1)]
    public async Task UnclaimedJob_IsMarkedOnlyOnceItHasBeenEnqueuedForLongerThanUnroutableAfter(string? configured, int minutes)
    {
        var unroutableAfter = Options(configured is null ? null : new() { ["Bellhop:UnroutableAfter"] = configured }).UnroutableAfter;
        unroutableAfter.Should().Be(TimeSpan.FromMinutes(minutes));
        var clock = new FakeTimeProvider(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var j = (await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct)).JobId;

        clock.Advance(unroutableAfter);
        (await store.MarkUnroutableJobsAsync(unroutableAfter, _fiveMinutes, 10, "sweeper", Ct)).Should().BeEmpty("exactly UnroutableAfter is not longer");
        store.Job(j).State.Should().Be(JobState.Enqueued);

        clock.Advance(_tick);
        (await store.MarkUnroutableJobsAsync(unroutableAfter, _fiveMinutes, 10, "sweeper", Ct)).Select(job => job.Id).Should().Equal(j);
        store.Job(j).State.Should().Be(JobState.Unroutable);
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "INV-116")]
    public async Task MarkedJob_IsOnlyParked_ItsAttemptPayloadAndHistoryStay_AndTheChangeIsRecorded()
    {
        var clock = new FakeTimeProvider(JobNode.Start);
        var memory = new InMemoryJobStore(clock);
        IJobStore store = memory;
        var j = (await store.CreateJobAsync(new NewJob("old-report", "{\"Month\":11}", "reports", priority: 3), "client", Ct)).JobId;
        var retried = memory.InsertForTest(new NewJob("old-report", "{}", "default"), JobState.Enqueued, attempt: 2, leaseToken: "earlier");
        var before = store.Job(j);
        clock.Advance(_fiveMinutes + _tick);

        var marked = await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "sweeper", Ct);

        marked.Select(job => (job.Id, job.State)).Should().Equal((j, JobState.Unroutable), (retried, JobState.Unroutable));
        var after = store.Job(j);
        after.Should().BeEquivalentTo(before, o => o.Excluding(job => job.State), "only the state changes");
        (after.RetryAt, after.Attempt, after.LeaseOwner).Should().Be(((DateTimeOffset?)null, 0, (string?)null));
        store.Job(retried).Attempt.Should().Be(2, "no attempt is counted or failed");
        store.History(j).Select(t => (t.From, t.To, t.Reason, t.Node, t.At)).Should().Equal(
            (null, JobState.Enqueued, JobTransitionReason.Created, "client", JobNode.Start),
            (JobState.Enqueued, JobState.Unroutable, JobTransitionReason.Unroutable, "sweeper", clock.GetUtcNow()));
        (await store.ClaimJobAsync(new JobClaim("n", ["default", "reports"], ["old-report"], _lease), Ct)).Should().BeNull(
            "an Unroutable job is not claimed, even by a node that can run it, until a heartbeat returns it");
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    public async Task JobListedByALiveNode_UnderItsNameOrAnAlias_IsNeverMarked_HoweverLongItWaits()
    {
        var clock = new FakeTimeProvider(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var byAlias = (await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct)).JobId;
        var byName = (await store.CreateJobAsync(new NewJob("report.monthly", "{}", "default"), "client", Ct)).JobId;
        var other = (await store.CreateJobAsync(new NewJob("sned-email", "{}", "default"), "client", Ct)).JobId;

        for (var hour = 0; hour < 48; hour++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await store.RecordHeartbeatAsync(new NodeHeartbeat("b", ["report.monthly", "old-report"]), Ct);
            clock.Advance(TimeSpan.FromMinutes(59));
            await store.RecordHeartbeatAsync(new NodeHeartbeat("a", []), Ct);
            await store.MarkUnroutableJobsAsync(_fiveMinutes, TimeSpan.FromHours(1), 10, "a", Ct);
        }

        (store.Job(byAlias).State, store.Job(byName).State, store.Job(other).State)
            .Should().Be((JobState.Enqueued, JobState.Enqueued, JobState.Unroutable));
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    public async Task Sweep_MarksTheJobsEnqueuedLongestFirst_UpToItsCount_AndEachJobOnce()
    {
        var clock = new FakeTimeProvider(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var ids = new List<JobId>();
        foreach (var queue in new[] { "b", "a", "b" })
        {
            ids.Add((await store.CreateJobAsync(new NewJob("x", "{}", queue), "client", Ct)).JobId);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        clock.Advance(_fiveMinutes);

        (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 2, "n", Ct)).Select(j => j.Id).Should().Equal(ids[0], ids[1]);
        (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 2, "n", Ct)).Select(j => j.Id).Should().Equal(ids[2]);
        (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 2, "n", Ct)).Should().BeEmpty();
        ids.Should().AllSatisfy(id => store.History(id).Count(t => t.To == JobState.Unroutable).Should().Be(1));
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-183")]
    public async Task WaitCounts_FromWhenTheJobLastEnteredEnqueued_SoAPromotedJobWaitsTheWholeTime()
    {
        var clock = new FakeTimeProvider(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var scheduled = (await store.CreateJobAsync(new NewJob("old-report", "{}", "default", delay: TimeSpan.FromDays(1)), "client", Ct)).JobId;
        clock.Advance(TimeSpan.FromDays(1));
        await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "promoter", Ct);

        clock.Advance(_fiveMinutes);
        (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "n", Ct)).Should().BeEmpty(
            "it was created a day ago, but has been enqueued for only UnroutableAfter");
        clock.Advance(_tick);
        (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "n", Ct)).Select(j => j.Id).Should().Equal(scheduled);
    }

    [Fact]
    [Trait("Req", "REQ-125")]
    [Trait("Req", "INV-116")]
    public async Task Return_EnqueuesTheUnroutableJobsTheNodeHasAHandlerFor_RecordsIt_AndTheJobWaitsAfreshFromThen()
    {
        var clock = new FakeTimeProvider(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var j = (await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct)).JobId;
        var other = (await store.CreateJobAsync(new NewJob("other", "{}", "default"), "client", Ct)).JobId;
        clock.Advance(_fiveMinutes + _tick);
        await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "a", Ct);

        (await store.ReturnUnroutableJobsAsync(new NodeHeartbeat("c", ["unrelated"]), 10, Ct)).Should().BeEmpty("c has no handler for either name");
        clock.Advance(TimeSpan.FromSeconds(30));
        var returnedAt = clock.GetUtcNow();
        var b = new NodeHeartbeat("b", ["report.monthly", "old-report"]);
        await store.RecordHeartbeatAsync(b, Ct);
        (await store.ReturnUnroutableJobsAsync(b, 10, Ct)).Should().Equal(j);
        (await store.ReturnUnroutableJobsAsync(b, 10, Ct)).Should().BeEmpty("repeating it is harmless");

        (store.Job(j).State, store.Job(other).State).Should().Be((JobState.Enqueued, JobState.Unroutable));
        store.History(j)[^1].Should().BeEquivalentTo(new JobTransition
        {
            From = JobState.Unroutable, To = JobState.Enqueued, At = returnedAt, Node = "b", Reason = JobTransitionReason.HandlerRegistered,
        });

        // b is lost after NodeLostAfter, and the job waits a whole UnroutableAfter from its return.
        clock.Advance(_fiveMinutes);
        (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "a", Ct)).Should().BeEmpty();
        clock.Advance(_tick);
        (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "a", Ct)).Select(x => x.Id).Should().Equal(j);

        await store.ReturnUnroutableJobsAsync(new NodeHeartbeat("b", ["old-report"]), 10, Ct);
        (await store.ClaimJobAsync(new JobClaim("b", ["default"], ["old-report"], _lease), Ct))!.Job.Id.Should().Be(j, "a returned job can be claimed");
    }

    [Fact]
    [Trait("Req", "REQ-60")]
    [Trait("Req", "REQ-125")]
    public async Task Heartbeat_ChangesOnlyTheNodesRecord_HoweverManyOfItsJobsAreParked()
    {
        var clock = new FakeTimeProvider(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        for (var i = 0; i < 3; i++)
        {
            await store.CreateJobAsync(new NewJob("old-report", "{}", "default"), "client", Ct);
        }

        clock.Advance(_fiveMinutes + _tick);
        var parked = (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "a", Ct)).Select(job => job.Id).ToList();

        await store.RecordHeartbeatAsync(new NodeHeartbeat("b", ["old-report"]), Ct);

        (await store.GetNodesAsync(Ct)).Should().ContainSingle().Which.LastHeartbeatAt.Should().Be(clock.GetUtcNow());
        parked.Should().AllSatisfy(id => store.Job(id).State.Should().Be(JobState.Unroutable, "the return is a call of its own"));
    }

    [Fact]
    [Trait("Req", "REQ-125")]
    public async Task Return_EnqueuesAtMostItsCount_OldestFirst_UnderAnyOfTheNodesNames_AndEachJobOnce()
    {
        var clock = new FakeTimeProvider(JobNode.Start);
        IJobStore store = new InMemoryJobStore(clock);
        var ids = new List<JobId>();
        foreach (var name in new[] { "old-report", "report.monthly", "other", "old-report" })
        {
            ids.Add((await store.CreateJobAsync(new NewJob(name, "{}", "default"), "client", Ct)).JobId);
        }

        clock.Advance(_fiveMinutes + _tick);
        await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "a", Ct);
        var b = new NodeHeartbeat("b", ["report.monthly", "old-report"]);

        (await store.ReturnUnroutableJobsAsync(b, 2, Ct)).Should().Equal(ids[0], ids[1]);
        (await store.ReturnUnroutableJobsAsync(b, 2, Ct)).Should().Equal(ids[3]);
        (await store.ReturnUnroutableJobsAsync(b, 2, Ct)).Should().BeEmpty();
        store.Job(ids[2]).State.Should().Be(JobState.Unroutable, "b has no handler for its name");
        ids.Should().AllSatisfy(id => store.History(id).Count(t => t.Reason == JobTransitionReason.HandlerRegistered).Should().BeLessThanOrEqualTo(1));
    }

    [Fact]
    [Trait("Req", "REQ-60")]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "TECH-31")]
    public async Task NodeOperations_RejectInvalidArguments_AndHonourCancellation()
    {
        IJobStore store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.RecordHeartbeatAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.ReturnUnroutableJobsAsync(null!, 1, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.ReturnUnroutableJobsAsync(new NodeHeartbeat("n", []), 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.MarkUnroutableJobsAsync(TimeSpan.Zero, _fiveMinutes, 1, "n", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.MarkUnroutableJobsAsync(_fiveMinutes, -_tick, 1, "n", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 0, "n", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 1, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 1, "bad\nnode", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.RecordHeartbeatAsync(new NodeHeartbeat("n", []), cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.ReturnUnroutableJobsAsync(new NodeHeartbeat("n", []), 1, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 1, "n", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetNodesAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        (await store.GetNodesAsync(Ct)).Should().BeEmpty("no worker node has sent a heartbeat, even after a cancelled one");
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    public void NodeHeartbeat_AcceptsOnlyWhatEveryStoreCanKeep_AllowsNoNames_AndCopiesThem()
    {
        var names = new List<string> { "old-report", "old-report" };
        var heartbeat = new NodeHeartbeat("node", names);
        names.Add("later");

        heartbeat.Names.Should().BeEquivalentTo(["old-report"]);
        new NodeHeartbeat("node", []).Names.Should().BeEmpty("a worker with no job still counts as a running worker");
        FluentActions.Invoking(() => new NodeHeartbeat(null!, [])).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => new NodeHeartbeat("bad\nnode", [])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new NodeHeartbeat("node", null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => new NodeHeartbeat("node", [" padded"])).Should().Throw<ArgumentException>()
            .Which.Message.Should().NotContain("padded", "a value is never quoted");
        FluentActions.Invoking(() => new NodeHeartbeat("node", [null!])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new NodeHeartbeat("node", [new string('x', NewJob.MaxNameLength + 1)])).Should().Throw<ArgumentException>();
    }

    [Theory]
    [Trait("Req", "REQ-60")]
    [InlineData(60, 300, 20)]
    [InlineData(60, 30, 10)]
    [InlineData(600, 300, 100)]
    public void Heartbeats_ComeEveryLeaseDurationThird_OrNodeLostAfterThirdWhenShorter(int leaseSeconds, int lostSeconds, int expectedSeconds) =>
        HeartbeatDuty.IntervalFor(new BellhopOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(leaseSeconds),
            NodeLostAfter = TimeSpan.FromSeconds(lostSeconds),
        }).Should().Be(TimeSpan.FromSeconds(expectedSeconds));

    [Theory]
    [Trait("Req", "REQ-60")]
    [Trait("Req", "REQ-183")]
    [Trait("Req", "TECH-10")]
    [InlineData("Bellhop:NodeLostAfter", "00:00:00.5", "Bellhop:NodeLostAfter is 00:00:00.5000000; it must be at least 1 second.*")]
    [InlineData("Bellhop:NodeLostAfter", "2", "Bellhop:NodeLostAfter is 2.00:00:00; it must be at most 1 day. A bare number is read as days*")]
    [InlineData("Bellhop:UnroutableAfter", "-00:01:00", "Bellhop:UnroutableAfter is -00:01:00; it must be at least 1 second.*")]
    [InlineData("Bellhop:UnroutableAfter", "5", "Bellhop:UnroutableAfter is 5.00:00:00; it must be at most 1 day.*")]
    public async Task InvalidWait_FailsTheHostsStart(string key, string value, string message)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { [key] = value });

        await FluentActions.Awaiting(() => host.StartAsync(Ct))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
        host.WorkerIsRunning().Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-125")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "TECH-43")]
    public async Task StoreMatchesAModel_ForRandomHeartbeatsReturnsSweepsClaimsAndClockMoves()
    {
        string[] names = ["alpha", "beta", "gamma"];
        string[] nodes = ["n1", "n2", "n3"];
        var unroutableAfter = TimeSpan.FromMinutes(3);
        var lostAfter = TimeSpan.FromMinutes(4);
        await RandomCases.ForAllAsync(60, async random =>
        {
            var clock = new ManualClock(JobNode.Start);
            IJobStore store = new InMemoryJobStore(clock);
            var jobs = new List<ModelJob>();
            var records = new Dictionary<string, (HashSet<string> Names, DateTimeOffset At)>();
            var lastEnqueueOrder = 0L;

            for (var step = 0; step < 150; step++)
            {
                var now = clock.Now;
                switch (random.Next(7))
                {
                    case 0:
                    {
                        var name = random.Pick(names);
                        var id = (await store.CreateJobAsync(new NewJob(name, "{}", "default"), "client", Ct)).JobId;
                        jobs.Add(new ModelJob(id, name) { EnqueuedAt = now, EnqueueOrder = ++lastEnqueueOrder, History = { (null, JobState.Enqueued, JobTransitionReason.Created, "client", now) } });
                        break;
                    }

                    case 1:
                    {
                        var node = random.Pick(nodes);
                        var handled = names.Where(_ => random.Chance()).ToHashSet();
                        await store.RecordHeartbeatAsync(new NodeHeartbeat(node, handled), Ct);
                        records[node] = (handled, now);
                        break;
                    }

                    case 4:
                    {
                        var node = random.Pick(nodes);
                        var handled = names.Where(_ => random.Chance()).ToHashSet();
                        var max = random.Next(1, 4);
                        var returned = await store.ReturnUnroutableJobsAsync(new NodeHeartbeat(node, handled), max, Ct);
                        var expected = jobs.Where(j => j.State == JobState.Unroutable && handled.Contains(j.Name))
                            .OrderBy(j => j.Id.Value, StringComparer.Ordinal)
                            .Take(max)
                            .ToList();
                        returned.Should().Equal(expected.Select(j => j.Id), "a return enqueues the oldest Unroutable jobs it has a handler for, up to its count");
                        foreach (var job in expected)
                        {
                            job.Move(JobState.Enqueued, JobTransitionReason.HandlerRegistered, node, now);
                            job.EnqueuedAt = now;
                            job.EnqueueOrder = ++lastEnqueueOrder;
                        }

                        break;
                    }

                    case 2:
                    {
                        var node = random.Pick(nodes);
                        var max = random.Next(1, 4);
                        var marked = await store.MarkUnroutableJobsAsync(unroutableAfter, lostAfter, max, node, Ct);
                        var routable = records.Values.Where(r => now - r.At < lostAfter).SelectMany(r => r.Names).ToHashSet();
                        var expected = jobs
                            .Where(j => j.State == JobState.Enqueued && now - j.EnqueuedAt > unroutableAfter && !routable.Contains(j.Name))
                            .OrderBy(j => j.EnqueuedAt).ThenBy(j => j.Id.Value, StringComparer.Ordinal)
                            .Take(max)
                            .ToList();
                        marked.Select(j => j.Id).Should().Equal(expected.Select(j => j.Id), "the sweep marks exactly the jobs no live node lists, longest waiting first");
                        foreach (var job in expected)
                        {
                            job.Move(JobState.Unroutable, JobTransitionReason.Unroutable, node, now);
                        }

                        break;
                    }

                    case 3:
                    {
                        var node = random.Pick(nodes);
                        var handled = names.Where(_ => random.Chance()).ToList();
                        if (handled.Count == 0)
                        {
                            break;
                        }

                        var claimed = await store.ClaimJobAsync(new JobClaim(node, ["default"], handled, _lease), Ct);
                        var expected = jobs.Where(j => j.State == JobState.Enqueued && handled.Contains(j.Name))
                            .OrderBy(j => j.EnqueueOrder).FirstOrDefault();
                        claimed?.Job.Id.Should().Be(expected?.Id, "only a node with a handler for the job's name claims it");
                        (claimed is null).Should().Be(expected is null);
                        expected?.Move(JobState.Processing, JobTransitionReason.Claimed, node, now);
                        break;
                    }

                    default:
                        clock.Now = now + TimeSpan.FromSeconds(random.Next(0, 150));
                        break;
                }

                foreach (var job in jobs)
                {
                    store.Job(job.Id).State.Should().Be(job.State);
                    store.History(job.Id).Select(t => (t.From, t.To, t.Reason, t.Node, t.At)).Should().Equal(job.History);
                }
            }

            jobs.Should().NotContain(j => j.History.Any(t => t.To == JobState.Failed || t.To == JobState.DeadLettered));
        });
    }

    private static BellhopOptions Options(Dictionary<string, string?>? configuration)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), configuration);
        return host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;
    }

    private sealed class ModelJob(JobId id, string name)
    {
        public JobId Id { get; } = id;

        public string Name { get; } = name;

        public JobState State => History[^1].To;

        public DateTimeOffset EnqueuedAt { get; set; }

        /// <summary>A claim takes jobs of one priority in the order they last entered Enqueued.</summary>
        public long EnqueueOrder { get; set; }

        public List<(JobState? From, JobState To, JobTransitionReason Reason, string Node, DateTimeOffset At)> History { get; } = [];

        public void Move(JobState to, JobTransitionReason reason, string node, DateTimeOffset at) => History.Add((State, to, reason, node, at));
    }
}
