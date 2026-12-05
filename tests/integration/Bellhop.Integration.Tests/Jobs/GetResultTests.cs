using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// Reading a job's result through the client: the stored result as the type asked for, and for every job that has none
/// to read, an error that says why. The jobs are put in their states through the store, as the nodes running them would.
/// </summary>
public sealed class GetResultTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> NotSucceededStates => new(
        JobState.Scheduled, JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.DeadLettered, JobState.Cancelled,
        JobState.Awaiting, JobState.Unroutable);

    private static async Task<(ContinuationStore Jobs, JobNode Node)> StartAsync(StoreCapabilities? capabilities = null)
    {
        var memory = new InMemoryConformanceStore();
        var node = await JobNode.StartAsync(new ObservedStore(memory.Store) { Capabilities = capabilities }, configure: b => b.AddResultJobs());
        return (new ConformanceContinuationStore(memory), node);
    }

    private static async Task<JobId> SucceededWithAsync(ContinuationStore jobs, StoredResult result)
    {
        var (id, claim) = await jobs.ProcessingAsync();
        (await jobs.Store.MarkJobSucceededWithResultAsync(id, claim.LeaseToken, "runner", null, result, Ct)).Should().NotBeNull();
        return id;
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-19")]
    public async Task AStoredResult_IsReadAsTheTypeAskedFor()
    {
        var (jobs, node) = await StartAsync();
        await using var _ = node;
        var id = await SucceededWithAsync(jobs, StoredResult.Of("{\"X\":3,\"Y\":4}"));

        (await node.Client.GetResultAsync<ResultPoint>(id, Ct)).Should().Be(new ResultPoint(3, 4));
        (await node.Client.GetResultAsync<Dictionary<string, int>>(id, Ct)).Should().BeEquivalentTo(new Dictionary<string, int> { ["X"] = 3, ["Y"] = 4 });
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-19")]
    public async Task AJsonNullResult_IsNull_ForATypeThatCanHoldIt()
    {
        var (jobs, node) = await StartAsync();
        await using var _ = node;
        var id = await SucceededWithAsync(jobs, StoredResult.Of("null"));

        (await node.Client.GetResultAsync<string>(id, Ct)).Should().BeNull();
        (await node.Client.GetResultAsync<int?>(id, Ct)).Should().BeNull();
        await FluentActions.Awaiting(() => node.Client.GetResultAsync<int>(id, Ct)).Should().ThrowAsync<JobPayloadException>();
    }

    [Theory]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-19")]
    [InlineData("{\"X\":3,\"Y\":4}")]
    [InlineData("\"secret-text\"")]
    public async Task AResultTheSerializerCannotReadAsTheTypeAskedFor_FailsAsAPayloadThatCannotBeRead_WithoutQuotingIt(string json)
    {
        var (jobs, node) = await StartAsync();
        await using var _ = node;
        var id = await SucceededWithAsync(jobs, StoredResult.Of(json));

        var thrown = (await FluentActions.Awaiting(() => node.Client.GetResultAsync<int>(id, Ct)).Should().ThrowAsync<JobPayloadException>()).Which;

        thrown.Message.Should().Contain(id.Value).And.Contain("System.Int32").And.NotContain("secret-text", "a result can carry application data");
        thrown.InnerException.Should().BeNull("the serializer's message can quote the stored value");
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-19")]
    public async Task NoJobWithTheId_IsAnErrorSayingSo()
    {
        var (_, node) = await StartAsync();
        await using var __ = node;

        var missing = new JobId("0000000000000000042");
        var thrown = (await FluentActions.Awaiting(() => node.Client.GetResultAsync<string>(missing, Ct))
            .Should().ThrowExactlyAsync<JobNotFoundException>()).Which;

        thrown.JobId.Should().Be(missing);
        thrown.Message.Should().StartWith("No job has id 0000000000000000042.");
    }

    [Theory]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-19")]
    [MemberData(nameof(NotSucceededStates))]
    public async Task AJobThatHasNotSucceeded_IsAnErrorNamingItsState(JobState state)
    {
        var (jobs, node) = await StartAsync();
        await using var _ = node;
        var id = await jobs.CreateAsync(state);

        var thrown = (await FluentActions.Awaiting(() => node.Client.GetResultAsync<string>(id, Ct))
            .Should().ThrowAsync<JobNotFinishedException>()).Which;

        (thrown.JobId, thrown.State).Should().Be((id, state));
        thrown.Message.Should().Be(
            $"Job {id} is {state}, so it has no result to read: a result is stored when the job succeeds. Wait for that with " +
            "IJobClient.WaitForCompletionAsync.");
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-19")]
    public async Task ASucceededJobThatStoredNoResult_IsAnErrorSayingWhyThatCanBe()
    {
        var (jobs, node) = await StartAsync();
        await using var _ = node;
        var id = await jobs.CreateAsync(JobState.Succeeded);

        var thrown = (await FluentActions.Awaiting(() => node.Client.GetResultAsync<string>(id, Ct))
            .Should().ThrowAsync<JobResultNotStoredException>()).Which;

        (thrown.JobId, thrown.Size, thrown.Limit).Should().Be((id, (long?)null, (long?)null), "no result was dropped for its size");
        thrown.Message.Should().StartWith($"Job {id} succeeded but stored no result: its type returns none");
        node.Store.ResultReads.Should().Be(2, "the result is read again once the job reads as succeeded");
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-184")]
    public async Task AResultDroppedForSize_IsAnErrorGivingItsSizeAndTheLimit()
    {
        var (jobs, node) = await StartAsync();
        await using var _ = node;
        var id = await SucceededWithAsync(jobs, StoredResult.Dropped(2_000_000));

        var thrown = (await FluentActions.Awaiting(() => node.Client.GetResultAsync<string>(id, Ct))
            .Should().ThrowAsync<JobResultNotStoredException>()).Which;

        (thrown.JobId, thrown.Size, thrown.Limit).Should().Be((id, (long?)2_000_000, (long?)1_048_576));
        thrown.Message.Should().Be(
            $"Job {id} succeeded, but its result of 2000000 bytes was larger than Bellhop:ResultSizeLimit (1048576 bytes on this node), so it was not stored.");
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-184")]
    [Trait("Req", "TECH-19")]
    public void TheExceptions_AsATestDoubleMakesThem_CarryWhatTheyNameAndRefuseANullId()
    {
        var id = new JobId("0000000000000000007");

        new JobNotFoundException(id).JobId.Should().Be(id);
        new JobNotFinishedException(id, JobState.Processing).Should().BeEquivalentTo(new { JobId = id, State = (JobState?)JobState.Processing });
        new JobResultNotStoredException(id).Should().BeEquivalentTo(new { JobId = id, Size = (long?)null, Limit = (long?)null });
        new JobResultNotStoredException(id, 10, 5).Should().BeEquivalentTo(new { JobId = id, Size = (long?)10, Limit = (long?)5 });
        new JobNotFoundException("by hand").JobId.Should().BeNull();
        new JobNotFinishedException("by hand").State.Should().BeNull();
        FluentActions.Invoking(() => new JobNotFoundException((JobId)null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => new JobNotFinishedException(null!, JobState.Enqueued)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => new JobResultNotStoredException((JobId)null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => new JobResultNotStoredException(null!, 10, 5)).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-184")]
    [Trait("Req", "TECH-19")]
    public async Task EveryReasonThereIsNoResultToRead_IsAnInvalidOperationException_SoOneCatchTakesThemAll()
    {
        var (jobs, node) = await StartAsync();
        await using var _ = node;
        JobId[] ids =
        [
            new("0000000000000000042"),
            await jobs.CreateAsync(JobState.Enqueued),
            await jobs.CreateAsync(JobState.Succeeded),
            await SucceededWithAsync(jobs, StoredResult.Dropped(2_000_000)),
        ];

        var caught = new List<Type>();
        foreach (var id in ids)
        {
            try
            {
                await node.Client.GetResultAsync<string>(id, Ct);
            }
            catch (InvalidOperationException exception)
            {
                caught.Add(exception.GetType());
            }
        }

        caught.Should().Equal(
            typeof(JobNotFoundException), typeof(JobNotFinishedException), typeof(JobResultNotStoredException), typeof(JobResultNotStoredException));
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-19")]
    public async Task AJobThatSucceedsBetweenTheResultReadAndTheJobRead_HasItsResultRead()
    {
        var (jobs, node) = await StartAsync();
        await using var _ = node;
        var (id, claim) = await jobs.ProcessingAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Store.HoldReads = release.Task;

        var read = node.Client.GetResultAsync<string>(id, Ct);
        await Eventually.Async(() => node.Store.JobReads == 1, "the client found no result and reads the job");
        (await jobs.Store.MarkJobSucceededWithResultAsync(id, claim.LeaseToken, "runner", null, StoredResult.Of("\"late\""), Ct)).Should().NotBeNull();
        release.SetResult();

        (await read).Should().Be("late");
        node.Store.ResultReads.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "TECH-33")]
    [Trait("Req", "TECH-19")]
    public async Task AStoreWithoutResultStorage_IsNotSupported_NamingTheStore_AndItsResultsAreNotRead()
    {
        var (jobs, node) = await StartAsync(StoreCapabilities.PushNotifications);
        await using var _ = node;
        var id = await SucceededWithAsync(jobs, StoredResult.Of("\"kept\""));

        await FluentActions.Awaiting(() => node.Client.GetResultAsync<string>(id, Ct)).Should().ThrowAsync<NotSupportedException>()
            .WithMessage($"The store {typeof(ObservedStore).FullName} does not keep job results (StoreCapabilities.ResultStorage)*");
        node.Store.ResultReads.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task AFailedStoreRead_IsLoggedWithTheJobId_AndThrown()
    {
        var (jobs, node) = await StartAsync();
        await using var _ = node;
        var id = await SucceededWithAsync(jobs, StoredResult.Of("\"kept\""));
        var failure = new IOException("connection reset");
        node.Store.ResultReadFailure = failure;

        (await FluentActions.Awaiting(() => node.Client.GetResultAsync<string>(id, Ct)).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);

        var entry = node.Logged("JobReadFailed").Should().ContainSingle().Which;
        (entry.EventId.Id, entry.Level, entry.Exception).Should().Be((2002, LogLevel.Error, (Exception?)failure));
        entry.Message.Should().Contain(id.Value);
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task TheArgumentsAndTheCallersCancellation_AreChecked()
    {
        var (jobs, node) = await StartAsync();
        await using var _ = node;
        var id = await SucceededWithAsync(jobs, StoredResult.Of("\"kept\""));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => node.Client.GetResultAsync<string>(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => node.Client.GetResultAsync<string>(id, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        node.Logged("JobReadFailed").Should().BeEmpty("the caller's cancellation is not a failure");
    }
}
