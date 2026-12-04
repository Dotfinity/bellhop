using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Jobs;

public sealed class EnqueueTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-120")]
    [Trait("Req", "TECH-19")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enqueue_StoresTheJobEnqueued_WithItsNamePayloadAndQueue(bool worker)
    {
        var storeClock = new FakeTimeProvider(JobNode.Start.AddHours(3));
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(storeClock), worker, claims: false);

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada@example.com", 2), ct: Ct)).JobId;

        var job = await node.Client.GetAsync(id, Ct);
        job.Should().NotBeNull();
        job!.Id.Should().Be(id);
        job.State.Should().Be(JobState.Enqueued);
        job.Name.Should().Be("PlainJob");
        new SystemTextJsonJobSerializer().Deserialize(job.Payload, typeof(PlainJob)).Should().Be(new PlainJob("ada@example.com", 2));
        job.Queue.Should().Be(BellhopWorkerOptions.DefaultQueue, "a job whose type names no queue goes to the queue a default worker drains");
        job.Priority.Should().Be(0);
        job.CreatedAt.Should().Be(storeClock.GetUtcNow(), "the store's clock, not the node's, stamps the job");
        job.ScheduledAt.Should().BeNull();
        job.RetryAt.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task Enqueue_StoresTheStableNameFromJobName()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));

        var id = (await node.Client.EnqueueAsync(new SendWelcomeEmail("ada@example.com"), ct: Ct)).JobId;

        (await node.Client.GetAsync(id, Ct))!.Name.Should().Be("send-welcome-email");
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task Enqueue_ReturnsTheId_OnlyOnceTheStoreHasStoredTheJob()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start))) { HoldCreation = release.Task };
        await using var node = await JobNode.StartAsync(store);

        var enqueue = node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct);
        await Task.Delay(50, Ct);
        enqueue.IsCompleted.Should().BeFalse("the store has not stored the job yet");
        (await store.Inner.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();

        release.SetResult();
        var id = (await enqueue).JobId;
        (await store.Inner.GetJobAsync(id, Ct)).Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task ConcurrentEnqueues_FromSeveralTasksAndNodes_EachReturnADifferentStoredId()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        var nodes = new List<JobNode>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                nodes.Add(await JobNode.StartAsync(store, worker: i == 0));
            }

            var ids = new ConcurrentBag<JobId>();
            await Task.WhenAll(Enumerable.Range(0, 12).Select(task => Task.Run(
                async () =>
                {
                    var client = nodes[task % nodes.Count].Client;
                    for (var n = 0; n < 50; n++)
                    {
                        ids.Add((await client.EnqueueAsync(new PlainJob($"task {task}", n), ct: Ct)).JobId);
                    }
                },
                Ct)));

            ids.Should().HaveCount(600).And.OnlyHaveUniqueItems();
            foreach (var id in ids)
            {
                (await store.GetJobAsync(id, Ct)).Should().NotBeNull($"{id} was returned, so it is stored");
            }

            (await store.GetJobAsync(Payloads.NthId(601), Ct)).Should().BeNull("every stored job was returned");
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
    [Trait("Req", "REQ-120")]
    [Trait("Req", "TECH-20")]
    [Trait("Req", "INV-123")]
    public async Task QueueAndPriorityGivenPerCall_WinOverTheFluentAndAttributeValues()
    {
        await using var node = await JobNode.StartAsync(
            new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)),
            configure: bellhop => bellhop.ConfigureJob<AttributedJob>(job => job.Queue("fluent-queue").Priority(3)));

        var perCall = (await node.Client.EnqueueAsync(new AttributedJob(), new EnqueueOptions { Queue = "call-queue", Priority = 9 }, Ct)).JobId;
        var fluent = (await node.Client.EnqueueAsync(new AttributedJob(), ct: Ct)).JobId;
        var empty = (await node.Client.EnqueueAsync(new AttributedJob(), new EnqueueOptions(), Ct)).JobId;

        await ShouldBeIn(node, perCall, "call-queue", 9);
        await ShouldBeIn(node, fluent, "fluent-queue", 3);
        await ShouldBeIn(node, empty, "fluent-queue", 3);
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    [Trait("Req", "TECH-20")]
    [Trait("Req", "INV-123")]
    public async Task StoredQueueAndPriority_ArePerCallThenFluentThenAttributeThenDefault_ForRandomLayers()
    {
        await RandomCases.ForAllAsync(40, async random =>
        {
            var attributed = random.Chance();
            var fluentQueue = random.Chance() ? $"fluent-{random.Next(100)}" : null;
            int? fluentPriority = random.Chance() ? random.Next(-50, 50) : null;
            var callQueue = random.Chance() ? $"call-{random.Next(100)}" : null;
            int? callPriority = random.Chance() ? random.Next(-50, 50) : null;

            await using var node = await JobNode.StartAsync(
                new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)),
                worker: random.Chance(),
                claims: false,
                configure: bellhop =>
                {
                    void Fluent(JobMetadataBuilder job)
                    {
                        if (fluentQueue is not null)
                        {
                            job.Queue(fluentQueue);
                        }

                        if (fluentPriority is { } priority)
                        {
                            job.Priority(priority);
                        }
                    }

                    if (attributed)
                    {
                        bellhop.ConfigureJob<AttributedJob>(Fluent);
                    }
                    else
                    {
                        bellhop.ConfigureJob<BareJob>(Fluent);
                    }
                });

            var options = callQueue is null && callPriority is null && random.Chance()
                ? null
                : new EnqueueOptions { Queue = callQueue, Priority = callPriority };
            var id = attributed
                ? (await node.Client.EnqueueAsync(new AttributedJob(), options, Ct)).JobId
                : (await node.Client.EnqueueAsync(new BareJob(), options, Ct)).JobId;

            await ShouldBeIn(
                node,
                id,
                callQueue ?? fluentQueue ?? (attributed ? "attribute-queue" : BellhopWorkerOptions.DefaultQueue),
                callPriority ?? fluentPriority ?? (attributed ? 7 : 0));
        });
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task JobPassedAsAnInterface_IsStoredAsItsRegisteredType()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        IJob job = new PlainJob("a", 1);

        var id = (await node.Client.EnqueueAsync(job, ct: Ct)).JobId;

        (await node.Client.GetAsync(id, Ct))!.Name.Should().Be("PlainJob");
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    [Trait("Req", "REQ-121")]
    [Trait("Req", "TECH-6")]
    public async Task DerivedJob_OfAPolymorphicBaseThatDeclaresIt_IsStoredUnderTheBase()
    {
        await using var node = await JobNode.StartAsync(
            new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)),
            configure: bellhop => bellhop.AddJob<PaymentJob, NoopHandler<PaymentJob>>());
        var serializer = new SystemTextJsonJobSerializer();

        List<JobId> ids =
        [
            (await node.Client.EnqueueAsync<PaymentJob>(new CardPayment("4242"), ct: Ct)).JobId,
            (await node.Client.EnqueueAsync(new CardPayment("4242"), ct: Ct)).JobId,
            (await node.Client.ScheduleAsync<PaymentJob>(new CardPayment("4242"), TimeSpan.FromMinutes(5), ct: Ct)).JobId,
        ];

        foreach (var id in ids)
        {
            var job = (await node.Client.GetAsync(id, Ct))!;
            job.Name.Should().Be("PaymentJob");
            serializer.Deserialize(job.Payload, typeof(PaymentJob)).Should().Be(new CardPayment("4242"), "the discriminator and the derived data are stored");
        }
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    [Trait("Req", "TECH-6")]
    public async Task DerivedJob_OfARegisteredBaseThatDoesNotDeclareIt_IsRejected_AndNothingIsStored()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: bellhop => bellhop.AddJob<PaymentJob, NoopHandler<PaymentJob>>());

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync<PaymentJob>(new CashPayment(5), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The job type Bellhop.Tests.TestSupport.CashPayment is not registered, and the registered type Bellhop.Tests.TestSupport.PaymentJob " +
                "it derives from does not declare it with [JsonDerivedType(typeof(CashPayment), ...)]*");

        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
        node.Logged("JobCreationFailed").Should().BeEmpty("the caller's mistake is thrown, not logged as a failure");
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task UnregisteredJobType_IsRejected_AndNothingIsStored()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store);

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new SumJob(1, 2), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The job type Bellhop.Tests.TestSupport.SumJob is not registered*AddJob<SumJob, THandler>()*");

        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task NullJob_IsRejected()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync<PlainJob>(null!, ct: Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => node.Client.GetAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
    }

    // Keyed by name, so test discovery never has to serialize a NUL or a lone surrogate.
    private static readonly Dictionary<string, (string Value, string Problem)> InvalidNames = new()
    {
        ["empty"] = ("", "*empty or white space*"),
        ["blank"] = (" ", "*empty or white space*"),
        ["padded"] = (" padded", "*starts or ends with white space*"),
        ["nul"] = ("a\0b", "*NUL character at position 1*"),
        ["lone surrogate"] = ("a\uD800b", "*unpaired surrogate at position 1*"),
        ["line break"] = ("a\r\nFAKE LOG LINE", "*control character at position 1*"),
        ["C1 control"] = ("a\u0085b", "*control character at position 1*"),
        ["too long"] = (new string('q', NewJob.MaxQueueLength + 1), "*201 characters long; at most 200*"),
    };

    [Theory]
    [Trait("Req", "TECH-20")]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("padded")]
    [InlineData("nul")]
    [InlineData("lone surrogate")]
    [InlineData("line break")]
    [InlineData("C1 control")]
    [InlineData("too long")]
    public async Task InvalidQueueGivenPerCall_IsRejected_WithoutQuotingIt_AndNothingIsStoredOrLogged(string invalid)
    {
        var (queue, problem) = InvalidNames[invalid];
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store);

        foreach (var call in CreatingCalls(node.Client, new EnqueueOptions { Queue = queue }))
        {
            var thrown = await FluentActions.Awaiting(call).Should().ThrowAsync<ArgumentException>()
                .WithMessage("EnqueueOptions.Queue is not a valid queue name, so nothing was stored. " + problem);
            if (queue.Trim().Length > 0)
            {
                thrown.Which.Message.Should().NotContain(queue.Trim(), "the queue may come from user input and is never quoted");
            }
        }

        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
        node.Logs.Entries.Should().NotContain(e => e.EventId.Id >= 2000, "the caller's mistake is thrown, not logged");
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task ConfiguredQueueThatNoStoreCanKeep_IsRejected_NamingWhereItCameFrom()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store,
            configure: bellhop => bellhop.ConfigureJob<BareJob>(job => job.Queue(new string('q', NewJob.MaxQueueLength + 1))));

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new BareJob(), ct: Ct))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The queue configured for job \"BareJob\" is not a valid queue name, so nothing was stored.*201 characters long*");

        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-20")]
    public async Task QueueOfTheLongestAllowedLength_IsStored()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        var queue = new string('q', NewJob.MaxQueueLength);

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), new EnqueueOptions { Queue = queue }, Ct)).JobId;

        (await node.Client.GetAsync(id, Ct))!.Queue.Should().Be(queue);
    }

    [Theory]
    [Trait("Req", "REQ-120")]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("padded")]
    [InlineData("nul")]
    [InlineData("lone surrogate")]
    [InlineData("line break")]
    [InlineData("C1 control")]
    [InlineData("too long")]
    public void NewJob_RejectsANameOrQueueThatNoStoreCanKeep_WithoutQuotingIt(string invalid)
    {
        var (value, problem) = InvalidNames[invalid];

        foreach (var (create, parameter) in new (Func<NewJob>, string)[]
        {
            (() => new NewJob(value, "{}", "default"), "name"),
            (() => new NewJob("PlainJob", "{}", value), "queue"),
        })
        {
            var thrown = FluentActions.Invoking(create).Should().Throw<ArgumentException>()
                .WithMessage($"The {parameter} is not valid. {problem}").Which;
            thrown.ParamName.Should().Be(parameter);
            if (value.Trim().Length > 0)
            {
                thrown.Message.Should().NotContain(value.Trim());
            }
        }
    }

    [Fact]
    [Trait("Req", "TECH-20")]
    public void EnqueueOptions_CarriesEverySettingTheContractNames()
    {
        var properties = typeof(EnqueueOptions).GetProperties().ToDictionary(p => p.Name, p => p.PropertyType);

        properties.Should().BeEquivalentTo(new Dictionary<string, Type>
        {
            ["Queue"] = typeof(string),
            ["Priority"] = typeof(int?),
            ["UniqueKey"] = typeof(string),
            ["DuplicatePolicy"] = typeof(DuplicatePolicy?),
            ["Tags"] = typeof(IReadOnlyList<string>),
            ["Timeout"] = typeof(TimeSpan?),
            ["MaxAttempts"] = typeof(int?),
            ["RetryDelays"] = typeof(IReadOnlyList<TimeSpan>),
            ["ConcurrencyKey"] = typeof(string),
            ["Transaction"] = typeof(System.Data.Common.DbTransaction),
        });
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task ClientBeforeTheNodeRuns_FailsClearly_AndCreatesNoStore()
    {
        var created = 0;
        var builder = HostingTesting.Builder();
        builder.Services.AddBellhop(bellhop => bellhop
            .UseStore(_ =>
            {
                created++;
                return new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
            })
            .AddClient()
            .AddJob<PlainJob, PlainJobHandler>());
        using var host = builder.Build();
        var client = host.Services.GetRequiredService<IJobClient>();

        await FluentActions.Awaiting(() => client.EnqueueAsync(new PlainJob("a", 1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("The Bellhop node is not running*");
        await FluentActions.Awaiting(() => client.GetAsync(Payloads.NthId(1), Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("The Bellhop node is not running*");
        created.Should().Be(0, "the client never creates the store ahead of the node");

        await host.StartAsync(Ct);
        (await client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).JobId.Should().Be(Payloads.NthId(1));
        await host.StopAsync(Ct);
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task NodeThatFailedToStart_LeavesTheClientRefusing()
    {
        var builder = HostingTesting.Builder();
        builder.Services.AddBellhop(bellhop => bellhop
            .UseStore(new RecordingJobStore(new ConcurrentQueue<string>(), storedVersion: 3, expectedVersion: 2))
            .AddClient()
            .AddJob<PlainJob, PlainJobHandler>());
        using var host = builder.Build();

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

        await FluentActions.Awaiting(() => host.Services.GetRequiredService<IJobClient>().EnqueueAsync(new PlainJob("a", 1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("The Bellhop node is not running*NodeStartFailed*");
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task StartCancelledAfterTheNodeWasMarkedRunning_LeavesTheClientRefusing()
    {
        using var start = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        var builder = HostingTesting.Builder();
        builder.Services.AddBellhop(bellhop => bellhop
            .UseStore(store)
            .AddWorker()
            .AddJob<PlainJob, PlainJobHandler>());
        builder.Services.AddSingleton<INodeStartupStep>(new CancellingStep(start));
        using var host = builder.Build();

        await FluentActions.Awaiting(() => host.StartAsync(start.Token)).Should().ThrowAsync<OperationCanceledException>();

        host.Node().State.Should().Be(NodeState.StartupFailed);
        await FluentActions.Awaiting(() => host.Services.GetRequiredService<IJobClient>().EnqueueAsync(new PlainJob("a", 1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("The Bellhop node is not running*");
        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task StoreFailure_IsLoggedWithItsEventIdAndThrownToTheCaller()
    {
        var failure = new IOException("connection reset");
        var store = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start))) { CreateFailure = failure };
        await using var node = await JobNode.StartAsync(store);

        foreach (var call in CreatingCalls(node.Client, null))
        {
            (await FluentActions.Awaiting(call).Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        }

        var logged = node.Logged("JobCreationFailed");
        logged.Should().HaveCount(3);
        logged.Should().AllSatisfy(entry =>
        {
            entry.EventId.Id.Should().Be(2001);
            entry.Level.Should().Be(LogLevel.Error);
            entry.Exception.Should().BeSameAs(failure);
            entry.Message.Should().Contain("\"PlainJob\"").And.Contain("\"default\"").And.Contain("may still have been stored");
        });
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task StoreReturningNoId_IsAFailure()
    {
        await using var node = await JobNode.StartAsync(new NullIdStore());

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*returned no id from CreateJobAsync*");
        node.Logged("JobCreationFailed").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task SerializerFailure_IsLoggedAndThrown_AndNothingIsStored()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store,
            configure: bellhop => bellhop.Services.AddSingleton<IJobSerializer>(new ThrowingSerializer()));

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct)).Should().ThrowAsync<JobPayloadException>();

        node.Logged("JobCreationFailed").Should().ContainSingle().Which.Exception.Should().BeOfType<JobPayloadException>();
        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task CallersCancellation_IsThrown_AndNotLoggedAsAFailure()
    {
        var store = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)))
        {
            HoldCreation = new TaskCompletionSource().Task,
        };
        await using var node = await JobNode.StartAsync(store);
        using var cancel = new CancellationTokenSource();

        var enqueue = node.Client.EnqueueAsync(new PlainJob("a", 1), ct: cancel.Token);
        await cancel.CancelAsync();

        await FluentActions.Awaiting(() => enqueue).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), ct: cancel.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        node.Logged("JobCreationFailed").Should().BeEmpty();
        (await store.Inner.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task GetAsync_ForAnIdNoJobHas_ReturnsNull()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));

        (await node.Client.GetAsync(new JobId("no-such-job"), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task ReadFailure_IsLoggedWithTheJobId_AndThrown()
    {
        var failure = new IOException("connection reset");
        var store = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start))) { ReadFailure = failure };
        await using var node = await JobNode.StartAsync(store);

        (await FluentActions.Awaiting(() => node.Client.GetAsync(new JobId("job-7"), Ct)).Should().ThrowAsync<IOException>())
            .Which.Should().BeSameAs(failure);

        var entry = node.Logged("JobReadFailed").Should().ContainSingle().Which;
        entry.EventId.Id.Should().Be(2002);
        entry.Message.Should().Contain("job-7");
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public async Task ApplicationCode_CanUseATestDoubleInPlaceOfTheClient()
    {
        var builder = HostingTesting.Builder();
        var fake = new FakeJobClient();
        builder.Services.AddSingleton<IJobClient>(fake);
        builder.Services.AddSingleton<SignupService>();
        builder.Services.AddBellhop(bellhop => bellhop.AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>());
        using var host = builder.Build();

        await host.Services.GetRequiredService<SignupService>().SignUpAsync("ada@example.com", Ct);

        fake.Enqueued.Should().Equal(new SendWelcomeEmail("ada@example.com"));
    }

    [Fact]
    [Trait("Req", "TECH-19")]
    public void CorePackage_HasNoStaticEntryPointForScheduling()
    {
        var publicTypes = typeof(IJobClient).Assembly.GetExportedTypes();
        var statics = publicTypes.SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)).ToList();

        string[] scheduling = ["Enqueue", "Schedule", "Continue", "Chain", "Batch"];
        statics.OfType<MethodInfo>().Where(m => scheduling.Any(word => m.Name.Contains(word, StringComparison.Ordinal)))
            .Should().BeEmpty("scheduling, continuations, chains and batches included, goes through the injected IJobClient");
        typeof(IJobClient).GetMethods().Where(m => m.Name is "ContinueWithAsync" or "ChainAsync" or "CreateBatchAsync" or "GetBatchAsync")
            .Select(m => (m.Name, m.IsStatic))
            .Should().BeEquivalentTo(
                [("ContinueWithAsync", false), ("ChainAsync", false), ("CreateBatchAsync", false), ("GetBatchAsync", false)],
                "each is an ordinary method of the client");
        statics.Where(m => m switch
            {
                PropertyInfo p => p.PropertyType == typeof(IJobClient),
                FieldInfo f => f.FieldType == typeof(IJobClient),
                MethodInfo method => method.ReturnType == typeof(IJobClient),
                _ => false,
            })
            .Should().BeEmpty("there is no static client accessor");
        typeof(IJobClient).IsInterface.Should().BeTrue();
    }

    internal static IEnumerable<Func<Task<EnqueueResult>>> CreatingCalls(IJobClient client, EnqueueOptions? options, object? job = null)
    {
        job ??= new PlainJob("a", 1);
        yield return () => client.EnqueueAsync(job, options, Ct);
        yield return () => client.ScheduleAsync(job, JobNode.Start.AddHours(1), options, Ct);
        yield return () => client.ScheduleAsync(job, TimeSpan.FromHours(1), options, Ct);
    }

    private static async Task ShouldBeIn(JobNode node, JobId id, string queue, int priority)
    {
        var job = await node.Client.GetAsync(id, Ct);
        (job!.Queue, job.Priority).Should().Be((queue, priority));
    }

    /// <summary>Cancels the host's start in the last stage, so the start fails at the worker's start.</summary>
    private sealed class CancellingStep(CancellationTokenSource start) : INodeStartupStep
    {
        public NodeStartupStage Stage => NodeStartupStage.Reconcile;

        public Task RunAsync(IJobStore? store, CancellationToken ct)
        {
            start.Cancel();
            return Task.CompletedTask;
        }
    }

    private sealed class SignupService(IJobClient jobs)
    {
        public Task SignUpAsync(string email, CancellationToken ct) => jobs.EnqueueAsync(new SendWelcomeEmail(email), ct: ct);
    }

    private sealed class FakeJobClient : IJobClient
    {
        public List<object> Enqueued { get; } = [];

        public Task<EnqueueResult> EnqueueAsync<TJob>(TJob job, EnqueueOptions? options = null, CancellationToken ct = default)
            where TJob : notnull
        {
            Enqueued.Add(job);
            return Task.FromResult(new EnqueueResult(new JobId($"fake-{Enqueued.Count}"), WasDuplicate: false));
        }

        public async Task<IReadOnlyList<EnqueueResult>> EnqueueManyAsync<TJob>(
            IEnumerable<TJob> jobs, Func<TJob, EnqueueOptions?>? options = null, CancellationToken ct = default)
            where TJob : notnull
        {
            var results = new List<EnqueueResult>();
            foreach (var job in jobs)
            {
                results.Add(await EnqueueAsync(job, options?.Invoke(job), ct));
            }

            return results;
        }

        public Task<EnqueueResult> ScheduleAsync<TJob>(TJob job, DateTimeOffset at, EnqueueOptions? options = null, CancellationToken ct = default)
            where TJob : notnull => EnqueueAsync(job, options, ct);

        public Task<EnqueueResult> ScheduleAsync<TJob>(TJob job, TimeSpan delay, EnqueueOptions? options = null, CancellationToken ct = default)
            where TJob : notnull => EnqueueAsync(job, options, ct);

        public Task<JobInfo?> GetAsync(JobId jobId, CancellationToken ct = default) => Task.FromResult<JobInfo?>(null);

        public Task<T?> GetResultAsync<T>(JobId jobId, CancellationToken ct = default) => Task.FromResult<T?>(default);

        public Task<JobInfo?> WaitForCompletionAsync(JobId jobId, TimeSpan timeout, CancellationToken ct = default) =>
            Task.FromResult<JobInfo?>(null);

        public Task<JobState?> CancelAsync(JobId jobId, CancellationToken ct = default) => Task.FromResult<JobState?>(null);

        public Task<bool> RequeueAsync(JobId jobId, CancellationToken ct = default) => Task.FromResult(false);

        public Task<DeadLetterRequeueResult> RequeueDeadLetteredAsync(DeadLetterFilter filter, CancellationToken ct = default) =>
            Task.FromResult(new DeadLetterRequeueResult(0, 0, 0));

        public Task<bool> DeleteAsync(JobId jobId, CancellationToken ct = default) => Task.FromResult(false);

        public Task<EnqueueResult> ContinueWithAsync<TJob>(
            JobId parentId, TJob job, ContinuationCondition condition, EnqueueOptions? options = null, CancellationToken ct = default)
            where TJob : notnull => EnqueueAsync(job, options, ct);

        public async Task<IReadOnlyList<EnqueueResult>> ChainAsync(IReadOnlyList<ChainStep> steps, CancellationToken ct = default)
        {
            var results = new List<EnqueueResult>(steps.Count);
            foreach (var step in steps)
            {
                results.Add(await EnqueueAsync(step.Job, step.Options, ct));
            }

            return results;
        }

        public async Task<BatchResult> CreateBatchAsync(
            string name, IReadOnlyList<BatchJob> jobs, IReadOnlyList<BatchContinuation>? continuations = null, CancellationToken ct = default)
        {
            var members = new List<EnqueueResult>(jobs.Count);
            foreach (var job in jobs)
            {
                members.Add(await EnqueueAsync(job.Job, job.Options, ct));
            }

            var released = new List<EnqueueResult>();
            foreach (var continuation in continuations ?? [])
            {
                released.Add(await EnqueueAsync(continuation.Job, continuation.Options, ct));
            }

            return new BatchResult($"fake-batch-{name}", members, released);
        }

        public Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct = default) => Task.FromResult<BatchInfo?>(null);
    }

    private sealed class ThrowingSerializer : IJobSerializer
    {
        public string Serialize(object job, Type jobType) => throw new FormatException("cannot write");

        public object? Deserialize(string payload, Type jobType) => throw new FormatException("cannot read");
    }

    private sealed class NullIdStore : IJobStore
    {
        private readonly InMemoryJobStore _inner = new(new FakeTimeProvider(JobNode.Start));

        public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct) => _inner.GetUtcNowAsync(ct);

        public Task<StoreSchema> GetSchemaAsync(CancellationToken ct) => _inner.GetSchemaAsync(ct);

        public Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct) => _inner.MigrateAsync(ct);

        public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct) => _inner.GetCapabilitiesAsync(ct);

        public Task<JobCreation> CreateJobAsync(NewJob job, string node, CancellationToken ct) => Task.FromResult<JobCreation>(null!);

        public Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct) =>
            Task.FromResult<JobCreation>(null!);

        public Task<JobCreation?> CreateContinuationAsync(NewJob job, ContinuationCondition condition, string node, CancellationToken ct) =>
            _inner.CreateContinuationAsync(job, condition, node, ct);

        public Task<IReadOnlyList<JobCreation>> CreateChainAsync(IReadOnlyList<NewJob> steps, string node, CancellationToken ct) =>
            _inner.CreateChainAsync(steps, node, ct);

        public Task<BatchCreation> CreateBatchAsync(NewBatch batch, string node, CancellationToken ct) =>
            _inner.CreateBatchAsync(batch, node, ct);

        public Task<BatchInfo?> GetBatchAsync(string batchId, CancellationToken ct) => _inner.GetBatchAsync(batchId, ct);

        public Task<IReadOnlyList<BatchRemoval>> RemoveExpiredBatchesAsync(
            TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
            _inner.RemoveExpiredBatchesAsync(succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, node, ct);

        public Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct) => _inner.GetJobAsync(jobId, ct);

        public Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct) => _inner.PromoteDueJobsAsync(maxCount, lookAhead, node, ct);

        public Task<ClaimedJob?> ClaimJobAsync(JobClaim claim, CancellationToken ct) => _inner.ClaimJobAsync(claim, ct);

        public Task<DateTimeOffset?> RenewLeaseAsync(JobId jobId, string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
            _inner.RenewLeaseAsync(jobId, leaseToken, leaseDuration, ct);

        public Task<ResolvedContinuations?> MarkJobSucceededAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
            _inner.MarkJobSucceededAsync(jobId, leaseToken, node, parameters, ct);

        public Task<ResolvedContinuations?> MarkJobFailedAsync(
            JobId jobId, string leaseToken, string node, JobFailure failure, TimeSpan? retryDelay, JobTransitionReason reason, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
            _inner.MarkJobFailedAsync(jobId, leaseToken, node, failure, retryDelay, reason, parameters, ct);

        public Task<IReadOnlyList<JobTransition>?> GetJobHistoryAsync(JobId jobId, CancellationToken ct) => _inner.GetJobHistoryAsync(jobId, ct);

        public Task<bool> SetQueuePausedAsync(string queue, bool paused, CancellationToken ct) => _inner.SetQueuePausedAsync(queue, paused, ct);

        public Task<bool> SetQueueConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct) =>
            _inner.SetQueueConcurrencyLimitAsync(queue, limit, ct);

        public Task<bool> SetMaintenanceAsync(bool maintenanceOn, CancellationToken ct) => _inner.SetMaintenanceAsync(maintenanceOn, ct);

        public Task<ProcessingControls> GetProcessingControlsAsync(CancellationToken ct) => _inner.GetProcessingControlsAsync(ct);

        public Task RecordHeartbeatAsync(NodeHeartbeat heartbeat, CancellationToken ct) => _inner.RecordHeartbeatAsync(heartbeat, ct);

        public Task<IReadOnlyList<JobId>> ReturnUnroutableJobsAsync(NodeHeartbeat heartbeat, int maxCount, CancellationToken ct) =>
            _inner.ReturnUnroutableJobsAsync(heartbeat, maxCount, ct);

        public Task<IReadOnlyList<JobInfo>> MarkUnroutableJobsAsync(
            TimeSpan unroutableAfter, TimeSpan nodeLostAfter, int maxCount, string node, CancellationToken ct) =>
            _inner.MarkUnroutableJobsAsync(unroutableAfter, nodeLostAfter, maxCount, node, ct);

        public Task<LeaseRecovery> RecoverExpiredLeasesAsync(int maxCount, string node, CancellationToken ct) =>
            _inner.RecoverExpiredLeasesAsync(maxCount, node, ct);

        public Task<bool> ReleaseJobAsync(JobId jobId, string leaseToken, string node, CancellationToken ct) =>
            _inner.ReleaseJobAsync(jobId, leaseToken, node, ct);

        public Task<JobCancellation?> CancelJobAsync(JobId jobId, string node, CancellationToken ct) =>
            _inner.CancelJobAsync(jobId, node, ct);

        public Task<IReadOnlyList<JobId>> GetCancellationRequestsAsync(string node, CancellationToken ct) =>
            _inner.GetCancellationRequestsAsync(node, ct);

        public Task<ResolvedContinuations?> MarkJobCancelledAsync(
            JobId jobId, string leaseToken, string node, JobFailure? failure, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct) =>
            _inner.MarkJobCancelledAsync(jobId, leaseToken, node, failure, parameters, ct);

        public Task<bool> RecordDetachmentAsync(JobId jobId, string leaseToken, AttemptDetachment detachment, CancellationToken ct) =>
            _inner.RecordDetachmentAsync(jobId, leaseToken, detachment, ct);

        public Task<bool> AddJobTagAsync(JobId jobId, string leaseToken, string tag, CancellationToken ct) =>
            _inner.AddJobTagAsync(jobId, leaseToken, tag, ct);

        public Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct) =>
            _inner.AppendJobLogAsync(jobId, leaseToken, append, ct);

        public Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct) => _inner.GetJobLogAsync(jobId, ct);

        public Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct) =>
            _inner.SetJobProgressAsync(jobId, leaseToken, fraction, message, ct);

        public Task<JobRequeue?> RequeueJobAsync(JobId jobId, string node, JobState? requiredState, CancellationToken ct) =>
            _inner.RequeueJobAsync(jobId, node, requiredState, ct);

        public Task<IReadOnlyList<JobId>> QueryDeadLetteredJobsAsync(DeadLetterQuery query, JobIndexPage page, CancellationToken ct) =>
            _inner.QueryDeadLetteredJobsAsync(query, page, ct);

        public Task<JobDeletion?> DeleteJobAsync(JobId jobId, string node, CancellationToken ct) =>
            _inner.DeleteJobAsync(jobId, node, ct);

        public Task<IReadOnlyList<NodeRecord>> GetNodesAsync(CancellationToken ct) => _inner.GetNodesAsync(ct);

        public Task<TimeSpan> GetSchedulingLagAsync(CancellationToken ct) => _inner.GetSchedulingLagAsync(ct);

        public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(CancellationToken ct) => _inner.GetRecurringJobsAsync(ct);

        public Task<bool> AddRecurringJobAsync(RecurringJobRecord job, CancellationToken ct) => _inner.AddRecurringJobAsync(job, ct);

        public Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct) =>
            _inner.CreateOccurrenceAsync(occurrence, node, ct);

        public Task<IReadOnlyList<OccurrenceDecision>> StartWaitingOccurrencesAsync(int maxCount, string node, CancellationToken ct) =>
            _inner.StartWaitingOccurrencesAsync(maxCount, node, ct);

        public Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct) =>
            _inner.GetOccurrencesAsync(recurringJobName, ct);

        public Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct) =>
            _inner.GetLatestOccurrencesAsync(recurringJobName, maxCount, ct);

        public Task<JobRemoval> RemoveExpiredJobsAsync(
            TimeSpan succeededRetention, TimeSpan cancelledRetention, TimeSpan deadLetteredRetention, int maxCount, string node, CancellationToken ct) =>
            _inner.RemoveExpiredJobsAsync(succeededRetention, cancelledRetention, deadLetteredRetention, maxCount, node, ct);

        public Task<RecurringJobOutcome?> GetLastOutcomeAsync(string recurringJobName, CancellationToken ct) =>
            _inner.GetLastOutcomeAsync(recurringJobName, ct);

        public Task<IReadOnlyList<RecurringJobRecord>> GetDueRecurringJobsAsync(int maxCount, CancellationToken ct) =>
            _inner.GetDueRecurringJobsAsync(maxCount, ct);

        public Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct) =>
            _inner.WriteRecurringJobAsync(write, node, ct);

        public Task<IReadOnlyList<RecurringMiss>> GetRecurringMissesAsync(long after, int maxCount, CancellationToken ct) =>
            _inner.GetRecurringMissesAsync(after, maxCount, ct);

        public Task<int> RemoveExpiredRecurringMissesAsync(TimeSpan retention, int maxCount, CancellationToken ct) =>
            _inner.RemoveExpiredRecurringMissesAsync(retention, maxCount, ct);

        public Task<JobClaimById> ClaimJobByIdAsync(JobId jobId, string node, TimeSpan leaseDuration, CancellationToken ct) =>
            _inner.ClaimJobByIdAsync(jobId, node, leaseDuration, ct);

        public Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct) => _inner.GetQueueDepthsAsync(ct);

        public Task WaitForWorkAsync(CancellationToken ct) => _inner.WaitForWorkAsync(ct);

        public Task<JobCounts> GetJobCountsAsync(TimeSpan window, CancellationToken ct) => _inner.GetJobCountsAsync(window, ct);

        public Task<IReadOnlyList<JobSummary>> QueryJobsAsync(JobQuery query, JobIndexPage page, CancellationToken ct) =>
            _inner.QueryJobsAsync(query, page, ct);

        public Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct) =>
            _inner.TakeNotificationLeaseAsync(node, leaseDuration, ct);

        public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
            _inner.RenewNotificationLeaseAsync(leaseToken, leaseDuration, ct);

        public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct) => _inner.ReleaseNotificationLeaseAsync(leaseToken, ct);

        public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) => _inner.GetNotificationLeaseAsync(ct);

        public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
            _inner.PublishNotificationRulesAsync(leaseToken, rules, ct);

        public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) => _inner.GetNotificationRulesAsync(ct);

        public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct) =>
            _inner.CreateNotificationDeliveryAsync(leaseToken, delivery, ct);

        public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct) =>
            _inner.UpdateNotificationDeliveryAsync(leaseToken, update, ct);

        public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct) =>
            _inner.GetNotificationDeliveriesAsync(after, maxCount, ct);

        public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct) =>
            _inner.GetDueNotificationDeliveriesAsync(maxCount, ct);

        public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct) =>
            _inner.RequestNotificationTestAsync(rule, node, ct);

        public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct) =>
            _inner.GetLatestNotificationDeliveriesAsync(state, maxCount, ct);

        public Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct) =>
            _inner.CreateRuleNotificationDeliveryAsync(leaseToken, firing, ct);

        public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct) =>
            _inner.CreateNotificationDigestsAsync(leaseToken, ct);

        public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
            _inner.EvaluateNotificationRuleAsync(leaseToken, evaluation, ct);

        public Task RecordNodeStoppedAsync(string node, CancellationToken ct) => _inner.RecordNodeStoppedAsync(node, ct);

        public Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct) => _inner.CreateApiKeyAsync(key, ct);

        public Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct) => _inner.FindApiKeyAsync(keyHash, ct);

        public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct) => _inner.GetApiKeysAsync(ct);

        public Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct) => _inner.RevokeApiKeyAsync(name, ct);

        public Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct) => _inner.ExpireApiKeysAsync(now, ct);

        public Task WriteNodeSampleAsync(NodeSample sample, CancellationToken ct) => _inner.WriteNodeSampleAsync(sample, ct);

        public Task<IReadOnlyList<NodeSample>> GetNodeSamplesAsync(DateTimeOffset since, CancellationToken ct) => _inner.GetNodeSamplesAsync(since, ct);

        public Task<int> RemoveNodeSamplesAsync(DateTimeOffset before, int maxCount, CancellationToken ct) => _inner.RemoveNodeSamplesAsync(before, maxCount, ct);

        public Task<long> RecordLaunchAsync(NewLaunch launch, int keep, CancellationToken ct) => _inner.RecordLaunchAsync(launch, keep, ct);

        public Task<IReadOnlyList<LaunchInfo>> GetLaunchesAsync(int maxCount, CancellationToken ct) => _inner.GetLaunchesAsync(maxCount, ct);

        public Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct) => _inner.GetTagSummariesAsync(page, ct);

        public Task<IReadOnlyList<ThrottleKeyState>> GetThrottleKeysAsync(string? after, int maxCount, CancellationToken ct) => _inner.GetThrottleKeysAsync(after, maxCount, ct);

        public Task<IReadOnlyList<NodeRecord>> GetNodePageAsync(string? after, int maxCount, CancellationToken ct) => _inner.GetNodePageAsync(after, maxCount, ct);

        public Task<IReadOnlyList<NodeSample>> GetSamplesOfNodesAsync(DateTimeOffset since, IReadOnlyCollection<string> nodes, CancellationToken ct) =>
            _inner.GetSamplesOfNodesAsync(since, nodes, ct);

        public Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobPageAsync(string? after, int maxCount, CancellationToken ct) =>
            _inner.GetRecurringJobPageAsync(after, maxCount, ct);

        public Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(IReadOnlyCollection<string> recurringJobNames, CancellationToken ct) =>
            _inner.GetLastOutcomesAsync(recurringJobNames, ct);

        public Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct) => _inner.GetApiKeyPageAsync(dashboard, after, maxCount, ct);
        public Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct) => _inner.FindApiKeyByNameAsync(name, ct);
        public Task<IReadOnlyList<SeenNode>> GetSeenNodePageAsync(DateTimeOffset heartbeatSince, DateTimeOffset? sampleSince, string? after, int maxCount, CancellationToken ct) =>
            _inner.GetSeenNodePageAsync(heartbeatSince, sampleSince, after, maxCount, ct);
        public Task<DateTimeOffset?> GetLatestHeartbeatAsync(CancellationToken ct) => _inner.GetLatestHeartbeatAsync(ct);
        public Task<RecurringJobRecord?> GetRecurringJobAsync(string name, CancellationToken ct) => _inner.GetRecurringJobAsync(name, ct);





        public Task<IReadOnlyList<QueueSummary>> GetQueuesAsync(string? after, int maxCount, CancellationToken ct) => _inner.GetQueuesAsync(after, maxCount, ct);

        public Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct) => _inner.SetConcurrencyKeyMaxAsync(key, max, ct);

        public Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct) => _inner.SetRateLimitAsync(key, limit, ct);

        public Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct) => _inner.GetThrottlesAsync(ct);

        public Task<IReadOnlyList<JobCreation>> CreateJobsAsync(IReadOnlyList<NewJob> jobs, string node, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobCreation>>([]);

        public Task<ResolvedContinuations?> MarkJobSucceededWithResultAsync(JobId jobId, string leaseToken, string node, IReadOnlyDictionary<string, string>? parameters, StoredResult result, CancellationToken ct) =>
            _inner.MarkJobSucceededWithResultAsync(jobId, leaseToken, node, parameters, result, ct);

        public Task<StoredResult?> GetJobResultAsync(JobId jobId, CancellationToken ct) => _inner.GetJobResultAsync(jobId, ct);

        public Task<bool> AddAsync(JobId jobId, string index, string value, CancellationToken ct) => _inner.AddAsync(jobId, index, value, ct);

        public Task<bool> RemoveAsync(JobId jobId, string index, string value, CancellationToken ct) => _inner.RemoveAsync(jobId, index, value, ct);

        public Task<IReadOnlyList<JobId>> QueryAsync(string index, string value, JobIndexPage page, CancellationToken ct) =>
            _inner.QueryAsync(index, value, page, ct);

        public Task<long> CountAsync(string index, string value, CancellationToken ct) => _inner.CountAsync(index, value, ct);
    }
}
