using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Throttling;

/// <summary>Concurrency keys with placeholders, filled from the serialized job when it is enqueued.</summary>
public sealed class ConcurrencyKeyTemplateTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-157")]
    public async Task APlaceholder_IsFilledFromThePayloadsProperty_AndTheJobIsStoredWithTheFilledKey()
    {
        await using var node = await StartAsync();

        var id = (await node.Client.EnqueueAsync(new TenantTemplateJob(7), ct: Ct)).JobId;

        node.Store.Job(id).ConcurrencyKey.Should().Be("tenant:7");
    }

    [Fact]
    [Trait("Req", "REQ-157")]
    [Trait("Req", "INV-108")]
    public async Task JobsWhoseKeysFillTheSame_AreLimitedTogether_AndOneWhoseKeyFillsAnotherIsNot()
    {
        await using var node = await StartAsync();
        var first = (await node.Client.EnqueueAsync(new TenantTemplateJob(7), ct: Ct)).JobId;
        var second = (await node.Client.EnqueueAsync(new TenantTemplateJob(7), ct: Ct)).JobId;
        var other = (await node.Client.EnqueueAsync(new TenantTemplateJob(8), ct: Ct)).JobId;
        var claim = new JobClaim("worker", ["default"], [node.Store.Job(first).Name], _lease);

        (await node.Store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(first);
        (await node.Store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(other, "tenant:8 is a key of its own");
        (await node.Store.ClaimJobAsync(claim, Ct)).Should().BeNull("the second tenant:7 job shares the first one's key");
        node.Store.Job(second).State.Should().Be(JobState.Enqueued);
    }

    [Theory]
    [Trait("Req", "REQ-157")]
    [InlineData("acme", true, "user:acme:true")]
    [InlineData("acme", false, "user:acme:false")]
    [InlineData("", false, "user::false")]
    [InlineData("{Admin}", true, "user:{Admin}:true")]
    public async Task AStringGivesItsValue_AndABooleanItsName_EachPlaceholderFilledOnce(string name, bool admin, string expected)
    {
        await using var node = await StartAsync();

        var id = (await node.Client.EnqueueAsync(new NamedTemplateJob(name, admin), ct: Ct)).JobId;

        node.Store.Job(id).ConcurrencyKey.Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "REQ-157")]
    public async Task ACamelCaseSerializersNames_MatchThePlaceholderIgnoringCase()
    {
        await using var node = await StartAsync(b => b.Services.AddSingleton<IJobSerializer>(
            new SystemTextJsonJobSerializer(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })));

        var id = (await node.Client.EnqueueAsync(new TenantTemplateJob(7), ct: Ct)).JobId;

        var job = node.Store.Job(id);
        job.Payload.Should().Contain("\"tenantId\"", "the serializer wrote camelCase");
        job.ConcurrencyKey.Should().Be("tenant:7");
    }

    [Fact]
    [Trait("Req", "REQ-157")]
    public async Task AnExactNameMatch_WinsOverOtherNamesMatchingIgnoringCase()
    {
        await using var node = await StartAsync();

        var id = (await node.Client.EnqueueAsync(new ExactTemplateJob(Lower: 1, TenantId: 2), ct: Ct)).JobId;

        node.Store.Job(id).ConcurrencyKey.Should().Be("tenant:2");
    }

    public static TheoryData<IJob, string> UnfillableJobs => new()
    {
        { new MissingPropertyTemplateJob(7), "no top-level property \"Missing\"" },
        { new NamedTemplateJob(null, true), "\"Name\" is null" },
        { new ObjectPropertyTemplateJob(new Animal("rex")), "\"Owner\" is an object" },
        { new ArrayPropertyTemplateJob(["a"]), "\"Tags\" is an array" },
        { new AmbiguousTemplateJob(1, 2), "several top-level properties named \"TenantId\"" },
        { new NamedTemplateJob("bad\u0001name", true), "not a valid concurrency key" },
        { new NamedTemplateJob(new string('n', NewJob.MaxThrottleKeyLength), true), "not a valid concurrency key" },
    };

    [Theory]
    [Trait("Req", "REQ-157")]
    [MemberData(nameof(UnfillableJobs))]
    public async Task AKeyThatCannotBeFilledIntoAValidKey_FailsTheEnqueue_AndStoresNothing(IJob job, string problem)
    {
        await using var node = await StartAsync();

        var call = job switch
        {
            MissingPropertyTemplateJob missing => node.Client.EnqueueAsync(missing, ct: Ct),
            NamedTemplateJob named => node.Client.EnqueueAsync(named, ct: Ct),
            ObjectPropertyTemplateJob owner => node.Client.EnqueueAsync(owner, ct: Ct),
            ArrayPropertyTemplateJob tags => node.Client.EnqueueAsync(tags, ct: Ct),
            AmbiguousTemplateJob ambiguous => node.Client.EnqueueAsync(ambiguous, ct: Ct),
            _ => throw new InvalidOperationException(job.GetType().Name),
        };

        (await FluentActions.Awaiting(() => call).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain(problem).And.Contain("nothing was stored");
        (await node.Store.GetQueueDepthsAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-157")]
    [Trait("Req", "TECH-20")]
    public async Task AnEnqueueOptionsTemplate_IsFilledToo_AndABadOneFailsTheEnqueue()
    {
        await using var node = await StartAsync();

        var id = (await node.Client.EnqueueAsync(new PlainJob("a@example.com", 3), new EnqueueOptions { ConcurrencyKey = "mail:{To}:{Count}" }, Ct)).JobId;
        node.Store.Job(id).ConcurrencyKey.Should().Be("mail:a@example.com:3");

        foreach (var bad in new[] { "mail:{To", "mail:}", "mail:{}", "mail:{To}}", "mail:{Missing}", " mail" })
        {
            await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("b@example.com", 1), new EnqueueOptions { ConcurrencyKey = bad }, Ct))
                .Should().ThrowAsync<ArgumentException>();
        }

        (await node.Store.GetQueueDepthsAsync(Ct)).Should().Equal(new Dictionary<string, long> { ["default"] = 1 });
    }

    [Theory]
    [Trait("Req", "REQ-157")]
    [InlineData(typeof(UnclosedTemplateJob), "[Concurrency] has a key that is not a valid key template")]
    [InlineData(typeof(StrayBraceTemplateJob), "[Concurrency] has a key that is not a valid key template")]
    [InlineData(typeof(EmptyPlaceholderTemplateJob), "[Concurrency] has a key that is not a valid key template")]
    [InlineData(typeof(BracedRateLimitJob), "[RateLimit] has a key with a brace")]
    [InlineData(typeof(PaddedRateLimitJob), "[RateLimit] has the invalid key \" api\"")]
    public void AnAttributeKeyThatIsNoValidTemplate_FailsTheRegistration(Type jobType, string problem)
    {
        var registry = new JobRegistry();

        FluentActions.Invoking(() => registry.Register(jobType, Handlers.Noop(jobType)))
            .Should().Throw<InvalidOperationException>().WithMessage($"*{problem}*");
        registry.Registrations.Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-157")]
    [InlineData("tenant:{TenantId")]
    [InlineData("tenant:}")]
    [InlineData("tenant:{}")]
    [InlineData("tenant:{{TenantId}}")]
    [InlineData("tenant:{Tenant\u0001Id}")]
    public void AFluentKeyThatIsNoValidTemplate_FailsWhereItIsSet(string key)
    {
        var builder = new JobRegistry().Configure(typeof(BareJob));

        FluentActions.Invoking(() => builder.Concurrency(key)).Should().Throw<ArgumentException>().WithParameterName(nameof(key));
        FluentActions.Invoking(() => builder.RateLimit("api:{TenantId}")).Should().Throw<ArgumentException>().WithParameterName(nameof(key));
        FluentActions.Invoking(() => builder.RateLimit("api}")).Should().Throw<ArgumentException>().WithParameterName(nameof(key));
        FluentActions.Invoking(() => builder.RateLimit(" api")).Should().Throw<ArgumentException>().WithParameterName(nameof(key));
        builder.Metadata.Should().BeEquivalentTo(JobMetadata.Empty);
    }

    [Fact]
    [Trait("Req", "REQ-157")]
    public void ABadAttributeTemplate_StopsTheHostBuildingWithTheJob()
    {
        FluentActions.Invoking(() => HostingTesting.Build(b => b.AddJob<UnclosedTemplateJob, NoopHandler<UnclosedTemplateJob>>()))
            .Should().Throw<InvalidOperationException>().WithMessage("*not a valid key template*");
    }

    [Fact]
    [Trait("Req", "REQ-157")]
    [Trait("Req", "INV-108")]
    public async Task ARecurringJobsOccurrences_GetTheirJobTypesThrottles_FilledFromEachOccurrencesPayload()
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b.AddTemplateJobs()
            .AddRecurring("tenant-sync", "0 3 * * *", new TenantTemplateJob(7))
            .AddRecurring("tenant-backfill", "0 5 * * *", new TenantTemplateJob(1))
            .AddRecurring<ThrottledJob>("throttled", "0 4 * * *"));
        await node.RunHeartbeatsAsync();
        var recurring = node.Host.Services.GetRequiredService<IRecurringJobManager>();

        var stored = await recurring.TriggerAsync("tenant-sync", ct: Ct);
        var given = await recurring.TriggerAsync("tenant-backfill", new TenantTemplateJob(8), Ct);
        var throttled = await recurring.TriggerAsync("throttled", ct: Ct);

        new[] { stored, given, throttled }.Should().AllSatisfy(o => o.State.Should().Be(RecurringOccurrenceState.Started));
        store.Job(stored.JobId!).ConcurrencyKey.Should().Be("tenant:7");
        store.Job(given.JobId!).ConcurrencyKey.Should().Be("tenant:8");
        var job = store.Job(throttled.JobId!);
        (job.ConcurrencyKey, job.RateLimitKey, job.IsLongRunning).Should().Be(("smtp", "mail", true));
    }

    [Theory]
    [Trait("Req", "REQ-157")]
    [InlineData(PayloadShape.Text, "not serialized as a JSON document")]
    [InlineData(PayloadShape.Unbalanced, "not serialized as a JSON document")]
    [InlineData(PayloadShape.Array, "not serialized as a JSON object")]
    [InlineData(PayloadShape.Quoted, "not serialized as a JSON object")]
    public async Task ATemplateKey_WithASerializerThatWritesNoJsonObject_FailsTheEnqueue_AndStoresNothing(PayloadShape shape, string problem)
    {
        await using var node = await StartAsync(b => b.Services.AddSingleton<IJobSerializer>(new ShapedSerializer(shape)));

        (await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new TenantTemplateJob(7), ct: Ct)).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain(problem).And.Contain("nothing was stored");
        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), new EnqueueOptions { ConcurrencyKey = "mail:{To}" }, Ct))
            .Should().ThrowAsync<ArgumentException>();
        (await node.Store.GetQueueDepthsAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-157")]
    [Trait("Req", "TECH-20")]
    public async Task AKeyWithNoPlaceholder_NeedsNoJsonPayload()
    {
        await using var node = await StartAsync(b => b.Services.AddSingleton<IJobSerializer>(new ShapedSerializer(PayloadShape.Text)));

        var attributed = (await node.Client.EnqueueAsync(new ThrottledJob(), ct: Ct)).JobId;
        var perEnqueue = (await node.Client.EnqueueAsync(new PlainJob("a", 1), new EnqueueOptions { ConcurrencyKey = "smtp" }, Ct)).JobId;

        node.Store.Job(attributed).ConcurrencyKey.Should().Be("smtp");
        node.Store.Job(attributed).Payload.Should().StartWith("job:", "the payload is not JSON");
        node.Store.Job(perEnqueue).ConcurrencyKey.Should().Be("smtp");
    }

    private static Task<JobNode> StartAsync(Action<BellhopBuilder>? configure = null) =>
        JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)), configure: b =>
        {
            b.AddTemplateJobs();
            configure?.Invoke(b);
        });

    public enum PayloadShape
    {
        Text,
        Unbalanced,
        Array,
        Quoted,
    }

    /// <summary>Wraps the JSON a job serializes to in a payload that is not a JSON object, and unwraps it to read the job.</summary>
    private sealed class ShapedSerializer(PayloadShape shape) : IJobSerializer
    {
        public string Serialize(object job, Type jobType)
        {
            var json = JsonSerializer.Serialize(job, jobType);
            return shape switch
            {
                PayloadShape.Text => $"job:{json}",
                PayloadShape.Unbalanced => $"{{{json}",
                PayloadShape.Array => $"[{json}]",
                _ => JsonSerializer.Serialize(json),
            };
        }

        public object? Deserialize(string payload, Type jobType)
        {
            var json = shape switch
            {
                PayloadShape.Text => payload["job:".Length..],
                PayloadShape.Unbalanced => payload[1..],
                PayloadShape.Array => payload[1..^1],
                _ => JsonSerializer.Deserialize<string>(payload)!,
            };
            return JsonSerializer.Deserialize(json, jobType);
        }
    }
}
