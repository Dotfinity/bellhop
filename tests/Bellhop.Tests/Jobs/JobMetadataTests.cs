using System.Reflection;
using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Scheduling;

namespace Bellhop.Tests.Jobs;

public sealed class JobMetadataTests
{
    private static readonly Type[] _metadataAttributes =
    [
        typeof(QueueAttribute),
        typeof(PriorityAttribute),
        typeof(RetryAttribute),
        typeof(TimeoutAttribute),
        typeof(UniqueAttribute),
        typeof(ConcurrencyAttribute),
        typeof(RateLimitAttribute),
        typeof(LongRunningAttribute),
        typeof(RecurringAttribute),
    ];

    [Fact]
    [Trait("Req", "TECH-17")]
    public void MetadataAttributes_AreDataOnly()
    {
        foreach (var attribute in _metadataAttributes.Append(typeof(JobNameAttribute)))
        {
            attribute.IsSealed.Should().BeTrue($"{attribute.Name} is sealed");
            attribute.BaseType.Should().Be<Attribute>($"{attribute.Name} derives from Attribute directly");
            attribute.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Should().OnlyContain(m => m.IsSpecialName, $"{attribute.Name} declares nothing but property accessors");
            attribute.GetCustomAttribute<AttributeUsageAttribute>()!.Inherited.Should().BeFalse();
        }
    }

    [Theory]
    [Trait("Req", "TECH-17")]
    [InlineData(typeof(BlankQueueJob))]
    [InlineData(typeof(ZeroRetryJob))]
    [InlineData(typeof(NegativeTimeoutJob))]
    [InlineData(typeof(UndefinedPolicyJob))]
    [InlineData(typeof(PaddedConcurrencyJob))]
    [InlineData(typeof(DuplicateRecurringJob))]
    [InlineData(typeof(BlankScheduleJob))]
    [InlineData(typeof(FourFieldScheduleJob))]
    public void ReadingAnInvalidAttribute_RunsNoValidation(Type jobType)
    {
        var act = () => jobType.GetCustomAttributes(inherit: false);

        act.Should().NotThrow();
    }

