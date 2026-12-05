using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Execution;

/// <summary>
/// An idle worker's claim loop waits for its PollInterval and for the store's news of work at once: news from the store
/// makes it claim at once, though its clock never moves, and a store whose wait fails is logged and polled every
/// PollInterval, never claimed from without pause.
/// </summary>
public sealed class WorkNotificationTests
{
    private const string _payload = "{\"To\":\"ada@example.com\",\"Count\":1}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<bool> HowTheWaitFails => new(true, false);

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "REQ-103")]
    public async Task AnIdleWorker_ClaimsAJobAsSoonAsTheStoreSaysWorkArrived_WithoutItsClockMoving()
    {
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var observed = new ObservedStore(memory);
        var waits = new ConcurrentQueue<TaskCompletionSource>();
        observed.WaitForWork = ct =>
        {
            var news = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waits.Enqueue(news);
            return news.Task.WaitAsync(ct);
        };
        await using var worker = await JobNode.StartAsync(observed, worker: true);
        await Eventually.Async(() => !waits.IsEmpty, "the idle worker waits for news of work");
        var start = worker.Clock.GetUtcNow();
        var id = (await memory.CreateJobAsync(new NewJob("PlainJob", _payload, "default"), "client", Ct)).JobId;
        await Task.Delay(100, Ct);
        memory.Job(id).State.Should().Be(JobState.Enqueued, "nothing woke the worker yet, and its clock stands still");
        var claims = observed.ClaimCalls;

        foreach (var wait in waits)
        {
            wait.TrySetResult();
        }

        await Eventually.Async(() => memory.Job(id).State == JobState.Succeeded, "the woken worker claimed and ran the job");
        worker.Clock.GetUtcNow().Should().Be(start, "no poll explains the claim");
        observed.ClaimCalls.Should().BeGreaterThan(claims);
        await Eventually.Async(() => waits.Count >= 2, "the worker waits for news again once it finds no more work");
        worker.Logged("WorkWaitFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "REQ-103")]
    public async Task AnIdleWorker_StillPollsEveryPollInterval_WhileTheStoreBringsNoNews()
    {
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var observed = new ObservedStore(memory);
        await using var worker = await JobNode.StartAsync(observed, worker: true);
        await Eventually.Async(() => observed.WorkWaits >= 1, "the idle worker waits");
        var id = (await memory.CreateJobAsync(new NewJob("PlainJob", _payload, "default"), "client", Ct)).JobId;

        await worker.RunUntilAsync(() => memory.Job(id).State == JobState.Succeeded, "the worker claimed the job at a poll");

        observed.WorkWaits.Should().BeGreaterThanOrEqualTo(2, "each idle pass waits for news and the poll together");
    }

    [Theory]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "REQ-103")]
    [MemberData(nameof(HowTheWaitFails))]
    public async Task AWaitForWorkThatFails_IsLogged_AndTheWorkerClaimsAtItsNextPoll_WithoutClaimingInALoop(bool throwsAtOnce)
    {
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var observed = new ObservedStore(memory);
        var failure = new IOException("the listening connection is gone");
        observed.WaitForWork = _ => throwsAtOnce ? throw failure : Task.FromException(failure);
        await using var worker = await JobNode.StartAsync(observed, worker: true);
        await Eventually.Async(() => worker.Logged("WorkWaitFailed").Count >= 1, "the failed wait is logged");
        var (claims, waits) = (observed.ClaimCalls, observed.WorkWaits);

        await Task.Delay(200, Ct);

        (observed.ClaimCalls, observed.WorkWaits).Should().Be((claims, waits), "a failed wait is followed by the poll, not by another claim at once");
        var logged = worker.Logged("WorkWaitFailed")[0];
        (logged.EventId.Id, logged.Level, logged.Value("Interval"), logged.Exception).Should().Be((2170, LogLevel.Warning, (object?)worker.PollInterval, (Exception?)failure));
        var id = (await memory.CreateJobAsync(new NewJob("PlainJob", _payload, "default"), "client", Ct)).JobId;

        worker.Clock.Advance(worker.PollInterval);

        await Eventually.Async(() => memory.Job(id).State == JobState.Succeeded, "the worker claimed the job at its poll");
        observed.WorkWaits.Should().BeLessThanOrEqualTo(observed.ClaimCalls, "the worker waits at most once per claim that found nothing");
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "REQ-103")]
    public async Task AWaitThatEndsCancelledThoughTheWorkerDidNotCancelIt_IsAFailure_AndTheWorkerClaimsAtItsNextPoll()
    {
        var memory = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var observed = new ObservedStore(memory);
        observed.WaitForWork = _ => Task.FromCanceled(new CancellationToken(canceled: true));
        await using var worker = await JobNode.StartAsync(observed, worker: true);
        await Eventually.Async(() => worker.Logged("WorkWaitFailed").Count >= 1, "the cancelled wait is logged");
        var (claims, waits) = (observed.ClaimCalls, observed.WorkWaits);

        await Task.Delay(200, Ct);

        (observed.ClaimCalls, observed.WorkWaits).Should().Be((claims, waits), "a wait the store ended cancelled is followed by the poll, not by another claim at once");
        var logged = worker.Logged("WorkWaitFailed").Should().ContainSingle().Subject;
        (logged.EventId.Id, logged.Level).Should().Be((2170, LogLevel.Warning));
        logged.Exception.Should().BeAssignableTo<OperationCanceledException>();
        var id = (await memory.CreateJobAsync(new NewJob("PlainJob", _payload, "default"), "client", Ct)).JobId;

        worker.Clock.Advance(worker.PollInterval);

        await Eventually.Async(() => memory.Job(id).State == JobState.Succeeded, "the worker claimed the job at its poll");
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "REQ-103")]
    public async Task FailedWaitsInARow_AreWarnedAboutOnce_AndEachFurtherOneIsLoggedAtDebug()
    {
        var observed = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        observed.WaitForWork = _ => Task.FromException(new IOException("the listening connection is gone"));
        await using var worker = await JobNode.StartAsync(observed, worker: true);
        await Eventually.Async(() => worker.Logged("WorkWaitFailed").Count >= 1, "the first failed wait is logged");

        await worker.RunUntilAsync(() => worker.Logged("WorkWaitStillFailing").Count >= 2, "the worker polled and its waits failed again");

        worker.Logged("WorkWaitFailed").Should().ContainSingle("a streak of failures is warned about once");
        worker.Logged("WorkWaitStillFailing").Should().AllSatisfy(entry =>
        {
            (entry.EventId.Id, entry.Level, entry.Value("Interval")).Should().Be((2171, LogLevel.Debug, (object?)worker.PollInterval));
            entry.Exception.Should().BeOfType<IOException>();
        });
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "REQ-103")]
    public async Task AWaitThatSucceeds_EndsTheStreak_SoTheNextFailureIsWarnedAboutAgain()
    {
        var observed = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var calls = 0;
        observed.WaitForWork = ct => Interlocked.Increment(ref calls) switch
        {
            1 or 3 => Task.FromException(new IOException("the listening connection is gone")),
            2 => Task.CompletedTask,
            _ => new TaskCompletionSource().Task.WaitAsync(ct),
        };
        await using var worker = await JobNode.StartAsync(observed, worker: true);
        await Eventually.Async(() => worker.Logged("WorkWaitFailed").Count >= 1, "the first failed wait is logged");

        await worker.RunUntilAsync(() => Volatile.Read(ref calls) >= 4, "the worker waited after its poll: once with news, then failing, then for good");

        worker.Logged("WorkWaitFailed").Should().HaveCount(2, "the wait that succeeded between the failures ended the first streak");
        worker.Logged("WorkWaitStillFailing").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "TECH-31")]
    public async Task TheInMemoryStore_NeverEndsAWaitForWork_ButByItsToken()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        using var cancel = new CancellationTokenSource();

        var wait = store.WaitForWorkAsync(cancel.Token);
        await store.CreateJobAsync(new NewJob("PlainJob", _payload, "default"), "client", Ct);
        await Task.Delay(50, Ct);

        wait.IsCompleted.Should().BeFalse("the in-memory store pushes no notifications");
        (await store.GetCapabilitiesAsync(Ct)).HasFlag(StoreCapabilities.PushNotifications).Should().BeFalse();
        await cancel.CancelAsync();
        await FluentActions.Awaiting(() => wait).Should().ThrowAsync<OperationCanceledException>();
    }
}
