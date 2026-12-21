using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.Execution;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>Typed per-job parameters: set and read by middleware and handler, and stored with the job.</summary>
public sealed class JobParametersTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed record Principal(string Name, IReadOnlyList<string> Roles);

    /// <summary>A stored map that fails when it is read, as one a store hands out lazily over a broken connection.</summary>
    private sealed class UnreadableParameters : IReadOnlyDictionary<string, string>
    {
        public int Count => 1;

        public IEnumerable<string> Keys => throw new InvalidOperationException("the stored map cannot be read");

        public IEnumerable<string> Values => throw new InvalidOperationException("the stored map cannot be read");

        public string this[string key] => throw new InvalidOperationException("the stored map cannot be read");

        public bool ContainsKey(string key) => throw new InvalidOperationException("the stored map cannot be read");

        public bool TryGetValue(string key, out string value) => throw new InvalidOperationException("the stored map cannot be read");

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => throw new InvalidOperationException("the stored map cannot be read");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class CountingSerializer : IJobSerializer
    {
        private readonly SystemTextJsonJobSerializer _inner = new();

        public int Writes { get; private set; }

        public int Reads { get; private set; }

        public string Serialize(object job, Type jobType)
        {
            Writes++;
            return _inner.Serialize(job, jobType);
        }

        public object? Deserialize(string payload, Type jobType)
        {
            Reads++;
            return _inner.Deserialize(payload, jobType);
        }
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public void SetThenGet_RoundTripsEachType_ThroughTheSerializer()
    {
        var parameters = JobContext.CreateForTest().Parameters;
        var principal = new Principal("ada", ["admin", "ops"]);

        parameters.Set("tenant", "acme");
        parameters.Set("count", 42);
        parameters.Set("principal", principal);
        parameters.Set<string?>("nothing", null);

        parameters.Get<string>("tenant").Should().Be("acme");
        parameters.Get<int>("count").Should().Be(42);
        parameters.Get<long>("count").Should().Be(42L, "a value is stored as JSON, so it reads as any type that JSON fits");
        var read = parameters.Get<Principal>("principal");
        read.Should().NotBeSameAs(principal, "Get reads what is stored, as the next attempt would");
        read.Name.Should().Be("ada");
        read.Roles.Should().Equal("admin", "ops");
        parameters.Get<string?>("nothing").Should().BeNull();
        parameters.TryGet<int?>("nothing", out var none).Should().BeTrue();
        none.Should().BeNull();

        parameters.Set("tenant", "globex");
        parameters.Get<string>("tenant").Should().Be("globex", "setting a key again replaces its value");
        parameters.TakeChanges().Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["tenant"] = "\"globex\"",
            ["count"] = "42",
            ["principal"] = """{"Name":"ada","Roles":["admin","ops"]}""",
            ["nothing"] = "null",
        });
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public void MissingKey_ThrowsKeyNotFound_FromGet_AndIsFalseFromTryGet()
    {
        var parameters = JobContext.CreateForTest().Parameters;

        FluentActions.Invoking(() => parameters.Get<string>("tenant"))
            .Should().Throw<KeyNotFoundException>().WithMessage("*\"tenant\"*");
        parameters.TryGet<string>("tenant", out var value).Should().BeFalse();
        value.Should().BeNull();
        parameters.TakeChanges().Should().BeNull("nothing was set");
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public void ValueOfAnotherType_IsRefusedWithTheKeyAndType_WithoutQuotingTheStoredValue()
    {
        var parameters = JobContext.CreateForTest().Parameters;
        parameters.Set("api-key", "s3cr3t-value");
        parameters.Set("principal", new Principal("ada", []));

        FluentActions.Invoking(() => parameters.Get<int>("api-key"))
            .Should().Throw<InvalidOperationException>()
            .Where(e => e.Message.Contains("\"api-key\"", StringComparison.Ordinal)
                && e.Message.Contains("System.Int32", StringComparison.Ordinal)
                && !e.Message.Contains("s3cr3t", StringComparison.Ordinal)
                && e.InnerException == null);
        FluentActions.Invoking(() => parameters.Get<int>("principal")).Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [Trait("Req", "TECH-30")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" padded")]
    [InlineData("line\nbreak")]
    [InlineData("nul\0")]
    public void KeyNoStoreCanKeep_IsRefused_WithoutQuotingIt(string key)
    {
        var parameters = JobContext.CreateForTest().Parameters;

        FluentActions.Invoking(() => parameters.Set(key, 1)).Should().Throw<ArgumentException>()
            .Where(e => key.Trim().Length == 0 || !e.Message.Contains(key, StringComparison.Ordinal));
        FluentActions.Invoking(() => parameters.Set(new string('k', JobParameters.MaxKeyLength + 1), 1)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => parameters.Set(null!, 1)).Should().Throw<ArgumentNullException>();
        parameters.Set(new string('k', JobParameters.MaxKeyLength), 1);
        parameters.TryGet<int>(key, out _).Should().BeFalse("a key that cannot be stored is never found");
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    [Trait("Req", "TECH-104")]
    public void TestContext_WritesAndReadsParametersThroughTheSerializerItIsGiven()
    {
        var serializer = new CountingSerializer();
        var parameters = JobContext.CreateForTest(serializer: serializer).Parameters;

        parameters.Set("count", 3);
        parameters.Get<int>("count").Should().Be(3);

        (serializer.Writes, serializer.Reads).Should().Be((1, 1));
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public async Task SetsFromManyThreadsAtOnce_AreAllKept()
    {
        var parameters = JobContext.CreateForTest().Parameters;

        await Task.WhenAll(Enumerable.Range(0, 64).Select(i => Task.Run(() => parameters.Set($"key-{i}", i), Ct)));

        Enumerable.Range(0, 64).Select(i => parameters.Get<int>($"key-{i}")).Should().Equal(Enumerable.Range(0, 64));
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public async Task MiddlewareSetsBeforeNext_HandlerReadsIt_AndHandlerSets_MiddlewareReadsItAfterNext()
    {
        var log = new PipelineLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddPipeJobs(log).UseMiddleware<ParameterMiddleware>());

        var id = (await node.Client.EnqueueAsync(new PipeJob(1, ReadKey: "tenant", WriteKey: "handled", WriteValue: 7), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        log.Reads["middleware before 1"].Should().BeNull("the job was enqueued without parameters");
        log.Reads["handler 1"].Should().Be("acme-1", "the handler reads through JobContext what the middleware set");
        log.Reads["middleware after 1"].Should().Be(7, "the middleware reads after next what the handler set");
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    [Trait("Req", "TECH-19")]
    public async Task ParametersSetDuringAnExecution_AreStoredWithTheJob_AndReadBackThroughGetAsync()
    {
        var log = new PipelineLog();
        var claimsAnswered = 0;
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)))
        {
            OnClaim = _ => Interlocked.Increment(ref claimsAnswered),
        };
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddPipeJobs(log).UseMiddleware<ParameterMiddleware>());

        // Otherwise the worker's first claim can run the job before it is read unrun.
        await Eventually.Async(() => Volatile.Read(ref claimsAnswered) > 0, "the worker's first claim found nothing");
        var id = (await node.Client.EnqueueAsync(new PipeJob(1, WriteKey: "handled", WriteValue: 7), ct: Ct)).JobId;
        (await node.Client.GetAsync(id, Ct))!.Parameters.Should().BeEmpty();
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var read = await node.Client.GetAsync(id, Ct);
        read!.Parameters.Should().BeEquivalentTo(new Dictionary<string, string> { ["tenant"] = "\"acme-1\"", ["handled"] = "7" });
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public async Task ParameterWrittenIntoTheStoredJobBeforeTheClaim_IsReadableByMiddlewareAndHandler()
    {
        var log = new PipelineLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = store.InsertForTest(
            new NewJob("PipeJob", """{"Number":1,"ReadKey":"tenant"}""", "default"),
            JobState.Enqueued,
            parameters: new Dictionary<string, string> { ["tenant"] = "\"initech\"", ["region"] = "\"eu\"" });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddPipeJobs(log).UseMiddleware<ParameterMiddleware>());

        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        log.Reads["middleware before 1"].Should().Be("initech", "middleware reads the stored parameter");
        log.Reads["handler 1"].Should().Be("acme-1", "and the handler what the middleware then set");
        store.Job(id).Parameters.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["tenant"] = "\"acme-1\"", ["region"] = "\"eu\"" }, "a parameter nobody set is kept");
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public async Task ExecutionThatSetsNothing_LeavesTheStoredParametersAsTheyAre()
    {
        var log = new PipelineLog();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var written = new ConcurrentQueue<IReadOnlyDictionary<string, string>?>();
        var inner = (InMemoryJobStore)store.Inner;
        var id = inner.InsertForTest(
            new NewJob("PipeJob", """{"Number":1}""", "default"), JobState.Enqueued, parameters: new Dictionary<string, string> { ["tenant"] = "\"initech\"" });
        // Set before the node starts: the job is already enqueued, and the node may finish it at once.
        store.OnCompletionParameters = written.Enqueue;
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddPipeJobs(log));

        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        written.Should().Equal([null], "nothing was set, so the success write leaves the parameters alone");
        store.Job(id).Parameters.Should().BeEquivalentTo(new Dictionary<string, string> { ["tenant"] = "\"initech\"" });
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public async Task StoredParametersNoStoreCanKeep_AreLoggedAndDropped_SoTheSuccessWriteStillLands()
    {
        var log = new PipelineLog();
        var written = new ConcurrentQueue<IReadOnlyDictionary<string, string>?>();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)))
        {
            CorruptParameters = stored => new Dictionary<string, string>(stored)
            {
                ["padded "] = "1",
                ["blank"] = " ",
                ["nul"] = "\"a\u0000b\"",
                ["missing"] = null!,
            },
        };
        var inner = (InMemoryJobStore)store.Inner;
        var id = inner.InsertForTest(
            new NewJob("PipeJob", """{"Number":1,"ReadKey":"tenant","WriteKey":"handled","WriteValue":7}""", "default"),
            JobState.Enqueued,
            parameters: new Dictionary<string, string> { ["tenant"] = "\"initech\"" });
        // Set before the node starts: the job is already enqueued, and the node may finish it at once.
        store.OnCompletionParameters = written.Enqueue;
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddPipeJobs(log));

        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        log.Reads["handler 1"].Should().Be("initech", "the valid stored parameter is still read");
        written.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["tenant"] = "\"initech\"", ["handled"] = "7" }, "what no store can keep is not written back");
        var dropped = node.Logged("StoredParametersInvalid").Should().ContainSingle().Subject;
        (dropped.EventId.Id, dropped.Level).Should().Be((2055, LogLevel.Warning));
        dropped.Message.Should().Contain(id.Value).And.Contain("4").And.NotContain("padded");
        node.Logged("JobCompletionFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public async Task StoredParametersReadAsNull_CountAsNone()
    {
        var log = new PipelineLog();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { CorruptParameters = _ => null };
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddPipeJobs(log).AddWorker(o => o.Concurrency = 1));

        var id = (await node.Client.EnqueueAsync(new PipeJob(1, ReadKey: "tenant", WriteKey: "handled", WriteValue: 7), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        log.Reads["handler 1"].Should().BeNull();
        store.Job(id).Parameters.Should().BeEquivalentTo(new Dictionary<string, string> { ["handled"] = "7" });
        node.Logged("JobRunFailed").Should().BeEmpty();
        node.Logged("StoredParametersInvalid").Should().BeEmpty("a store that has no map has no invalid parameter");
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public async Task StoredParametersThatCannotBeRead_FailTheExecution_AndNotTheRun()
    {
        var log = new PipelineLog();
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start))) { CorruptParameters = _ => new UnreadableParameters() };
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddPipeJobs(log));

        var id = (await node.Client.EnqueueAsync(new PipeJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => node.Logged("JobExecutionFailed").Count == 1, "the execution failed");

        node.Logged("JobExecutionFailed").Single().Message.Should().Contain(id.Value);
        node.Logged("JobRunFailed").Should().BeEmpty("a failed execution keeps its slot until the lease ends");
        log.Steps.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    [Trait("Req", "REQ-129")]
    public async Task ParametersSetByAFailedExecution_AreStoredWithTheFailure_SoTheNextAttemptReadsThem()
    {
        var log = new PipelineLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var parameters = new ConcurrentQueue<IReadOnlyDictionary<string, string>?>();
        var observed = new ObservedStore(store) { OnFailureParameters = parameters.Enqueue };
        await using var node = await JobNode.StartAsync(observed, worker: true, configure: b => b.AddPipeJobs(log));

        var id = (await node.Client.EnqueueAsync(new PipeJob(1, WriteKey: "handled", WriteValue: 7, Throw: true), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Failed, "the failure was written");

        store.Job(id).Parameters.Should().Equal(new Dictionary<string, string> { ["handled"] = "7" });
        parameters.Should().ContainSingle().Which.Should().ContainKey("handled");
    }

    [Fact]
    [Trait("Req", "TECH-30")]
    public async Task Store_KeepsTheParametersOfASuccessWrite_RefusesInvalidOnes_AndIgnoresThemOnARefusedWrite()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "node", Ct)).JobId;
        var claim = new JobClaim("node", ["default"], ["PlainJob"], TimeSpan.FromMinutes(1));
        var claimed = (await store.ClaimJobAsync(claim, Ct))!;
        claimed.Job.Parameters.Should().BeEmpty();

        await FluentActions.Awaiting(() => store.MarkJobSucceededAsync(
                id, claimed.LeaseToken, "node", new Dictionary<string, string> { [" padded"] = "1" }, null, Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.MarkJobSucceededAsync(
                id, claimed.LeaseToken, "node", new Dictionary<string, string> { ["empty"] = "" }, null, Ct))
            .Should().ThrowAsync<ArgumentException>();
        store.Job(id).State.Should().Be(JobState.Processing, "a refused argument changes nothing");
        (await store.MarkJobSucceededAsync(id, "another-token", "node", new Dictionary<string, string> { ["stale"] = "1" }, null, Ct))
            .Should().BeNull();
        store.Job(id).Parameters.Should().BeEmpty("a write under another token stores no parameters");

        var parameters = new Dictionary<string, string> { ["tenant"] = "\"acme\"" };
        (await store.MarkJobSucceededAsync(id, claimed.LeaseToken, "node", parameters, null, Ct)).Should().NotBeNull();
        parameters["tenant"] = "\"changed later\"";

        store.Job(id).Parameters.Should().BeEquivalentTo(new Dictionary<string, string> { ["tenant"] = "\"acme\"" }, "the store keeps a copy");
    }
}
