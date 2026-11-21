using System.Collections;
using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// Enqueueing several jobs in one client call: every job is resolved, checked and serialized before the store is
/// reached, the store is reached once, and all of the call's jobs are stored or none is.
/// </summary>
public sealed class EnqueueManyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PlainJob[] Jobs(int count) => [.. Enumerable.Range(0, count).Select(i => new PlainJob($"to-{i}", i))];

    [Theory]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-19")]
    [InlineData(1)]
    [InlineData(7)]
    public async Task ABulkCall_StoresEveryJobEnqueued_InOneStoreCall_AndReturnsTheirIdsInTheCallsOrder(int count)
    {
        await using var test = await KeyTest.StartAsync();
        var jobs = Jobs(count);

        var results = await test.Node.Client.EnqueueManyAsync(jobs, ct: Ct);

        results.Should().HaveCount(count).And.OnlyContain(r => !r.WasDuplicate);
        results.Select(r => r.JobId).Should().OnlyHaveUniqueItems();
        var serializer = new SystemTextJsonJobSerializer();
        for (var index = 0; index < count; index++)
        {
            var stored = test.Store.Job(results[index].JobId);
            (stored.State, stored.Name, stored.Queue).Should().Be((JobState.Enqueued, "PlainJob", "default"));
            serializer.Deserialize(stored.Payload, typeof(PlainJob)).Should().Be(jobs[index], $"result {index} is the id of job {index}");
            test.Store.History(stored.Id).Should().ContainSingle().Which.Should().BeEquivalentTo(
                new { From = (JobState?)null, To = JobState.Enqueued, Node = test.Node.Id, Reason = JobTransitionReason.Created });
        }

        (await test.JobCountAsync()).Should().Be(count);
        test.Node.Store.BulkCreateCalls.Should().Be(1, "the call reaches the store once, whatever its size");
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-19")]
    public async Task EachCreatedJob_RaisesOnEnqueued_InTheCallsOrder_OnceAllAreStored()
    {
        var events = new List<(JobId Id, bool AllStored)>();
        InMemoryJobStore? store = null;
        await using var test = await KeyTest.StartAsync(bellhop => bellhop.Services.AddSingleton<IJobEvents>(
            new StoreCheckingObserver(job => events.Add((job.JobId, store!.GetJobAsync(Payloads.NthId(5), CancellationToken.None).GetAwaiter().GetResult() is not null)))));
        store = test.Store;

        var results = await test.Node.Client.EnqueueManyAsync(Jobs(5), ct: Ct);

        events.Select(e => e.Id).Should().Equal(results.Select(r => r.JobId));
        events.Should().OnlyContain(e => e.AllStored, "OnEnqueued is raised once the whole call is stored");
        test.Events.All.Select(e => (e.Event, e.Job.JobId, e.Job.JobName, e.Job.Queue, e.Job.Attempt)).Should().Equal(
            results.Select(r => ("OnEnqueued", r.JobId, "PlainJob", "default", 0)));
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-19")]
    [Trait("Req", "TECH-20")]
    public async Task TheOptions_AreAskedOncePerJob_InTheCallsOrder_AndGiveThatJobsSettings()
    {
        await using var test = await KeyTest.StartAsync();
        var jobs = Jobs(4);
        var asked = new List<PlainJob>();

        var results = await test.Node.Client.EnqueueManyAsync(
            jobs,
            job =>
            {
                asked.Add(job);
                return job.Count switch
                {
                    0 => null,
                    1 => new EnqueueOptions { Queue = "mail", Priority = 4 },
                    2 => new EnqueueOptions { MaxAttempts = 2, RetryDelays = [TimeSpan.FromSeconds(9)], Timeout = TimeSpan.FromSeconds(20) },
                    _ => new EnqueueOptions { UniqueKey = "order-3", ConcurrencyKey = "tenant-3" },
                };
            },
            Ct);

        asked.Should().Equal(jobs);
        var stored = results.Select(r => test.Store.Job(r.JobId)).ToList();
        (stored[0].Queue, stored[0].Priority, stored[0].UniqueKey).Should().Be(("default", 0, (string?)null), "null options are the job type's");
        (stored[1].Queue, stored[1].Priority).Should().Be(("mail", 4));
        (stored[2].MaxAttempts, stored[2].Timeout).Should().Be((2, TimeSpan.FromSeconds(20)));
        stored[2].RetryDelays.Should().Equal(TimeSpan.FromSeconds(9));
        (stored[3].UniqueKey, stored[3].ConcurrencyKey).Should().Be(("order-3", "tenant-3"));
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-19")]
    public async Task TheJobs_AreEnumeratedOnce()
    {
        await using var test = await KeyTest.StartAsync();
        var jobs = new OnceOnly<PlainJob>(Jobs(3));

        var results = await test.Node.Client.EnqueueManyAsync(jobs, ct: Ct);

        results.Should().HaveCount(3);
        jobs.Enumerations.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-19")]
    public async Task AnEmptyCall_ReturnsNoResults_WithoutReachingTheStore()
    {
        await using var test = await KeyTest.StartAsync();

        (await test.Node.Client.EnqueueManyAsync(Array.Empty<PlainJob>(), ct: Ct)).Should().BeEmpty();

        test.Node.Store.BulkCreateCalls.Should().Be(0);
        test.Events.All.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task ACallBeforeTheNodeRuns_FailsClearly_EvenForNoJobs()
    {
        var node = JobNode.Create(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        try
        {
            await FluentActions.Awaiting(() => node.Client.EnqueueManyAsync(Array.Empty<PlainJob>(), ct: Ct))
                .Should().ThrowAsync<InvalidOperationException>().WithMessage("The Bellhop node is not running*");
            await FluentActions.Awaiting(() => node.Client.EnqueueManyAsync(Jobs(2), ct: Ct))
                .Should().ThrowAsync<InvalidOperationException>().WithMessage("The Bellhop node is not running*");
        }
        finally
        {
            node.Host.Dispose();
        }
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-148")]
    public async Task ABulkCallWithOneJobOverTheHardLimit_StoresNoneOfItsJobs_AndNeverReachesTheStore()
    {
        await using var test = await KeyTest.StartAsync(bellhop => bellhop.Configure(o => (o.PayloadSoftLimit, o.PayloadHardLimit) = (500, 1_000)));
        BlobJob[] jobs = [Payloads.Blob(20), Payloads.Blob(1_000), Payloads.Blob(1_001), Payloads.Blob(20)];

        var rejected = (await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync(jobs, ct: Ct))
            .Should().ThrowAsync<JobPayloadTooLargeException>()).Which;

        (rejected.JobName, rejected.Size, rejected.Limit).Should().Be(("BlobJob", 1_001L, 1_000L), "the job one byte over the limit is the one named");
        (await test.JobCountAsync()).Should().Be(0, "none of the call's jobs is stored, those within the limit included");
        test.Node.Store.BulkCreateCalls.Should().Be(0);
        test.Events.All.Should().BeEmpty();
        test.Node.Logs.Entries.Should().NotContain(e => e.EventId.Id == 2200 || e.EventId.Id == 2001, "the caller's mistake is thrown, not logged as a failure");
    }

    public static TheoryData<string> RejectedCalls => new(
        "unregistered type", "invalid queue", "unsupported option", "undefined policy", "invalid key", "null job", "serializer failure");

    [Theory]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-20")]
    [MemberData(nameof(RejectedCalls))]
    public async Task ABulkCallWithOneJobThatEnqueueWouldRefuse_IsRefusedTheSameWay_AndStoresNoneOfItsJobs(string rejected)
    {
        await using var test = await KeyTest.StartAsync(bellhop =>
        {
            if (rejected == "serializer failure")
            {
                bellhop.Services.AddSingleton<IJobSerializer>(new SecondJobFailsSerializer());
            }
        });
        var client = test.Node.Client;
        object[] jobs = [new PlainJob("a", 1), rejected == "unregistered type" ? new SumJob(1, 2) : new PlainJob("b", 2), new PlainJob("c", 3)];
        EnqueueOptions? OptionsOf(object job) => job is PlainJob { Count: 2 } ? rejected switch
        {
            "invalid queue" => new EnqueueOptions { Queue = " padded" },
            "unsupported option" => new EnqueueOptions { Tags = new Dictionary<string, string> { ["tenant"] = "7" } },
            "undefined policy" => new EnqueueOptions { UniqueKey = "order-2", DuplicatePolicy = (DuplicatePolicy)42 },
            "invalid key" => new EnqueueOptions { UniqueKey = "a\r\nFAKE LOG LINE" },
            _ => null,
        } : null;

        var call = rejected == "null job"
            ? FluentActions.Awaiting(() => client.EnqueueManyAsync<PlainJob>([new("a", 1), null!, new("c", 3)], ct: Ct))
            : FluentActions.Awaiting(() => client.EnqueueManyAsync(jobs, OptionsOf, Ct));

        _ = rejected switch
        {
            "unregistered type" => (await call.Should().ThrowAsync<InvalidOperationException>()).WithMessage("The job type Bellhop.Tests.TestSupport.SumJob is not registered*"),
            "invalid queue" => (await call.Should().ThrowAsync<ArgumentException>()).WithMessage("EnqueueOptions.Queue is not a valid queue name, so nothing was stored.*"),
            "unsupported option" => (await call.Should().ThrowAsync<NotSupportedException>()).WithMessage("*does not support EnqueueOptions.Tags yet*nothing was stored*"),
            "undefined policy" => (await call.Should().ThrowAsync<ArgumentOutOfRangeException>()).WithMessage("EnqueueOptions.DuplicatePolicy is not a defined value*"),
            "invalid key" => (await call.Should().ThrowAsync<ArgumentException>()).WithMessage("EnqueueOptions.UniqueKey is not a valid unique key, so nothing was stored.*"),
            "null job" => (await call.Should().ThrowAsync<ArgumentException>()).WithMessage("The job at index 1 is null, so nothing was stored.*"),
            _ => (object)await call.Should().ThrowAsync<JobPayloadException>(),
        };

        (await test.JobCountAsync()).Should().Be(0, "the first job was fine, but none of the call's jobs is stored");
        test.Node.Store.BulkCreateCalls.Should().Be(0, "every job is checked before the store is reached");
        test.Events.All.Should().BeEmpty();
        test.Node.Logged("JobsCreationFailed").Should().BeEmpty("the store did not fail");
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task NullJobs_IsRejected()
    {
        await using var test = await KeyTest.StartAsync();

        await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync<PlainJob>(null!, ct: Ct)).Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-19")]
    [Trait("Req", "INV-137")]
    public async Task ABulkCallInInlineMode_StoresEveryJobInOneStoreCall_AndRunsThemInTheCallsOrder_BeforeItReturns()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store, configure: bellhop => bellhop.EnableInlineExecution());

        var results = await node.Client.EnqueueManyAsync(Jobs(3), ct: Ct);

        store.BulkCreateCalls.Should().Be(1);
        results.Select(result => store.Job(result.JobId).State).Should().AllBeEquivalentTo(JobState.Succeeded);
        node.Logged("JobClaimed").Select(entry => entry.Message)
            .Should().Equal(results, (message, result) => message.Contains(result.JobId.Value, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-153")]
    [Trait("Req", "TECH-33")]
    public async Task ATransactionOnAnyJob_OnAStoreWithoutTransactionalEnqueue_IsRejected_ReadingTheCapabilitiesOnce()
    {
        await using var test = await KeyTest.StartAsync();
        using var transaction = new UnusedTransaction();

        await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync(
                Jobs(4), job => job.Count >= 2 ? new EnqueueOptions { Transaction = transaction } : null, Ct))
            .Should().ThrowAsync<NotSupportedException>()
            .WithMessage("The store Bellhop.Tests.TestSupport.ObservedStore does not support transactional enqueue (StoreCapabilities.TransactionalEnqueue)*nothing was stored*");

        test.Node.Store.CapabilityReads.Should().Be(1);
        test.Node.Store.BulkCreateCalls.Should().Be(0);
        (await test.JobCountAsync()).Should().Be(0);
        test.Node.Logged("JobsCreationFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task AStoreThatFailsBeforeWriting_FailsTheCall_StoresNothing_AndLogsTheFailureWithItsEventId()
    {
        var failure = new IOException("connection reset");
        await using var test = await KeyTest.StartAsync();
        test.Node.Store.BulkCreateFailure = failure;

        (await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync(Jobs(3), ct: Ct)).Should().ThrowAsync<IOException>())
            .Which.Should().BeSameAs(failure);

        (await test.JobCountAsync()).Should().Be(0);
        test.Events.All.Should().BeEmpty();
        ShouldLogTheBulkFailure(test.Node, failure, 3);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task AStoreWhoseAnswerIsLostAfterWriting_FailsTheCall_WithEveryJobOfItStored()
    {
        var lost = new TimeoutException("the answer never came");
        await using var test = await KeyTest.StartAsync();
        test.Node.Store.BulkCreateAnswerLost = lost;

        (await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync(Jobs(4), ct: Ct)).Should().ThrowAsync<TimeoutException>())
            .Which.Should().BeSameAs(lost);

        (await test.JobCountAsync()).Should().Be(4, "the store wrote all of the call's jobs; only the caller does not know");
        test.Events.All.Should().BeEmpty("the client cannot tell the jobs were stored, so it raises nothing for them");
        ShouldLogTheBulkFailure(test.Node, lost, 4);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-31")]
    public async Task AStoreThatCannotKeepAJob_IsARejection_ThrownWithoutTheMayHaveBeenStoredEntry()
    {
        var refusal = new NotSupportedException("this store cannot keep unique keys");
        await using var test = await KeyTest.StartAsync();
        test.Node.Store.BulkCreateFailure = refusal;

        (await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync(Jobs(2), ct: Ct)).Should().ThrowAsync<NotSupportedException>())
            .Which.Should().BeSameAs(refusal);

        test.Node.Logged("JobsCreationFailed").Should().BeEmpty("the store says it stored nothing");
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-19")]
    public async Task TheCallersCancellation_IsThrown_StoresNothing_AndIsNotLoggedAsAFailure()
    {
        await using var test = await KeyTest.StartAsync();
        test.Node.Store.HoldBulkCreation = new TaskCompletionSource().Task;
        using var cancel = new CancellationTokenSource();

        var held = test.Node.Client.EnqueueManyAsync(Jobs(3), ct: cancel.Token);
        await Eventually.Async(() => test.Node.Store.BulkCreateCalls == 1, "the call reached the store");
        await cancel.CancelAsync();

        await FluentActions.Awaiting(() => held).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync(Jobs(3), ct: cancel.Token)).Should().ThrowAsync<OperationCanceledException>();
        (await test.JobCountAsync()).Should().Be(0);
        test.Node.Store.BulkCreateCalls.Should().Be(1, "an already cancelled call does not reach the store");
        test.Node.Logged("JobsCreationFailed").Should().BeEmpty();
    }

    public static TheoryData<string> BrokenAnswers => new("one result short", "one result too many", "a null result", "no list", "rescheduled", "a duplicate without a key");

    [Theory]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "INV-102")]
    [MemberData(nameof(BrokenAnswers))]
    public async Task AStoreAnswerThatBreaksTheContract_IsAFailureNamingTheStore(string broken)
    {
        await using var test = await KeyTest.StartAsync();
        test.Node.Store.ChangeBulkCreations = creations => broken switch
        {
            "one result short" => [.. creations.Skip(1)],
            "one result too many" => [.. creations, creations[0]],
            "a null result" => [creations[0], null!, creations[2]],
            "no list" => null,
            "rescheduled" => [creations[0], new JobCreation(creations[1].JobId, JobCreationOutcome.Rescheduled), creations[2]],
            _ => [creations[0], new JobCreation(creations[1].JobId, JobCreationOutcome.Duplicate), creations[2]],
        };

        // Keyed for "rescheduled", so the outcome is checked for itself and not as a keyless job's duplicate.
        var thrown = await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync(
                Jobs(3), job => broken == "rescheduled" ? new EnqueueOptions { UniqueKey = $"order-{job.Count}" } : null, Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        thrown.WithMessage(broken switch
        {
            "rescheduled" => $"The store {typeof(ObservedStore).FullName} reported job * as rescheduled for a call that cannot move a job's time*",
            "a duplicate without a key" => $"The store {typeof(ObservedStore).FullName} reported job * as holding the unique key of a job that has none*",
            _ => $"The store {typeof(ObservedStore).FullName} returned * results from CreateJobsAsync for 3 jobs*",
        });
        test.Events.All.Should().BeEmpty("the client raises nothing for an answer it cannot trust");
    }

    private static void ShouldLogTheBulkFailure(JobNode node, Exception failure, int count)
    {
        var entry = node.Logged("JobsCreationFailed").Should().ContainSingle().Which;
        (entry.EventId.Id, entry.Level, entry.Exception, entry.Value("Count")).Should().Be((2200, LogLevel.Error, failure, (object?)count));
        node.Logged("JobCreationFailed").Should().BeEmpty("the bulk call logs its own entry, once, not one per job");
    }

    /// <summary>Hears each OnEnqueued and hands it to the test at once, so the test can read the store at that moment.</summary>
    private sealed class StoreCheckingObserver(Action<JobEvent> heard) : IJobEvents
    {
        public Task OnEnqueued(JobEvent jobEvent, CancellationToken ct)
        {
            heard(jobEvent);
            return Task.CompletedTask;
        }
    }

    /// <summary>Writes every job as the default serializer does, but fails the job whose Count is 2.</summary>
    private sealed class SecondJobFailsSerializer : IJobSerializer
    {
        private readonly SystemTextJsonJobSerializer _inner = new();

        public string Serialize(object job, Type jobType) =>
            job is PlainJob { Count: 2 } ? throw new FormatException("cannot write") : _inner.Serialize(job, jobType);

        public object? Deserialize(string payload, Type jobType) => _inner.Deserialize(payload, jobType);
    }

    /// <summary>A sequence that can be enumerated only once, as one read from a stream.</summary>
    private sealed class OnceOnly<T>(IEnumerable<T> items) : IEnumerable<T>
    {
        public int Enumerations { get; private set; }

        public IEnumerator<T> GetEnumerator()
        {
            Enumerations++;
            return Enumerations == 1 ? items.GetEnumerator() : throw new InvalidOperationException("The sequence was enumerated twice.");
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
