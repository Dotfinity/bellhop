using System.Data.Common;
using System.Diagnostics.Metrics;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// The client's side of a job created in the application's database transaction, on a store that reports
/// transactional enqueue: an in-memory store underneath stands in for the transaction committing, so what the client
/// passes, reports and refuses can be seen without a database.
/// </summary>
public sealed class ApplicationTransactionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-20")]
    [Trait("Req", "TECH-33")]
    public async Task EnqueueAndBothSchedules_PassTheTransactionItself_AndTheSameJob_ToTheStoresTransactionalCreate(int call)
    {
        using var transaction = new UnusedTransaction();
        var plainStore = CapableStore();
        var store = CapableStore();
        await using var plainNode = await JobNode.StartAsync(plainStore);
        await using var node = await JobNode.StartAsync(store);
        EnqueueOptions Settings(DbTransaction? transaction) => new()
        {
            Queue = "billing",
            Priority = 5,
            UniqueKey = "order-1",
            DuplicatePolicy = DuplicatePolicy.Error,
            MaxAttempts = 2,
            RetryDelays = [TimeSpan.FromSeconds(7)],
            Timeout = TimeSpan.FromSeconds(30),
            Transaction = transaction,
        };

        await EnqueueTests.CreatingCalls(plainNode.Client, Settings(null)).ElementAt(call)();
        var result = await EnqueueTests.CreatingCalls(node.Client, Settings(transaction)).ElementAt(call)();

        var (job, passed) = store.TransactionalCreates.Should().ContainSingle().Subject;
        passed.Should().BeSameAs(transaction, "the store writes through the application's own transaction");
        job.Should().BeEquivalentTo(
            plainStore.Creates.Should().ContainSingle().Subject,
            o => o.Excluding(j => j.TraceParent).Excluding(j => j.TraceState),
            "the job is the one the same call without a transaction stores");
        store.Creates.Should().BeEmpty("the store's ordinary create is not called");
        result.Should().Be(new EnqueueResult(Payloads.NthId(1), WasDuplicate: false));
        (await store.Inner.GetJobAsync(result.JobId, Ct)).Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "REQ-169")]
    public async Task AJobCreatedInTheTransaction_RaisesNoOnEnqueued_IsNotCounted_AndIsLoggedAsCreatedInTheTransaction()
    {
        var events = new EventLog();
        using var transaction = new UnusedTransaction();
        await using var node = JobNode.Create(CapableStore(), configure: b => b.AddObserver<RecordingObserver>(events));
        using var metrics = new RecordingMeterListener(node.Host.Services.GetRequiredService<IMeterFactory>());
        await node.Host.StartAsync(Ct);
        var inTransaction = new EnqueueOptions { Transaction = transaction };

        var enqueued = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), inTransaction, Ct)).JobId;
        var scheduled = (await node.Client.ScheduleAsync(new PlainJob("bob", 2), TimeSpan.FromHours(1), inTransaction, Ct)).JobId;
        var plain = (await node.Client.EnqueueAsync(new PlainJob("cy", 3), ct: Ct)).JobId;

        events.All.Select(e => (e.Event, e.Job.JobId)).Should().Equal(
            [("OnEnqueued", plain)], "Bellhop cannot see the application's transaction commit, so it announces only its own write");
        metrics.Sum("bellhop.jobs.enqueued").Should().Be(1, "a job whose transaction may roll back is not counted");
        var logged = node.Logged("JobCreatedInTransaction");
        logged.Select(e => e.Value("JobId")).Should().Equal(enqueued, scheduled);
        logged.Should().AllSatisfy(e =>
        {
            (e.EventId.Id, e.Level, e.Value("JobName"), e.Value("Queue")).Should().Be((2220, LogLevel.Debug, "PlainJob", "default"));
        });
    }

    [Theory]
    [InlineData(DuplicatePolicy.Ignore)]
    [InlineData(DuplicatePolicy.Error)]
    [InlineData(DuplicatePolicy.ReplaceSchedule)]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-20")]
    public async Task AKeyHeldByAnotherJob_ResolvesInTheTransaction_AsItDoesOutsideIt(DuplicatePolicy policy)
    {
        var events = new EventLog();
        using var transaction = new UnusedTransaction();
        var store = CapableStore();
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddObserver<RecordingObserver>(events));
        var holder = (await node.Client.ScheduleAsync(new PlainJob("ada", 1), JobNode.Start.AddHours(1), new EnqueueOptions { UniqueKey = "k" }, Ct)).JobId;
        var later = JobNode.Start.AddHours(3);
        var options = new EnqueueOptions { UniqueKey = "k", DuplicatePolicy = policy, Transaction = transaction };

        var call = () => node.Client.ScheduleAsync(new PlainJob("bob", 2), later, options, Ct);

        if (policy == DuplicatePolicy.Error)
        {
            (await call.Should().ThrowAsync<DuplicateJobException>()).Which.ExistingJobId.Should().Be(holder);
        }
        else
        {
            (await call()).Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        }

        store.TransactionalCreates.Should().ContainSingle();
        (await store.Inner.GetJobAsync(holder, Ct))!.ScheduledAt.Should().Be(policy == DuplicatePolicy.ReplaceSchedule ? later : JobNode.Start.AddHours(1));
        (await store.Inner.GetJobAsync(Payloads.NthId(2), Ct)).Should().BeNull("no second job holds the key");
        node.Logged("JobCreatedInTransaction").Should().BeEmpty("no job was created");
        events.All.Select(e => e.Job.JobId).Should().Equal(holder);
    }

    [Theory]
    [MemberData(nameof(StoreFailures))]
    [Trait("Req", "INV-101")]
    public async Task AFailureOfTheTransactionalCreate_IsThrownToTheCaller_AndOnlyAFailureThatIsNoRejectionIsLogged(
        Exception failure, bool logged)
    {
        using var transaction = new UnusedTransaction();
        var store = CapableStore();
        store.CreateFailure = failure;
        await using var node = await JobNode.StartAsync(store);

        var thrown = await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { Transaction = transaction }, Ct))
            .Should().ThrowAsync<Exception>();

        thrown.Which.Should().BeSameAs(failure);
        node.Logged("JobCreationFailed").Should().HaveCount(logged ? 1 : 0,
            "a store refusing the transaction stored nothing, while any other failure leaves the outcome unknown");
        node.Logged("JobCreatedInTransaction").Should().BeEmpty();
    }

    public static TheoryData<Exception, bool> StoreFailures() => new()
    {
        { new ArgumentException("The transaction has completed.", "transaction"), false },
        { new ArgumentOutOfRangeException("job", "The time is not representable."), false },
        { new NotSupportedException("The store cannot keep this."), false },
        { new InvalidOperationException("The connection broke."), true },
        { new TimeoutException("The database did not answer."), true },
    };

    [Theory]
    [InlineData("continuation")]
    [InlineData("chain")]
    [InlineData("chain's second step")]
    [InlineData("bulk enqueue's second job")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-20")]
    public async Task AContinuationOrChainWithATransaction_IsRejected_OnAStoreThatHasTheCapability_AndNothingIsStored(string call)
    {
        using var transaction = new UnusedTransaction();
        var inTransaction = new EnqueueOptions { Transaction = transaction };
        var store = CapableStore();
        await using var node = await JobNode.StartAsync(store);
        var parent = (await node.Client.EnqueueAsync(new PlainJob("parent", 0), ct: Ct)).JobId;

        Func<Task> act = call switch
        {
            "continuation" => () => node.Client.ContinueWithAsync(parent, new PlainJob("c", 1), ContinuationCondition.OnSuccess, inTransaction, Ct),
            "chain" => () => node.Client.ChainAsync([new ChainStep(new PlainJob("a", 1), inTransaction), new ChainStep(new PlainJob("b", 2))], Ct),
            "chain's second step" => () => node.Client.ChainAsync([new ChainStep(new PlainJob("a", 1)), new ChainStep(new PlainJob("b", 2), inTransaction)], Ct),
            _ => () => node.Client.EnqueueManyAsync([new PlainJob("a", 1), new PlainJob("b", 2)], job => job.To == "b" ? inTransaction : null, Ct),
        };

        var expected = call switch
        {
            "continuation" => "A continuation cannot be created",
            "bulk enqueue's second job" => "A bulk enqueue cannot be made",
            _ => "A chain cannot be created",
        };
        await act.Should().ThrowAsync<NotSupportedException>()
            .WithMessage($"{expected} inside the application's database transaction*nothing was stored*EnqueueOptions.Transaction unset*");
        store.TransactionalCreates.Should().BeEmpty();
        (await store.Inner.GetJobAsync(Payloads.NthId(2), Ct)).Should().BeNull("nothing but the parent is stored");
        node.Logged("JobCreationFailed").Should().BeEmpty("the caller's mistake is thrown, not logged as a failure");
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-20")]
    public async Task UnderInlineExecution_AnEnqueueWithATransactionIsRejected_AndNothingIsStoredOrRun()
    {
        using var transaction = new UnusedTransaction();
        var store = CapableStore();
        await using var node = await JobNode.StartAsync(store, configure: b => b.EnableInlineExecution());

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { Transaction = transaction }, Ct))
            .Should().ThrowAsync<NotSupportedException>()
            .WithMessage("Under inline execution an enqueue runs its job inside the call, before the application's database transaction commits*nothing was stored*");

        store.TransactionalCreates.Should().BeEmpty();
        (await store.Inner.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
        node.Logged("JobCreationFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-20")]
    public async Task UnderInlineExecution_AScheduleWithATransaction_IsPassedToTheStore_AndLeftScheduled()
    {
        using var transaction = new UnusedTransaction();
        var store = CapableStore();
        await using var node = await JobNode.StartAsync(store, configure: b => b.EnableInlineExecution());

        var id = (await node.Client.ScheduleAsync(new PlainJob("ada", 1), TimeSpan.FromHours(1), new EnqueueOptions { Transaction = transaction }, Ct)).JobId;

        store.TransactionalCreates.Should().ContainSingle().Which.Transaction.Should().BeSameAs(transaction);
        (await store.Inner.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Scheduled, "a schedule call only stores the job, inline or not");
    }

    [Fact]
    [Trait("Req", "TECH-20")]
    public void WithTransaction_KeepsEveryOtherSetting_AndLeavesTheOriginalAsItWas()
    {
        using var original = new UnusedTransaction();
        using var replacement = new UnusedTransaction();
        var settable = typeof(EnqueueOptions).GetProperties().Where(p => p.Name != nameof(EnqueueOptions.Transaction)).ToList();
        var options = new EnqueueOptions { Transaction = original };
        foreach (var property in settable)
        {
            property.SetValue(options, SampleOf(property.PropertyType));
        }

        var copy = options.WithTransaction(replacement);

        copy.Should().NotBeSameAs(options);
        copy.Transaction.Should().BeSameAs(replacement);
        options.Transaction.Should().BeSameAs(original, "the application's options are not changed");
        foreach (var property in settable)
        {
            property.GetValue(copy).Should().Be(property.GetValue(options), "{0} is kept", property.Name);
            property.GetValue(copy).Should().NotBeNull("the check sets {0}, so a setting the copy dropped would show", property.Name);
        }
    }

    // A value other than the default for each settable type; a property of a new type fails here until it has one.
    private static object SampleOf(Type type) => type switch
    {
        _ when type == typeof(string) => "sample",
        _ when type == typeof(int?) => 3,
        _ when type == typeof(TimeSpan?) => TimeSpan.FromSeconds(9),
        _ when type == typeof(DuplicatePolicy?) => DuplicatePolicy.ReplaceSchedule,
        _ when type == typeof(IReadOnlyDictionary<string, string>) => new Dictionary<string, string> { ["tenant"] = "a" },
        _ when type == typeof(IReadOnlyList<TimeSpan>) => new[] { TimeSpan.FromSeconds(1) },
        _ => throw new InvalidOperationException($"Give the check a sample value of {type} for the new EnqueueOptions setting."),
    };

    private static ObservedStore CapableStore() =>
        new(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)))
        {
            Capabilities = StoreCapabilities.TransactionalEnqueue,
            CreatesInTransactionThroughInner = true,
        };
}
