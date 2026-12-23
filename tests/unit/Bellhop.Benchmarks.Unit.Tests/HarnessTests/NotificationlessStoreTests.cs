using Bellhop.Benchmarks.Tests.Harness;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class NotificationlessStoreTests
{
    private const string _node = "bench-node";

    // Long enough that a wait the wrapper let through would have ended; the in-memory store never ends its own.
    private static readonly TimeSpan _settle = TimeSpan.FromMilliseconds(100);

    private readonly InMemoryJobStore _inner = new(TimeProvider.System);

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForWorkAsync_JobCreatedMeanwhile_DoesNotComplete()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = NotificationlessStore.Wrap(_inner);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var wait = store.WaitForWorkAsync(cts.Token);
        await store.CreateJobAsync(new NewJob("bench-job", "{}", "default"), null, _node, ct);
        await Task.Delay(_settle, ct);

        wait.IsCompleted.Should().BeFalse();
        await cts.CancelAsync();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForWorkAsync_OverAStoreWhoseWaitEndsAtOnce_DoesNotComplete()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushing = PushingStore.Over(_inner);
        var store = NotificationlessStore.Wrap(pushing);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var wait = store.WaitForWorkAsync(cts.Token);
        await Task.Delay(_settle, ct);

        pushing.WaitForWorkAsync(ct).IsCompleted.Should().BeTrue("the double's own wait ends at once");
        wait.IsCompleted.Should().BeFalse();
        await cts.CancelAsync();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForWorkAsync_TokenCancelled_EndsCancelled()
    {
        var store = NotificationlessStore.Wrap(PushingStore.Over(_inner));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var wait = store.WaitForWorkAsync(cts.Token);
        await cts.CancelAsync();

        var act = () => wait;
        await act.Should().ThrowAsync<OperationCanceledException>();
        wait.IsCanceled.Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task WaitForWorkAsync_TokenAlreadyCancelled_EndsCancelled()
    {
        var store = NotificationlessStore.Wrap(_inner);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => store.WaitForWorkAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task GetCapabilitiesAsync_StoreWithPushNotifications_LacksThemAndKeepsTheOtherFlags()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushing = PushingStore.Over(_inner);

        var capabilities = await NotificationlessStore.Wrap(pushing).GetCapabilitiesAsync(ct);

        (await pushing.GetCapabilitiesAsync(ct)).Should().HaveFlag(StoreCapabilities.PushNotifications);
        capabilities.Should().Be(StoreCapabilities.ResultStorage | StoreCapabilities.Namespaces);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task GetCapabilitiesAsync_InMemoryStore_IsItsOwnSetWithoutPushNotifications()
    {
        var ct = TestContext.Current.CancellationToken;
        var own = await _inner.GetCapabilitiesAsync(ct);

        var capabilities = await NotificationlessStore.Wrap(_inner).GetCapabilitiesAsync(ct);

        own.Should().NotHaveFlag(StoreCapabilities.PushNotifications, "the in-memory store has none to take away");
        capabilities.Should().Be(own & ~StoreCapabilities.PushNotifications);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void StoreCall_InnerStoreThrows_ReachesTheCallerUnwrapped()
    {
        var store = NotificationlessStore.Wrap(_inner);
        var ct = TestContext.Current.CancellationToken;

        // The in-memory store checks its arguments before it returns a task, so the throw is synchronous, where
        // reflection would wrap it in a TargetInvocationException.
        Action noJob = () => _ = store.CreateJobAsync(null!, null, _node, ct);
        Action blankIndex = () => _ = store.CountAsync(string.Empty, "value", ct);

        noJob.Should().ThrowExactly<ArgumentNullException>().WithParameterName("job");
        blankIndex.Should().ThrowExactly<ArgumentException>().WithParameterName("index");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task StoreCall_TokenAlreadyCancelled_ThrowsTheInnerStoresCancellation()
    {
        var store = NotificationlessStore.Wrap(_inner);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => store.GetCapabilitiesAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task JobStoreCalls_ForwardToTheInnerStoreAndReturnItsResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = NotificationlessStore.Wrap(_inner);

        var created = await store.CreateJobAsync(new NewJob("bench-job", "{}", "default"), null, _node, ct);
        var read = await store.GetJobAsync(created.JobId, ct);

        created.Outcome.Should().Be(JobCreationOutcome.Created);
        (await _inner.GetJobAsync(created.JobId, ct)).Should().NotBeNull("the job was created in the inner store");
        read.Should().NotBeNull();
        read!.Id.Should().Be(created.JobId);
        read.Name.Should().Be("bench-job");
        (await store.GetJobAsync(new JobId("no-such-job"), ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public async Task JobIndexCalls_ForwardToTheInnerStoreAndReturnItsResults()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = NotificationlessStore.Wrap(_inner);
        var created = await _inner.CreateJobAsync(new NewJob("bench-job", "{}", "default"), null, _node, ct);

        var added = await store.AddAsync(created.JobId, "bench-index", "a", ct);
        var addedAgain = await store.AddAsync(created.JobId, "bench-index", "a", ct);

        added.Should().BeTrue();
        addedAgain.Should().BeFalse();
        (await _inner.CountAsync("bench-index", "a", ct)).Should().Be(1, "the entry was added to the inner store");
        (await store.CountAsync("bench-index", "a", ct)).Should().Be(1);
        (await store.QueryAsync("bench-index", "a", new JobIndexPage(10), ct)).Should().Equal(created.JobId);
        (await store.CountAsync("bench-index", "b", ct)).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Wrap_NoStore_IsRejected()
    {
        var act = () => NotificationlessStore.Wrap(null!);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("inner");
    }
}