    [Theory]
    [Trait("Req", "TECH-17")]
    [InlineData(typeof(BlankQueueJob), "[Queue] has the invalid name \"\"")]
    [InlineData(typeof(ZeroRetryJob), "[Retry] has 0 attempts")]
    [InlineData(typeof(NegativeTimeoutJob), "[Timeout] has -5 seconds")]
    [InlineData(typeof(UndefinedPolicyJob), "[Unique] has the undefined policy 42")]
    [InlineData(typeof(PaddedConcurrencyJob), "[Concurrency] has the invalid key \" padded\"")]
    [InlineData(typeof(DuplicateRecurringJob), "[Recurring(\"twice\")] is declared more than once")]
    [InlineData(typeof(BlankScheduleJob), "[Recurring(\"no-schedule\")] has no schedule")]
    public void Register_InvalidAttributeValue_FailsNamingTheTypeAndValue(Type jobType, string problem)
    {
        var registry = new JobRegistry();

        var act = () => registry.Register(jobType, Handlers.Noop(jobType));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"The job type {jobType.FullName} has invalid metadata:*{problem}*");
        registry.Registrations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-17")]
    public void Attributes_GiveTheirValues()
    {
        var metadata = RegisteredMetadata(typeof(AttributedJob));

        metadata.Queue.Should().Be("attribute-queue");
        metadata.Priority.Should().Be(7);
        metadata.MaxAttempts.Should().Be(3);
        metadata.Timeout.Should().Be(TimeSpan.FromSeconds(30));
        metadata.DuplicatePolicy.Should().Be(DuplicatePolicy.Error);
        metadata.ConcurrencyKey.Should().Be("smtp");
        metadata.Recurring.ToDictionary(r => r.Key, r => r.Value.Schedule.ToString()).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["nightly"] = "0 3 * * *",
            ["hourly"] = "0 * * * *",
        });
    }

    [Fact]
    [Trait("Req", "TECH-17")]
    public void FluentValues_GiveTheSameEffectiveValuesAsTheAttributes()
    {
        var registry = new JobRegistry();
        var bare = registry.Register(typeof(BareJob), typeof(NoopHandler<BareJob>));
        registry.Configure(typeof(BareJob))
            .Queue("attribute-queue")
            .Priority(7)
            .Retry(3)
            .Timeout(TimeSpan.FromSeconds(30))
            .Unique(DuplicatePolicy.Error)
            .Concurrency("smtp")
            .Recurring("nightly", Schedule.Parse("0 3 * * *"))
            .Recurring("hourly", Schedule.Parse("0 * * * *"));

        var fluent = registry.GetMetadata(bare);

        fluent.Should().BeEquivalentTo(RegisteredMetadata(typeof(AttributedJob)));
    }

    [Fact]
    [Trait("Req", "TECH-17")]
    public void UniqueWithoutAPolicy_MeansIgnore()
    {
        new UniqueAttribute().Policy.Should().Be(DuplicatePolicy.Ignore);

        var registry = new JobRegistry();
        var registration = registry.Register(typeof(BareJob), typeof(NoopHandler<BareJob>));
        registry.Configure(typeof(BareJob)).Unique();

        registry.GetMetadata(registration).DuplicatePolicy.Should().Be(DuplicatePolicy.Ignore);
    }

    [Fact]
    [Trait("Req", "TECH-17")]
    public void FluentValues_AreValidatedLikeTheAttributes()
    {
        var builder = new JobRegistry().Configure(typeof(BareJob));

        FluentActions.Invoking(() => builder.Queue("")).Should().Throw<ArgumentException>().WithParameterName("name");
        FluentActions.Invoking(() => builder.Queue(" q")).Should().Throw<ArgumentException>().WithParameterName("name");
        FluentActions.Invoking(() => builder.Retry(0)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => builder.Timeout(TimeSpan.Zero)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => builder.Unique((DuplicatePolicy)42)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => builder.Concurrency("k ")).Should().Throw<ArgumentException>().WithParameterName("key");
        FluentActions.Invoking(() => builder.Recurring("r", null!)).Should().Throw<ArgumentNullException>();
        FluentActions.Invoking(() => builder.Recurring(" r", Cron.Daily())).Should().Throw<ArgumentException>().WithParameterName("name");

        builder.Metadata.Should().BeEquivalentTo(JobMetadata.Empty);
    }

    [Fact]
    [Trait("Req", "INV-123")]
    public void QueueSetByAttributeAndFluently_UsesTheFluentQueue()
    {
        var registry = new JobRegistry();
        var registration = registry.Register(typeof(AttributedJob), typeof(NoopHandler<AttributedJob>));
        registry.Configure(typeof(AttributedJob)).Queue("b");

        registry.GetMetadata(registration).Queue.Should().Be("b");
    }

    [Fact]
    [Trait("Req", "INV-123")]
    public void FluentValue_WinsWhetherSetBeforeOrAfterRegistration()
    {
        var before = new JobRegistry();
        before.Configure(typeof(AttributedJob)).Priority(-1);
        var registeredAfter = before.Register(typeof(AttributedJob), typeof(NoopHandler<AttributedJob>));

        var after = new JobRegistry();
        var registeredBefore = after.Register(typeof(AttributedJob), typeof(NoopHandler<AttributedJob>));
        after.Configure(typeof(AttributedJob)).Priority(-1);

        before.GetMetadata(registeredAfter).Priority.Should().Be(-1);
        after.GetMetadata(registeredBefore).Priority.Should().Be(-1);
    }

    [Fact]
    [Trait("Req", "INV-123")]
    public void TwoRegistries_KeepTheirFluentValuesApart()
    {
        var first = new JobRegistry();
        var second = new JobRegistry();
        var inFirst = first.Register(typeof(BareJob), typeof(NoopHandler<BareJob>));
        var inSecond = second.Register(typeof(BareJob), typeof(NoopHandler<BareJob>));

        first.Configure(typeof(BareJob)).Queue("first");

        first.GetMetadata(inFirst).Queue.Should().Be("first");
        second.GetMetadata(inSecond).Queue.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "INV-123")]
    public void EffectiveMetadata_IsFluentOverAttributeOverUnset_ForRandomLayers()
    {
        RandomCases.ForAll(500, random =>
        {
            var fluent = RandomMetadata(random);
            var attribute = RandomMetadata(random);

            var effective = fluent.Over(attribute);

            effective.Queue.Should().Be(fluent.Queue ?? attribute.Queue);
            effective.Priority.Should().Be(fluent.Priority ?? attribute.Priority);
            effective.MaxAttempts.Should().Be(fluent.MaxAttempts ?? attribute.MaxAttempts);
            effective.Timeout.Should().Be(fluent.Timeout ?? attribute.Timeout);
            effective.DuplicatePolicy.Should().Be(fluent.DuplicatePolicy ?? attribute.DuplicatePolicy);
            effective.ConcurrencyKey.Should().Be(fluent.ConcurrencyKey ?? attribute.ConcurrencyKey);
            effective.RateLimitKey.Should().Be(fluent.RateLimitKey ?? attribute.RateLimitKey);
            effective.LongRunning.Should().Be(fluent.LongRunning ?? attribute.LongRunning);

            var names = fluent.Recurring.Keys.Union(attribute.Recurring.Keys).ToList();
            effective.Recurring.Keys.Should().BeEquivalentTo(names);
            foreach (var name in names)
            {
                effective.Recurring[name].Should().Be(
                    fluent.Recurring.TryGetValue(name, out var schedule) ? schedule : attribute.Recurring[name]);
            }
        });
    }

    [Fact]
    [Trait("Req", "INV-123")]
    public void RegisteredJob_UsesFluentThenAttributeThenUnset_ForRandomFluentChoices()
    {
        var attributed = RegisteredMetadata(typeof(AttributedJob));

        RandomCases.ForAll(300, random =>
        {
            var jobType = random.Chance() ? typeof(AttributedJob) : typeof(BareJob);
            var attribute = jobType == typeof(AttributedJob) ? attributed : JobMetadata.Empty;
            var registry = new JobRegistry();
            var configureFirst = random.Chance();
            JobRegistration? registration = configureFirst ? null : registry.Register(jobType, Handlers.Noop(jobType));

            var fluent = RandomMetadata(random);
            var builder = registry.Configure(jobType);
            Apply(fluent, builder);
            registration ??= registry.Register(jobType, Handlers.Noop(jobType));

            var effective = registry.GetMetadata(registration);

            effective.Queue.Should().Be(fluent.Queue ?? attribute.Queue);
            effective.Priority.Should().Be(fluent.Priority ?? attribute.Priority);
            effective.MaxAttempts.Should().Be(fluent.MaxAttempts ?? attribute.MaxAttempts);
            effective.Timeout.Should().Be(fluent.Timeout ?? attribute.Timeout);
            effective.DuplicatePolicy.Should().Be(fluent.DuplicatePolicy ?? attribute.DuplicatePolicy);
            effective.ConcurrencyKey.Should().Be(fluent.ConcurrencyKey ?? attribute.ConcurrencyKey);
            effective.RateLimitKey.Should().Be(fluent.RateLimitKey ?? attribute.RateLimitKey);
            effective.LongRunning.Should().Be(fluent.LongRunning ?? attribute.LongRunning);
            foreach (var name in attribute.Recurring.Keys.Union(fluent.Recurring.Keys))
            {
                if (fluent.Recurring.TryGetValue(name, out var definition))
                {
                    effective.Recurring[name].Schedule.Should().BeSameAs(definition.Schedule);
                }
                else
                {
                    // Each registry reads the attributes itself, so only the text is the same.
                    effective.Recurring[name].Schedule.ToString().Should().Be(attribute.Recurring[name].Schedule.ToString());
                }
            }
        });
    }

    [Fact]
    [Trait("Req", "INV-123")]
    public void NothingSet_LeavesEveryValueUnsetForTheGlobalDefault()
    {
        var metadata = RegisteredMetadata(typeof(BareJob));

        metadata.Should().BeEquivalentTo(JobMetadata.Empty);
    }

    private static JobMetadata RegisteredMetadata(Type jobType)
    {
        var registry = new JobRegistry();
        return registry.GetMetadata(registry.Register(jobType, Handlers.Noop(jobType)));
    }

    private static JobMetadata RandomMetadata(Random random)
    {
        var recurring = new Dictionary<string, RecurringDefinition>(StringComparer.Ordinal);
        for (var i = random.Next(4); i > 0; i--)
        {
            recurring[random.Pick(["nightly", "hourly", "weekly", "r1"])] = new RecurringDefinition(Cron.Daily(hour: random.Next(24)));
        }

        return new JobMetadata
        {
            Queue = random.Chance() ? null : $"queue-{random.Next(5)}",
            Priority = random.Chance() ? null : random.Next(-100, 100),
            MaxAttempts = random.Chance() ? null : random.Next(1, 20),
            Timeout = random.Chance() ? null : TimeSpan.FromSeconds(random.Next(1, 3600)),
            DuplicatePolicy = random.Chance() ? null : random.Pick(Enum.GetValues<DuplicatePolicy>()),
            ConcurrencyKey = random.Chance() ? null : $"key-{random.Next(5)}",
            RateLimitKey = random.Chance() ? null : $"rate-{random.Next(5)}",
            LongRunning = random.Chance() ? null : random.Chance(),
            Recurring = recurring.AsReadOnly(),
        };
    }

    private static void Apply(JobMetadata values, JobMetadataBuilder builder)
    {
        if (values.Queue is { } queue)
        {
            builder.Queue(queue);
        }

        if (values.Priority is { } priority)
        {
            builder.Priority(priority);
        }

        if (values.MaxAttempts is { } maxAttempts)
        {
            builder.Retry(maxAttempts);
        }

        if (values.Timeout is { } timeout)
        {
            builder.Timeout(timeout);
        }

        if (values.DuplicatePolicy is { } policy)
        {
            builder.Unique(policy);
        }

        if (values.ConcurrencyKey is { } key)
        {
            builder.Concurrency(key);
        }

        if (values.RateLimitKey is { } rateLimitKey)
        {
            builder.RateLimit(rateLimitKey);
        }

        if (values.LongRunning is { } longRunning)
        {
            builder.LongRunning(longRunning);
        }

        foreach (var (name, definition) in values.Recurring)
        {
            builder.Recurring(name, definition.Schedule);
        }
    }
}
