using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Throttling;

/// <summary>Where a job's throttles come from: its type's attributes, the fluent settings that beat them, and the enqueue.</summary>
public sealed class ThrottleMetadataTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-123")]
    public void TheAttributes_GiveTheThrottles()
    {
        var registry = new JobRegistry();

        var metadata = registry.GetMetadata(registry.Register(typeof(ThrottledJob), typeof(NoopHandler<ThrottledJob>)));

        (metadata.ConcurrencyKey, metadata.RateLimitKey, metadata.LongRunning).Should().Be(("smtp", "mail", (bool?)true));
    }

    [Theory]
    [Trait("Req", "INV-123")]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFluentThrottles_WinOverTheAttributes_WhetherSetBeforeOrAfterRegistration(bool configureFirst)
    {
        var registry = new JobRegistry();
        var registration = configureFirst ? null : registry.Register(typeof(ThrottledJob), typeof(NoopHandler<ThrottledJob>));
        registry.Configure(typeof(ThrottledJob)).Concurrency("fluent-key").RateLimit("fluent-rate").LongRunning(false);
        registration ??= registry.Register(typeof(ThrottledJob), typeof(NoopHandler<ThrottledJob>));

        var metadata = registry.GetMetadata(registration);

        (metadata.ConcurrencyKey, metadata.RateLimitKey, metadata.LongRunning).Should().Be(("fluent-key", "fluent-rate", (bool?)false));
    }

    [Fact]
    [Trait("Req", "INV-123")]
    public void FluentThrottles_OnATypeWithoutAttributes_GiveTheSameAsTheAttributes()
    {
        var registry = new JobRegistry();
        var bare = registry.Register(typeof(BareJob), typeof(NoopHandler<BareJob>));
        registry.Configure(typeof(BareJob)).Concurrency("smtp").RateLimit("mail").LongRunning();

        var metadata = registry.GetMetadata(bare);

        (metadata.ConcurrencyKey, metadata.RateLimitKey, metadata.LongRunning).Should().Be(("smtp", "mail", (bool?)true));
    }

    [Fact]
    [Trait("Req", "INV-123")]
    [Trait("Req", "TECH-20")]
    public async Task TheStoredJob_HasTheAttributeThrottles_TheFluentOnesOverThem_AndTheEnqueuesKeyOverBoth()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var attributed = await JobNode.StartAsync(store, configure: b => b.AddTemplateJobs());
        await using var fluent = await JobNode.StartAsync(store, configure: b => b.AddTemplateJobs()
            .ConfigureJob<ThrottledJob>(m => m.Concurrency("fluent-key").RateLimit("fluent-rate").LongRunning(false)));

        var fromAttributes = (await attributed.Client.EnqueueAsync(new ThrottledJob(), ct: Ct)).JobId;
        var fromFluent = (await fluent.Client.EnqueueAsync(new ThrottledJob(), ct: Ct)).JobId;
        var fromEnqueue = (await fluent.Client.EnqueueAsync(new ThrottledJob(), new EnqueueOptions { ConcurrencyKey = "per-enqueue" }, Ct)).JobId;
        var overAttribute = (await attributed.Client.EnqueueAsync(new ThrottledJob(), new EnqueueOptions { ConcurrencyKey = "per-enqueue" }, Ct)).JobId;

        Throttles(store, fromAttributes).Should().Be(("smtp", "mail", true));
        Throttles(store, fromFluent).Should().Be(("fluent-key", "fluent-rate", false), "LongRunning(false) beats [LongRunning]");
        Throttles(store, fromEnqueue).Should().Be(("per-enqueue", "fluent-rate", false));
        Throttles(store, overAttribute).Should().Be(("per-enqueue", "mail", true));
    }

    [Fact]
    [Trait("Req", "TECH-20")]
    [Trait("Req", "INV-108")]
    public async Task TheEnqueuesConcurrencyKey_IsHonoured_OnAJobTypeWithNone()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store);
        var keyed = new EnqueueOptions { ConcurrencyKey = "smtp" };
        var first = (await node.Client.EnqueueAsync(new PlainJob("a", 1), keyed, Ct)).JobId;
        var second = (await node.Client.EnqueueAsync(new PlainJob("b", 2), keyed, Ct)).JobId;
        var unkeyed = (await node.Client.EnqueueAsync(new PlainJob("c", 3), ct: Ct)).JobId;
        var claim = new JobClaim("worker", ["default"], [store.Job(first).Name], _lease);

        (await ((IJobStore)store).ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(first);
        (await ((IJobStore)store).ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(unkeyed);
        (await ((IJobStore)store).ClaimJobAsync(claim, Ct)).Should().BeNull();
        store.Job(second).State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "TECH-20")]
    public async Task AnInvalidEnqueueKey_FailsTheEnqueue_AndStoresNothing()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store);

        foreach (var key in new[] { "", " smtp", "smtp\u0001", new string('k', NewJob.MaxThrottleKeyLength + 1) })
        {
            await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), new EnqueueOptions { ConcurrencyKey = key }, Ct))
                .Should().ThrowAsync<ArgumentException>();
        }

        (await ((IJobStore)store).GetQueueDepthsAsync(Ct)).Should().BeEmpty();
    }

    private static (string?, string?, bool) Throttles(InMemoryJobStore store, JobId id)
    {
        var job = store.Job(id);
        return (job.ConcurrencyKey, job.RateLimitKey, job.IsLongRunning);
    }
}
