using System.Collections.Concurrent;
using System.Text.Json;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>
/// A failing job is marked failed and enqueued again after its backoff, or dead-lettered, on worker hosts over the
/// in-memory store with fake clocks; every failed attempt keeps its exception and node.
/// </summary>
public sealed class RetryTests
{
    private static readonly TimeSpan[] _defaults = [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "INV-117")]
    [Trait("Req", "REQ-169")]
    public async Task AttemptOneOfFiveThatThrows_IsMarkedFailed_WithRetryAtFromTheBackoff_AndOnFailedIsRaisedOnceAfterTheCommit()
    {
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        storeClock.Offset = TimeSpan.FromHours(-3);
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()).AddObserver<FailureObserver>(events));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => events.Of(id).Count == 1, "OnFailed was raised", TimeSpan.FromMilliseconds(50));

        var job = store.Inner.Job(id);
        (job.State, job.Attempt, job.LeaseOwner).Should().Be((JobState.Failed, 1, (string?)null), "the attempt number stays until the next claim");
        var failed = store.Inner.History(id)[^1];
        (failed.From, failed.To, failed.Reason, failed.Node).Should().Be((JobState.Processing, JobState.Failed, JobTransitionReason.Failed, node.Id));
        (job.RetryAt!.Value - failed.At).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(8)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(12));
        failed.At.Should().BeCloseTo(node.Clock.GetUtcNow().AddHours(-3), TimeSpan.FromSeconds(1), "the store's clock stamps the transition");
        failed.Failure!.ExceptionType.Should().Be("System.InvalidOperationException");
        failed.Failure.Message.Should().Be("retry job 1 fails at attempt 1");
        failed.Failure.StackTrace.Should().Contain("retry job 1 fails at attempt 1").And.Contain(nameof(RetryJobHandler));

        var heard = events.Of(id).Single();
        (heard.Event, heard.Job.Attempt, heard.Job.Node).Should().Be(("OnFailed", 1, node.Id));
        heard.Job.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("retry job 1 fails at attempt 1");
        events.States[$"OnFailed {id} 1"].Should().Be((JobState.Failed, 1), "the observer is called after the write committed");

        node.Logged("JobExecutionFailed").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        var scheduled = node.Logged("JobRetryScheduled").Should().ContainSingle().Subject;
        (scheduled.EventId.Id, scheduled.Level).Should().Be((2070, LogLevel.Information));
        scheduled.Message.Should().Contain(id.Value).And.Contain("attempt 1 of 5");
        node.Logged("JobDeadLettered").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-130")]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "TECH-26")]
    public async Task NothingConfigured_AnAlwaysFailingJob_RunsFiveAttempts_WaitingRoughly10s1m5m30m_ThenIsDeadLetteredForGood()
    {
        var events = new EventLog();
        var log = new RetryLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        var waits = RecordWaits(store);
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(log).AddObserver<FailureObserver>(events));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), ct: Ct)).JobId;
        // Each attempt's event is awaited only by its own run, and the next attempt can be claimed while it is still being
        // raised, so the events can arrive out of order: wait for all five, then compare them by attempt.
        await node.RunUntilAsync(() => events.Of(id).Count >= 5, "every attempt's event was raised", TimeSpan.FromSeconds(5));

        log.Attempts.Should().Equal((1, 1, 5), (1, 2, 5), (1, 3, 5), (1, 4, 5), (1, 5, 5));
        var measured = waits.Select(w => w.Wait).ToList();
        measured.Should().HaveCount(4);
        for (var i = 0; i < 4; i++)
        {
            measured[i].Should().BeGreaterThanOrEqualTo(_defaults[i] * 0.8).And.BeLessThanOrEqualTo(_defaults[i] * 1.2, $"wait {i + 1} is roughly {_defaults[i]}");
        }

        var job = store.Inner.Job(id);
        (job.State, job.Attempt, job.RetryAt).Should().Be((JobState.DeadLettered, 5, (DateTimeOffset?)null));
        var retry = new[]
        {
            (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed),
            (JobState.Processing, JobState.Failed, JobTransitionReason.Failed),
            (JobState.Failed, JobState.Enqueued, JobTransitionReason.Promoted),
        };
        store.Inner.History(id).Select(t => ((JobState?)t.From, t.To, t.Reason)).Should().Equal(
            [
                (null, JobState.Enqueued, JobTransitionReason.Created),
                .. Enumerable.Repeat(retry, 4).SelectMany(r => r).Select(t => ((JobState?)t.Item1, t.Item2, t.Item3)),
                (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed),
                (JobState.Processing, JobState.DeadLettered, JobTransitionReason.AttemptsExhausted),
            ]);
        store.Inner.History(id).Should().AllSatisfy(t => t.Node.Should().Be(node.Id));

        events.Of(id).Select(e => (e.Event, e.Job.Attempt)).Should().BeEquivalentTo(
            [("OnFailed", 1), ("OnFailed", 2), ("OnFailed", 3), ("OnFailed", 4), ("OnDeadLettered", 5)]);
        events.States[$"OnDeadLettered {id} 5"].Should().Be((JobState.DeadLettered, 5));
        events.Of(id).Single(e => e.Event == "OnDeadLettered").Job.Exception!.Message.Should().Be("retry job 1 fails at attempt 5");
        var deadLettered = node.Logged("JobDeadLettered").Should().ContainSingle().Subject;
        (deadLettered.EventId.Id, deadLettered.Level).Should().Be((2071, LogLevel.Error));
        deadLettered.Message.Should().Contain(id.Value).And.Contain("attempt 5 of 5").And.Contain(nameof(JobTransitionReason.AttemptsExhausted));

        var claims = store.ClaimCalls;
        for (var i = 0; i < 24; i++)
        {
            node.Clock.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(2, Ct);
        }

        await Eventually.Async(() => store.ClaimCalls > claims + 5, "the worker kept claiming");
        store.Inner.Job(id).State.Should().Be(JobState.DeadLettered, "a dead-lettered job is never claimed again");
        log.Attempts.Should().HaveCount(5);
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    public async Task ManyJobsFailingAtTheSameMoment_HaveTheirRetryAtSpreadByTheJitter()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddRetryJobs(new RetryLog()).AddWorker(o => o.Concurrency = 8));

        var ids = new List<JobId>();
        for (var i = 0; i < 24; i++)
        {
            ids.Add((await node.Client.EnqueueAsync(new RetryJob(i), ct: Ct)).JobId);
        }

        await node.RunUntilAsync(() => ids.All(id => store.Job(id).State == JobState.Failed), "every job failed once");

        var retryAts = ids.Select(id => store.Job(id).RetryAt!.Value).ToList();
        retryAts.Should().AllSatisfy(at => at.Should().BeOnOrAfter(storeClock.Now.AddSeconds(8)).And.BeOnOrBefore(storeClock.Now.AddSeconds(12)));
        retryAts.Distinct().Count().Should().BeGreaterThan(20, "jobs that fail together do not all come back together");
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    [Trait("Req", "REQ-131")]
    public async Task MaxAttemptsThreeGlobally_DeadLettersAnAlwaysFailingJobAfterItsThirdAttempt()
    {
        var log = new RetryLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = await StartAsync(
            store, storeClock, b => b.AddRetryJobs(log), configuration: new Dictionary<string, string?> { ["Bellhop:MaxAttempts"] = "3" });

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Inner.Job(id).State == JobState.DeadLettered, "the job was dead-lettered", TimeSpan.FromSeconds(5));

        log.Attempts.Should().Equal((1, 1, 3), (1, 2, 3), (1, 3, 3));
        store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.AttemptsExhausted);
        store.Failures(id).Should().HaveCount(3);
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    [Trait("Req", "INV-123")]
    public async Task RetryAtAndMaxAttempts_FollowThePerEnqueueSettings_ThenTheJobTypes_ThenTheGlobalOnes()
    {
        var log = new RetryLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        var waits = RecordWaits(store);
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(log).Configure(o =>
        {
            o.MaxAttempts = 2;
            o.RetryDelays = [TimeSpan.FromSeconds(40)];
        }));

        var perEnqueue = (await node.Client.EnqueueAsync(
            new AttributedRetryJob(1), new EnqueueOptions { MaxAttempts = 2, RetryDelays = [TimeSpan.FromSeconds(2)] }, Ct)).JobId;
        var jobType = (await node.Client.EnqueueAsync(new AttributedRetryJob(2), ct: Ct)).JobId;
        var global = (await node.Client.EnqueueAsync(new RetryJob(3), ct: Ct)).JobId;
        await node.RunUntilAsync(
            () => new[] { perEnqueue, jobType, global }.All(id => store.Inner.Job(id).State == JobState.DeadLettered),
            "every job was dead-lettered",
            TimeSpan.FromSeconds(1));

        WaitsOf(waits, perEnqueue).Should().ContainSingle().Which.Should().BeCloseTo(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(0.4));
        var typeWaits = WaitsOf(waits, jobType);
        typeWaits.Should().HaveCount(2, "the attribute's 3 attempts beat the global 2");
        typeWaits[0].Should().BeCloseTo(TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(1.4));
        typeWaits[1].Should().BeCloseTo(TimeSpan.FromSeconds(70), TimeSpan.FromSeconds(14));
        WaitsOf(waits, global).Should().ContainSingle().Which.Should().BeCloseTo(TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(8));
        log.Attempts.Where(a => a.Number == 2).Select(a => a.MaxAttempts).Should().AllBeEquivalentTo(3, "the handler's context shows the stored value");
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "TECH-26")]
    public async Task RetryPolicyThatTakesLongerThanTheLease_DecidesWhileTheLeaseIsStillRenewed()
    {
        using var release = new ManualResetEventSlim();
        var policy = new ScriptedRetryPolicy(_ => release.Wait(TimeSpan.FromSeconds(30)));
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()).Services.AddSingleton<IRetryPolicy>(policy));
        try
        {
            var id = (await node.Client.EnqueueAsync(new RetryJob(1), ct: Ct)).JobId;
            await node.RunUntilAsync(() => !policy.Asked.IsEmpty, "the policy was asked", TimeSpan.FromMilliseconds(50));

            var renewed = store.RenewCalls;
            await node.RunUntilAsync(
                () => store.RenewCalls >= renewed + 3, "the lease was renewed while the policy decided", node.LeaseDuration / 6);
            store.Inner.Job(id).LeaseExpiresAt.Should().BeAfter(storeClock.GetUtcNow(), "the lease never ran out");

            release.Set();
            await node.RunUntilAsync(() => store.Inner.Job(id).State == JobState.Failed, "the failure was written", TimeSpan.FromMilliseconds(50));
            node.Logged("JobCompletionRefused").Should().BeEmpty();
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "TECH-26")]
    public async Task RetryPolicyThatDeclines_DeadLettersTheJobAtItsFirstFailure_AndIsAskedAboutThatAttempt()
    {
        var events = new EventLog();
        var policy = new ScriptedRetryPolicy(_ => false);
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = await StartAsync(
            store, storeClock, b => b.AddRetryJobs(new RetryLog()).AddObserver<FailureObserver>(events).Services.AddSingleton<IRetryPolicy>(policy));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), new EnqueueOptions { Queue = "default" }, Ct)).JobId;
        await node.RunUntilAsync(() => events.Of(id).Count == 1, "the job was dead-lettered", TimeSpan.FromMilliseconds(50));

        var job = store.Inner.Job(id);
        (job.State, job.Attempt, job.RetryAt).Should().Be((JobState.DeadLettered, 1, (DateTimeOffset?)null));
        store.Inner.History(id)[^1].Reason.Should().Be(JobTransitionReason.RetryDeclined);
        var asked = policy.Asked.Should().ContainSingle().Subject;
        (asked.JobId, asked.JobName, asked.Queue, asked.Attempt, asked.MaxAttempts).Should().Be((id, "RetryJob", "default", 1, 5));
        asked.Exception.Message.Should().Be("retry job 1 fails at attempt 1");
        var heard = events.Of(id).Single();
        (heard.Event, heard.Job.Node, heard.Job.Exception?.Message).Should().Be(("OnDeadLettered", node.Id, "retry job 1 fails at attempt 1"));
        events.States[$"OnDeadLettered {id} 1"].Should().Be((JobState.DeadLettered, 1));
    }

    [Fact]
    [Trait("Req", "TECH-26")]
    public async Task RetryPolicyThatAllows_InAScope_IsAskedAfterEveryFailureButTheLast_AndTheJobRetriesUntilMaxAttempts()
    {
        var policies = new PolicyLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = await StartAsync(store, storeClock, b =>
        {
            b.AddRetryJobs(new RetryLog());
            b.Services.AddSingleton(policies).AddScoped<IRetryPolicy, ScopedAllowingPolicy>();
        });

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.FromSeconds(1)] }, Ct)).JobId;
        await node.RunUntilAsync(() => store.Inner.Job(id).State == JobState.DeadLettered, "the job was dead-lettered");

        policies.Asked.Should().Equal(1, 2);
        store.Failures(id).Select(t => t.Reason).Should().Equal(JobTransitionReason.Failed, JobTransitionReason.Failed, JobTransitionReason.AttemptsExhausted);
        policies.Disposed.Should().Be(2, "each decision gets its own scope, disposed after it");
    }

    [Fact]
    [Trait("Req", "TECH-26")]
    [Trait("Req", "REQ-129")]
    public async Task RetryPolicyThatThrows_IsLoggedWithTheJobsId_AndTheJobIsRetried()
    {
        var log = new RetryLog();
        var policy = new ScriptedRetryPolicy(_ => throw new InvalidOperationException("the policy fails"));
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(log).Services.AddSingleton<IRetryPolicy>(policy));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), new EnqueueOptions { MaxAttempts = 2, RetryDelays = [TimeSpan.FromSeconds(1)] }, Ct)).JobId;
        await node.RunUntilAsync(() => store.Inner.Job(id).State == JobState.DeadLettered, "the job ran out of attempts");

        store.Failures(id).Select(t => t.Reason).Should().Equal(JobTransitionReason.Failed, JobTransitionReason.AttemptsExhausted);
        var entry = node.Logged("RetryPolicyFailed").Should().ContainSingle().Subject;
        (entry.EventId.Id, entry.Level).Should().Be((2072, LogLevel.Error));
        entry.Message.Should().Contain(id.Value);
        entry.Exception!.Message.Should().Be("the policy fails");
    }

    [Theory]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "TECH-26")]
    [InlineData(ThrowKind.Permanent)]
    [InlineData(ThrowKind.DerivedPermanent)]
    public async Task PermanentJobFailure_DeadLettersAtOnce_WithNoRetryAt_WithoutAskingThePolicy(ThrowKind kind)
    {
        var log = new RetryLog();
        var policy = new ScriptedRetryPolicy(_ => true);
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(log).Services.AddSingleton<IRetryPolicy>(policy));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1, kind), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Inner.Job(id).State == JobState.DeadLettered, "the job was dead-lettered");
        for (var i = 0; i < 20; i++)
        {
            node.Clock.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(2, Ct);
        }

        var job = store.Inner.Job(id);
        (job.Attempt, job.RetryAt).Should().Be((1, (DateTimeOffset?)null));
        var ended = store.Failures(id).Should().ContainSingle().Subject;
        ended.Reason.Should().Be(JobTransitionReason.PermanentFailure);
        ended.Failure!.ExceptionType.Should().Be(kind == ThrowKind.Permanent ? typeof(PermanentJobFailureException).FullName : typeof(InvalidInputException).FullName);
        policy.Asked.Should().BeEmpty();
        log.Attempts.Should().ContainSingle("there is no further attempt");
    }

    [Theory]
    [Trait("Req", "REQ-129")]
    [InlineData(ThrowKind.Canceled)]
    [InlineData(ThrowKind.WrappedPermanent)]
    public async Task OperationCanceledWithNoTokenCancelled_OrAPermanentFailureOnlyInside_IsAnOrdinaryFailure(ThrowKind kind)
    {
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1, kind), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Inner.Job(id).State == JobState.Failed, "the attempt failed", TimeSpan.FromMilliseconds(50));

        store.Failures(id).Should().ContainSingle().Which.Reason.Should().Be(JobTransitionReason.Failed);
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-131")]
    public async Task Property_EachThrowIsDecidedByExactlyOneOfTheRetryAndDeadLetterRules()
    {
        ThrowKind[] kinds = [ThrowKind.Ordinary, ThrowKind.Permanent, ThrowKind.DerivedPermanent, ThrowKind.WrappedPermanent, ThrowKind.Canceled];
        await RandomCases.ForAllAsync(6, async random =>
        {
            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var cases = new Dictionary<JobId, (ThrowKind Kind, int Attempt, int MaxAttempts, bool Allows)>();
            for (var n = 0; n < 12; n++)
            {
                var kind = random.Pick(kinds);
                var maxAttempts = random.Next(1, 5);
                var attempt = random.Next(1, maxAttempts + 2);
                var id = store.InsertForTest(
                    new NewJob("RetryJob", JsonSerializer.Serialize(new RetryJob(n, kind)), "default", maxAttempts: maxAttempts),
                    JobState.Enqueued,
                    attempt: attempt - 1);
                cases[id] = (kind, attempt, maxAttempts, random.Chance());
            }

            var policy = new ScriptedRetryPolicy(context => cases[context.JobId].Allows);
            await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddRetryJobs(new RetryLog()).Services.AddSingleton<IRetryPolicy>(policy));
            await node.RunUntilAsync(() => cases.Keys.All(id => store.Job(id).State is JobState.Failed or JobState.DeadLettered), "every job's attempt ended");

            foreach (var (id, c) in cases)
            {
                var permanent = c.Kind is ThrowKind.Permanent or ThrowKind.DerivedPermanent;
                var retried = !permanent && c.Attempt < c.MaxAttempts && c.Allows;
                var expected = (permanent, c.Attempt >= c.MaxAttempts, retried) switch
                {
                    (true, _, _) => JobTransitionReason.PermanentFailure,
                    (_, true, _) => JobTransitionReason.AttemptsExhausted,
                    (_, _, true) => JobTransitionReason.Failed,
                    _ => JobTransitionReason.RetryDeclined,
                };
                var job = store.Job(id);
                (job.State, job.RetryAt is not null).Should().Be((retried ? JobState.Failed : JobState.DeadLettered, retried), $"{c}");
                store.Failures(id).Should().ContainSingle($"one rule decides the throw of {c}").Which.Reason.Should().Be(expected);
                policy.Asked.Count(a => a.JobId == id).Should().Be(!permanent && c.Attempt < c.MaxAttempts ? 1 : 0, $"{c}");
            }
        });
    }

    [Fact]
    [Trait("Req", "INV-117")]
    public async Task FailedAttemptsOnDifferentNodes_EachKeepTheirOwnDetailsAndNode_AndNoneIsOverwritten()
    {
        var (store, storeClock) = RetryTesting.FollowingStore();
        var first = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()));
        var firstId = first.Id;
        JobId id;
        await using (first)
        {
            id = (await first.Client.EnqueueAsync(new RetryJob(1), new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.FromSeconds(1)] }, Ct)).JobId;
            await first.RunUntilAsync(() => store.Inner.Job(id).State == JobState.Failed, "attempt 1 failed", TimeSpan.FromMilliseconds(50));
        }

        await using var second = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()), clock: storeClock.GetUtcNow());
        await second.RunUntilAsync(() => store.Inner.Job(id).State == JobState.DeadLettered, "the job was dead-lettered");

        var failures = store.Failures(id);
        failures.Select(t => (t.Node, t.Failure!.Message)).Should().Equal(
            (firstId, "retry job 1 fails at attempt 1"),
            (second.Id, "retry job 1 fails at attempt 2"),
            (second.Id, "retry job 1 fails at attempt 3"));
        failures.Should().AllSatisfy(t =>
        {
            t.Failure!.ExceptionType.Should().Be("System.InvalidOperationException");
            t.Failure.StackTrace.Should().Contain(t.Failure.Message);
        });
    }

    [Fact]
    [Trait("Req", "INV-117")]
    public async Task Property_EveryFailedAttemptOnTwoWorkerNodes_HasAllFourFields_AndTheNodeThatHeldItsClaim()
    {
        await RandomCases.ForAllAsync(4, async random =>
        {
            var (store, storeClock) = RetryTesting.FollowingStore();
            await using var a = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()).AddWorker(o => o.Concurrency = random.Next(1, 4)));
            await using var b = JobNode.Create(store, worker: true, configure: x => x.AddRetryJobs(new RetryLog()).AddWorker(o => o.Concurrency = random.Next(1, 4)));
            await b.Host.StartAsync(Ct);

            var ids = new List<(JobId Id, int MaxAttempts)>();
            for (var n = 0; n < 6; n++)
            {
                var maxAttempts = random.Next(2, 5);
                var client = random.Chance() ? a : b;
                ids.Add(((await client.Client.EnqueueAsync(new RetryJob(n), new EnqueueOptions { MaxAttempts = maxAttempts, RetryDelays = [TimeSpan.FromSeconds(1)] }, Ct)).JobId, maxAttempts));
            }

            await Eventually.Async(
                () => ids.All(j => store.Inner.Job(j.Id).State == JobState.DeadLettered),
                "every job was dead-lettered",
                () =>
                {
                    a.Clock.Advance(TimeSpan.FromSeconds(1));
                    b.Clock.Advance(TimeSpan.FromSeconds(1));
                });

            foreach (var (id, maxAttempts) in ids)
            {
                var history = store.Inner.History(id);
                var failed = history.Select((t, i) => (t, i)).Where(x => x.t.Failure is not null).ToList();
                failed.Should().HaveCount(maxAttempts);
                for (var attempt = 1; attempt <= failed.Count; attempt++)
                {
                    var (transition, index) = failed[attempt - 1];
                    var claim = history[index - 1];
                    claim.Reason.Should().Be(JobTransitionReason.Claimed);
                    transition.Node.Should().Be(claim.Node, "the node that ran the attempt held its claim").And.BeOneOf(a.Id, b.Id);
                    transition.Failure!.ExceptionType.Should().Be("System.InvalidOperationException");
                    transition.Failure.Message.Should().EndWith($"fails at attempt {attempt}");
                    transition.Failure.StackTrace.Should().Contain(transition.Failure.Message);
                }
            }
        });
    }

    [Fact]
    [Trait("Req", "SCN-101")]
    [Trait("Req", "INV-117")]
    public async Task Scenario_RetriesUntilDeadLettered()
    {
        var (store, storeClock) = RetryTesting.FollowingStore();
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), new EnqueueOptions { MaxAttempts = 2 }, Ct)).JobId;
        await node.RunUntilAsync(() => store.Inner.Job(id).State == JobState.DeadLettered, "the job was dead-lettered", TimeSpan.FromSeconds(1));

        (store.Inner.Job(id).State, store.Inner.Job(id).Attempt).Should().Be((JobState.DeadLettered, 2));
        store.Inner.History(id).Select(t => (t.From, t.To, t.Reason)).Should().Equal(
            (null, JobState.Enqueued, JobTransitionReason.Created),
            (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed),
            (JobState.Processing, JobState.Failed, JobTransitionReason.Failed),
            (JobState.Failed, JobState.Enqueued, JobTransitionReason.Promoted),
            (JobState.Enqueued, JobState.Processing, JobTransitionReason.Claimed),
            (JobState.Processing, JobState.DeadLettered, JobTransitionReason.AttemptsExhausted));
        store.Failures(id).Select(t => (t.Node, t.Failure!.ExceptionType, t.Failure.Message, t.Failure.StackTrace.Contains(t.Failure.Message, StringComparison.Ordinal)))
            .Should().Equal(
                (node.Id, "System.InvalidOperationException", "retry job 1 fails at attempt 1", true),
                (node.Id, "System.InvalidOperationException", "retry job 1 fails at attempt 2", true));
    }

    [Fact]
    [Trait("Req", "REQ-130")]
    [Trait("Req", "INV-116")]
    public async Task FailedJob_IsEnqueuedByAWorkersPromotion_OnceItsRetryAtHasPassedByTheStoresClock_KeepingItsAttempt()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var id = await FailedJobAsync(store, TimeSpan.FromSeconds(30));
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b.AddRetryJobs(new RetryLog()));

        storeClock.Now = JobNode.Start.AddSeconds(30);
        await node.RunPromotionAsync();

        var job = store.Job(id);
        (job.State, job.Attempt, job.RetryAt).Should().Be((JobState.Enqueued, 1, (DateTimeOffset?)null));
        var promoted = store.History(id)[^1];
        (promoted.From, promoted.To, promoted.Reason, promoted.Node, promoted.At).Should().Be(
            (JobState.Failed, JobState.Enqueued, JobTransitionReason.Promoted, node.Id, storeClock.Now));
        (await store.ClaimJobAsync(new JobClaim("runner", ["default"], ["RetryJob"], TimeSpan.FromMinutes(1)), Ct))!.Job.Attempt
            .Should().Be(2, "the next claim makes it the next attempt");
    }

    [Fact]
    [Trait("Req", "REQ-130")]
    [Trait("Req", "INV-105")]
    public async Task FailedJob_StaysFailed_WhileOnlyTheNodesClockHasPassedItsRetryAt()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var id = await FailedJobAsync(store, TimeSpan.FromMinutes(5));
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, clock: JobNode.Start.AddHours(5));

        storeClock.Now = JobNode.Start.AddMinutes(5).AddTicks(-1);
        await node.RunPromotionAsync();

        store.Job(id).State.Should().Be(JobState.Failed);
        storeClock.Now = JobNode.Start.AddMinutes(5);
        await node.RunPromotionAsync();
        store.Job(id).State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-130")]
    [Trait("Req", "INV-115")]
    public async Task SeveralWorkersPromotingAtOnce_MoveEachFailedJobOnce_ForEachOfItsRetries()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var random = new Random(11);
        var ids = new List<JobId>();
        for (var i = 0; i < 30; i++)
        {
            ids.Add(await FailedJobAsync(store, TimeSpan.FromSeconds(random.Next(0, 60))));
        }

        var nodes = new List<JobNode>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                nodes.Add(await JobNode.StartAsync(store, worker: true, claims: false));
            }

            storeClock.Now = JobNode.Start.AddMinutes(1);
            await JobNode.RunPromotionAsync(nodes);
            foreach (var id in ids)
            {
                var claimed = (await store.ClaimJobAsync(new JobClaim("runner", ["default"], ["RetryJob"], TimeSpan.FromMinutes(1)), Ct))!;
                await store.MarkJobFailedAsync(
                    claimed.Job.Id, claimed.LeaseToken, "runner", JobFailure.From(new IOException("again")), TimeSpan.FromSeconds(random.Next(0, 60)), JobTransitionReason.Failed, null, Ct);
            }

            storeClock.Now = JobNode.Start.AddMinutes(2);
            await JobNode.RunPromotionAsync(nodes);
            await JobNode.RunPromotionAsync(nodes);

            var nodeIds = nodes.Select(n => n.Id).ToList();
            foreach (var id in ids)
            {
                store.Job(id).State.Should().Be(JobState.Enqueued);
                var history = store.History(id);
                var retries = history.Where(t => t.From == JobState.Failed).ToList();
                retries.Should().HaveCount(2, "each retry is promoted once, however many nodes promote");
                retries.Should().AllSatisfy(t => (t.To, t.Reason, nodeIds.Contains(t.Node)).Should().Be((JobState.Enqueued, JobTransitionReason.Promoted, true)));
                history.Count(t => t.To == JobState.Failed).Should().Be(2);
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
    [Trait("Req", "REQ-130")]
    [Trait("Req", "REQ-40")]
    public async Task NodesWithoutTheWorker_NeverPromoteAFailedJob_UntilAWorkerNodeRuns()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var id = await FailedJobAsync(store, TimeSpan.FromSeconds(10));
        storeClock.Now = JobNode.Start.AddDays(1);
        await using var web = await JobNode.StartAsync(store);
        await using var api = await JobNode.StartAsync(store);

        for (var i = 0; i < 50; i++)
        {
            web.Clock.Advance(TimeSpan.FromMinutes(30));
            api.Clock.Advance(TimeSpan.FromMinutes(30));
            await Task.Delay(1, Ct);
        }

        store.Job(id).State.Should().Be(JobState.Failed);
        (web.Store.PromoteCalls, api.Store.PromoteCalls).Should().Be((0, 0));

        await using var worker = await JobNode.StartAsync(store, worker: true, claims: false);
        await worker.RunPromotionAsync();
        store.Job(id).State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-169")]
    public async Task FailureWriteThatFailsOnce_IsTriedAgain_AndTheFailureIsRecordedAndRaisedOnce()
    {
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        store.FailureWriteFailure = new IOException("connection reset");
        var calls = 0;
        store.OnFailure = (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                store.FailureWriteFailure = null;
            }
        };
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()).AddObserver<FailureObserver>(events));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => events.Of(id).Count == 1, "OnFailed was raised", TimeSpan.FromMilliseconds(200));

        store.Inner.Job(id).State.Should().Be(JobState.Failed);
        store.Failures(id).Should().ContainSingle();
        var warning = node.Logged("JobCompletionFailed").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level).Should().Be((2031, LogLevel.Warning));
        warning.Message.Should().Contain(id.Value).And.Contain("could not mark the job failed");
        events.Of(id).Single().Event.Should().Be("OnFailed");
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-169")]
    public async Task FailureWriteThatKeepsFailing_IsGivenUpWhenTheLeaseRunsOut_AndRaisesNoEvent()
    {
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        store.FailureWriteFailure = new IOException("connection reset");
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()).AddObserver<FailureObserver>(events));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => node.Logged("JobCompletionAbandoned").Count == 1, "the write was given up");

        var abandoned = node.Logged("JobCompletionAbandoned").Single();
        (abandoned.EventId.Id, abandoned.Level).Should().Be((2033, LogLevel.Error));
        abandoned.Message.Should().Contain(id.Value).And.Contain("marking job").And.Contain("failed after");
        store.Inner.Job(id).State.Should().Be(JobState.Processing, "the job is left to its lease");
        events.Of(id).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-169")]
    public async Task FailureWriteWhoseAnswerWasLost_IsRefusedWhenRepeated_AndTheFailureIsStillRecognisedAndRaisedOnce()
    {
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        var lost = 0;
        store.OnFailed = (_, _) =>
        {
            if (Interlocked.Increment(ref lost) == 1)
            {
                throw new IOException("the reply was lost after the store wrote the failure");
            }
        };
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()).AddObserver<FailureObserver>(events));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => events.Of(id).Count == 1, "OnFailed was raised", TimeSpan.FromMilliseconds(200));

        store.Failures(id).Should().ContainSingle("the repeat changed nothing");
        node.Logged("JobRetryScheduled").Should().ContainSingle();
        node.Logged("JobCompletionRefused").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-169")]
    public async Task FailureWriteWhoseAnswerWasLost_IsStillRecognised_WhenTheJobWasRetriedElsewhereBeforeTheRepeat()
    {
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        var lost = 0;
        store.OnFailed = (_, _) =>
        {
            if (Interlocked.Increment(ref lost) == 1)
            {
                throw new IOException("the reply was lost after the store wrote the failure");
            }
        };
        var writes = 0;
        store.OnFailure = (_, _, _) =>
        {
            if (Interlocked.Increment(ref writes) == 2)
            {
                // Before the repeat arrives, the zero delay has passed and another node claims the next attempt. This
                // node's own promotion may already have enqueued the job; its single slot is still held by the run.
                store.Inner.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "other-node", CancellationToken.None).GetAwaiter().GetResult();
                store.Inner.ClaimJobAsync(new JobClaim("other-node", ["default"], ["RetryJob"], TimeSpan.FromMinutes(1)), CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
        };
        await using var node = await StartAsync(
            store, storeClock, b => b.AddRetryJobs(new RetryLog()).AddObserver<FailureObserver>(events).AddWorker(o => o.Concurrency = 1));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), new EnqueueOptions { MaxAttempts = 3, RetryDelays = [TimeSpan.Zero] }, Ct)).JobId;
        await node.RunUntilAsync(
            () => events.Of(id).Count == 1 || node.Logged("JobCompletionRefused").Count == 1, "the failure write ended", TimeSpan.FromMilliseconds(200));

        node.Logged("JobCompletionRefused").Should().BeEmpty("this node's failure write committed");
        var heard = events.Of(id).Should().ContainSingle().Subject;
        (heard.Event, heard.Job.Attempt, heard.Job.Node).Should().Be(("OnFailed", 1, node.Id));
        node.Logged("JobRetryScheduled").Should().ContainSingle();
        var job = store.Inner.Job(id);
        (job.State, job.Attempt, job.LeaseOwner).Should().Be((JobState.Processing, 2, "other-node"), "the repeat came after the next claim");
        store.Failures(id).Should().ContainSingle().Which.Node.Should().Be(node.Id);
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-169")]
    public async Task FailureWriteRefused_BecauseAnotherNodeEndedTheJob_IsLoggedAndRaisesNoEvent()
    {
        var events = new EventLog();
        var (store, storeClock) = RetryTesting.FollowingStore();
        string? token = null;
        store.OnClaim = claimed => token ??= claimed?.LeaseToken;
        store.OnFailure = (id, _, _) => store.Inner.MarkJobSucceededAsync(id, token!, "another-node", null, null, CancellationToken.None).GetAwaiter().GetResult();
        await using var node = await StartAsync(store, storeClock, b => b.AddRetryJobs(new RetryLog()).AddObserver<FailureObserver>(events));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => node.Logged("JobCompletionRefused").Count == 1, "the write was refused", TimeSpan.FromMilliseconds(50));

        node.Logged("JobCompletionRefused").Single().Message.Should().Contain(id.Value).And.Contain("refused to mark it failed");
        store.Inner.Job(id).State.Should().Be(JobState.Succeeded, "the job is left as the store has it");
        events.Of(id).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    public async Task RetryDelaysStoredInvalidByAnotherWriter_AreLogged_AndTheDefaultDelaysAreUsed()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(storeClock)) { CorruptRetryDelays = [] };
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddRetryJobs(new RetryLog()));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), new EnqueueOptions { RetryDelays = [TimeSpan.FromDays(1)] }, Ct)).JobId;
        await node.RunUntilAsync(() => store.Inner.Job(id).State == JobState.Failed, "the attempt failed");

        var entry = node.Logged("StoredRetryDelaysInvalid").Should().ContainSingle().Subject;
        (entry.EventId.Id, entry.Level).Should().Be((2074, LogLevel.Warning));
        entry.Message.Should().Contain(id.Value);
        store.Inner.Job(id).RetryAt.Should().BeOnOrAfter(storeClock.Now.AddSeconds(8)).And.BeOnOrBefore(storeClock.Now.AddSeconds(12));
    }

    private static async Task<JobNode> StartAsync(
        ObservedStore store,
        FollowingClock storeClock,
        Action<BellhopBuilder> configure,
        IDictionary<string, string?>? configuration = null,
        DateTimeOffset? clock = null)
    {
        var node = JobNode.Create(store, worker: true, configure: configure, configuration: configuration, clock: clock);
        storeClock.Source = node.Clock;
        await node.Host.StartAsync(Ct);
        return node;
    }

    /// <summary>
    /// Each retried failure's wait, as the node asked the store for it: the retry delay of the failure write, which the
    /// store adds to its clock for retryAt.
    /// </summary>
    /// <remarks>
    /// Taken from the write's arguments, not read back from the job afterwards: the job can be promoted, claimed and
    /// failed again before a read after the write runs, and the read would then give the next attempt's wait.
    /// </remarks>
    private static ConcurrentQueue<(JobId Id, TimeSpan Wait)> RecordWaits(ObservedStore store)
    {
        var waits = new ConcurrentQueue<(JobId Id, TimeSpan Wait)>();
        store.OnFailure = (id, retryDelay, _) =>
        {
            if (retryDelay is { } wait)
            {
                waits.Enqueue((id, wait));
            }
        };
        return waits;
    }

    private static List<TimeSpan> WaitsOf(ConcurrentQueue<(JobId Id, TimeSpan Wait)> waits, JobId id) =>
        [.. waits.Where(w => w.Id == id).Select(w => w.Wait)];

    /// <summary>A job whose first attempt failed through the store's own operations, due again after the delay.</summary>
    private static async Task<JobId> FailedJobAsync(IJobStore store, TimeSpan retryDelay)
    {
        var id = (await store.CreateJobAsync(new NewJob("RetryJob", JsonSerializer.Serialize(new RetryJob(0)), "default"), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(new JobClaim("runner", ["default"], ["RetryJob"], TimeSpan.FromMinutes(1)), Ct))!;
        claimed.Job.Id.Should().Be(id);
        (await store.MarkJobFailedAsync(id, claimed.LeaseToken, "runner", JobFailure.From(new IOException("down")), retryDelay, JobTransitionReason.Failed, null, Ct))
            .Should().NotBeNull();
        return id;
    }
}

/// <summary>What the scoped policies of one host were asked, and how many of them were disposed.</summary>
public sealed class PolicyLog
{
    private int _disposed;

    public ConcurrentQueue<int> Asked { get; } = new();

    public int Disposed => Volatile.Read(ref _disposed);

    public void Dispose() => Interlocked.Increment(ref _disposed);
}

/// <summary>A scoped retry policy that allows every retry and records each attempt it was asked about.</summary>
public sealed class ScopedAllowingPolicy(PolicyLog log) : IRetryPolicy, IDisposable
{
    public bool ShouldRetry(RetryContext context)
    {
        log.Asked.Enqueue(context.Attempt);
        return true;
    }

    public void Dispose() => log.Dispose();
}
