using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Hosting;

public sealed class OptionsBindingTests
{
    [Fact]
    [Trait("Req", "TECH-10")]
    public void ValueUnderTheBellhopSection_IsBound()
    {
        using var host = HostingTesting.Build(configuration: new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "00:00:05" });

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PollInterval.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [Trait("Req", "TECH-10")]
    [InlineData("PollInterval")]
    [InlineData("Other:PollInterval")]
    [InlineData("Bellhop:Worker:PollInterval")]
    [InlineData("BellhopOptions:PollInterval")]
    public void SameKeyOutsideTheSection_IsNotBound(string key)
    {
        using var host = HostingTesting.Build(configuration: new Dictionary<string, string?> { [key] = "00:00:05" });

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PollInterval.Should().Be(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [Trait("Req", "TECH-10")]
    [InlineData("Bellhop:PollInterval", "-00:00:01", "Bellhop:PollInterval is -00:00:01; it must be greater than zero.*")]
    [InlineData("Bellhop:PollInterval", "00:00:00", "Bellhop:PollInterval is 00:00:00; it must be greater than zero.*")]
    [InlineData("Bellhop:Worker:Concurrency", "0", "Bellhop:Worker:Concurrency is 0; it must be at least 1.*")]
    [InlineData("Bellhop:Worker:LongRunningLimit", "-2", "Bellhop:Worker:LongRunningLimit is -2; it must be at least 1.*")]
    [InlineData("Bellhop:Worker:Queues:0", " ", "Bellhop:Worker:Queues:0 is \" \"; a queue name must not be blank*")]
    public async Task InvalidOption_FailsTheHostsStart_NotItsBuild(string key, string value, string message)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { [key] = value });

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage(message);

        host.Node().Store.Should().BeNull("validation fails before the node does anything");
        host.WorkerIsRunning().Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "TECH-10")]
    public async Task InvalidOptionSetInCode_FailsTheStartToo()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.Configure(o => o.PollInterval = TimeSpan.FromSeconds(-1)));

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage("Bellhop:PollInterval is -00:00:01*");
    }

    [Fact]
    [Trait("Req", "TECH-10")]
    public async Task DuplicateQueue_IsReportedWithTheFix()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(w => w.Queues = ["a", "b", "a"]));

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<OptionsValidationException>()
            .WithMessage("Bellhop:Worker:Queues lists \"a\" more than once; list each queue once, in the order to drain them.");
    }

    [Fact]
    [Trait("Req", "TECH-10")]
    public async Task UnreadableValue_FailsTheHostsStart_NotItsBuild()
    {
        using var host = HostingTesting.Build(configuration: new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "soon" });

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*Bellhop:PollInterval*");
        host.Node().Store.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-10")]
    public void Options_AreRegisteredWithValidateOnStart()
    {
        using var host = HostingTesting.Build(
            bellhop => bellhop.AddWorker(),
            new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "-00:00:01", ["Bellhop:Worker:Concurrency"] = "0" });

        var failure = FluentActions.Invoking(() => host.Services.GetRequiredService<IStartupValidator>().Validate())
            .Should().Throw<AggregateException>().Which;
        failure.InnerExceptions.OfType<OptionsValidationException>().Select(e => e.OptionsType)
            .Should().BeEquivalentTo([typeof(BellhopOptions), typeof(BellhopWorkerOptions)]);
    }

    [Fact]
    [Trait("Req", "REQ-17")]
    public void EveryOption_TakesTheCodeValue_ElseTheConfigurationValue_ElseTheDefault()
    {
        RandomCases.ForAll(300, random =>
        {
            var configuration = new Dictionary<string, string?>();
            var expected = new Dictionary<PropertyInfo, object?>();
            var globalInBuilder = new List<Action<BellhopOptions>>();
            var workerInBuilder = new List<Action<BellhopWorkerOptions>>();
            var servicesBefore = new List<Action<IServiceCollection>>();
            var servicesAfter = new List<Action<IServiceCollection>>();

            foreach (var (property, section, defaults) in BoundOptions())
            {
                var inConfiguration = random.Chance() ? RandomValue(property, random, expected) : null;
                var inCode = random.Chance() ? RandomValue(property, random, expected) : null;
                if (inConfiguration is not null)
                {
                    foreach (var (key, text) in ConfigurationEntries($"{section}:{property.Name}", inConfiguration))
                    {
                        configuration[key] = text;
                    }
                }

                if (inCode is not null)
                {
                    var isGlobal = property.DeclaringType == typeof(BellhopOptions);
                    switch (random.Next(3))
                    {
                        case 0 when isGlobal:
                            globalInBuilder.Add(o => property.SetValue(o, inCode));
                            break;
                        case 0:
                            workerInBuilder.Add(o => property.SetValue(o, inCode));
                            break;
                        case var way:
                            (way == 1 ? servicesBefore : servicesAfter).Add(isGlobal
                                ? services => services.Configure<BellhopOptions>(o => property.SetValue(o, inCode))
                                : services => services.Configure<BellhopWorkerOptions>(o => property.SetValue(o, inCode)));
                            break;
                    }
                }

                expected[property] = inCode ?? inConfiguration ?? property.GetValue(defaults);
            }

            var builder = HostingTesting.Builder();
            var codeFirst = random.Chance();
            if (!codeFirst)
            {
                builder.Configuration.AddInMemoryCollection(configuration);
            }

            servicesBefore.ForEach(configure => configure(builder.Services));
            builder.Services.AddBellhop(bellhop =>
            {
                globalInBuilder.ForEach(configure => bellhop.Configure(configure));
                bellhop.AddWorker(o => workerInBuilder.ForEach(configure => configure(o)));
            });
            servicesAfter.ForEach(configure => configure(builder.Services));

            if (codeFirst)
            {
                builder.Configuration.AddInMemoryCollection(configuration);
            }

            using var host = builder.Build();
            var effectiveGlobal = host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;
            var effectiveWorker = host.Services.GetRequiredService<IOptions<BellhopWorkerOptions>>().Value;
            foreach (var (property, value) in expected)
            {
                var effective = property.GetValue(property.DeclaringType == typeof(BellhopOptions) ? effectiveGlobal : effectiveWorker);
                effective.Should().BeEquivalentTo(value, o => o.WithStrictOrdering(), $"{property.DeclaringType!.Name}.{property.Name} (code added {(codeFirst ? "first" : "last")})");
            }
        });
    }

    [Theory]
    [Trait("Req", "REQ-17")]
    [InlineData(true)]
    [InlineData(false)]
    public void PollIntervalInCodeAndConfiguration_UsesTheCodeValue_WhicheverWasAddedFirst(bool codeFirst)
    {
        var builder = HostingTesting.Builder();
        var configuration = new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "00:00:09" };
        if (!codeFirst)
        {
            builder.Configuration.AddInMemoryCollection(configuration);
        }

        builder.Services.AddBellhop(bellhop => bellhop.Configure(o => o.PollInterval = TimeSpan.FromSeconds(3)));
        if (codeFirst)
        {
            builder.Configuration.AddInMemoryCollection(configuration);
        }

        using var host = builder.Build();

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PollInterval.Should().Be(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [Trait("Req", "REQ-17")]
    [InlineData(true)]
    [InlineData(false)]
    public void PollIntervalSetWithServicesConfigure_UsesTheCodeValue_BeforeOrAfterAddBellhop(bool beforeAddBellhop)
    {
        var builder = HostingTesting.Builder(new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "00:00:09" });
        if (beforeAddBellhop)
        {
            builder.Services.Configure<BellhopOptions>(o => o.PollInterval = TimeSpan.FromSeconds(3));
        }

        builder.Services.AddBellhop();
        if (!beforeAddBellhop)
        {
            builder.Services.Configure<BellhopOptions>(o => o.PollInterval = TimeSpan.FromSeconds(3));
        }

        using var host = builder.Build();

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PollInterval.Should().Be(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [Trait("Req", "REQ-17")]
    [InlineData(true)]
    [InlineData(false)]
    public void ConcurrencySetWithServicesConfigure_UsesTheCodeValue_BeforeOrAfterAddWorker(bool beforeAddWorker)
    {
        var builder = HostingTesting.Builder(new Dictionary<string, string?> { ["Bellhop:Worker:Concurrency"] = "9" });
        if (beforeAddWorker)
        {
            builder.Services.Configure<BellhopWorkerOptions>(o => o.Concurrency = 3);
        }

        builder.Services.AddBellhop(bellhop => bellhop.AddWorker());
        if (!beforeAddWorker)
        {
            builder.Services.Configure<BellhopWorkerOptions>(o => o.Concurrency = 3);
        }

        using var host = builder.Build();

        host.Services.GetRequiredService<IOptions<BellhopWorkerOptions>>().Value.Concurrency.Should().Be(3);
    }

    [Fact]
    [Trait("Req", "REQ-17")]
    public void ConfigurationChangedAfterTheHostWasBuilt_StillLosesToTheCodeValue()
    {
        var builder = HostingTesting.Builder(new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "00:00:09" });
        builder.Services.AddBellhop(bellhop => bellhop.Configure(o => o.PollInterval = TimeSpan.FromSeconds(3)));
        using var host = builder.Build();
        var monitor = host.Services.GetRequiredService<IOptionsMonitor<BellhopOptions>>();
        monitor.CurrentValue.PollInterval.Should().Be(TimeSpan.FromSeconds(3));

        var configuration = host.Services.GetRequiredService<IConfiguration>();
        configuration["Bellhop:PollInterval"] = "00:00:07";
        ((IConfigurationRoot)configuration).Reload();

        monitor.CurrentValue.PollInterval.Should().Be(TimeSpan.FromSeconds(3));
        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PollInterval.Should().Be(TimeSpan.FromSeconds(3));
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<BellhopOptions>>().Value.PollInterval.Should().Be(TimeSpan.FromSeconds(3));
    }

    /// <summary>Every option the core binds, with its section and an instance holding its default.</summary>
    private static IEnumerable<(PropertyInfo Property, string Section, object Defaults)> BoundOptions()
    {
        foreach (var property in typeof(BellhopOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            yield return (property, BellhopOptions.SectionName, new BellhopOptions());
        }

        foreach (var property in typeof(BellhopWorkerOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            yield return (property, BellhopWorkerOptions.SectionName, new BellhopWorkerOptions());
        }
    }

    private static object RandomValue(PropertyInfo property, Random random, Dictionary<PropertyInfo, object?> expected) => property.PropertyType switch
    {
        // The worker fails to start unless the weights name exactly the queues it drains, which are decided before them.
        _ when property.Name == nameof(BellhopWorkerOptions.QueueWeights) => WeightsFor(expected, random),
        // The soft limit must not exceed the hard one, so each keeps to its own side of the other's default.
        _ when property.Name == nameof(BellhopOptions.PayloadSoftLimit) => (long)random.Next(1, (64 * 1024) + 1),
        _ when property.Name == nameof(BellhopOptions.PayloadHardLimit) => (long)random.Next(64 * 1024, (4 * 1024 * 1024) + 1),
        _ when property.Name.StartsWith("Retention", StringComparison.Ordinal) || property.Name == nameof(BellhopOptions.NodeSampleRetention) =>
            TimeSpan.FromMinutes(random.Next(1, 100_000)),
        var type when type == typeof(long) => (long)random.Next(1, int.MaxValue),
        var type when type == typeof(LogLevel) => random.Pick(Enum.GetValues<LogLevel>()),
        var type when type == typeof(TimeSpan) => TimeSpan.FromSeconds(random.Next(1, 3600)),
        var type when type == typeof(int?) => (int?)random.Next(1, 500),
        var type when type == typeof(int) => random.Next(1, 20),
        var type when type == typeof(IReadOnlyList<TimeSpan>) => Enumerable.Range(0, random.Next(1, 6)).Select(_ => TimeSpan.FromSeconds(random.Next(0, 7200))).ToList(),
        var type when type == typeof(bool) => random.Chance(),
        // A value both the namespace rule and the header-name rule accept.
        var type when type == typeof(string) => $"ns_{random.Next(1000)}",
        var type when type == typeof(IReadOnlyList<string>) => Enumerable.Range(0, random.Next(1, 4)).Select(i => $"q{i}-{random.Next(1000)}").ToList(),
        var type => throw new InvalidOperationException($"No value generator for {type}; add one for the new option."),
    };

    private static Dictionary<string, int> WeightsFor(Dictionary<PropertyInfo, object?> expected, Random random)
    {
        var queues = (IReadOnlyList<string>)expected.Single(e => e.Key.Name == nameof(BellhopWorkerOptions.Queues)).Value!;
        return (queues.Count == 0 ? [BellhopWorkerOptions.DefaultQueue] : queues)
            .ToDictionary(queue => queue, _ => random.Next(1, 10), StringComparer.Ordinal);
    }

    private static IEnumerable<(string Key, string Text)> ConfigurationEntries(string key, object value) => value switch
    {
        IReadOnlyDictionary<string, int> weights => weights.Select(w => ($"{key}:{w.Key}", w.Value.ToString(CultureInfo.InvariantCulture))),
        TimeSpan duration => [(key, duration.ToString("c", CultureInfo.InvariantCulture))],
        int number => [(key, number.ToString(CultureInfo.InvariantCulture))],
        long number => [(key, number.ToString(CultureInfo.InvariantCulture))],
        bool flag => [(key, flag ? "true" : "false")],
        string text => [(key, text)],
        LogLevel level => [(key, level.ToString())],
        IReadOnlyList<string> list => list.Select((item, i) => ($"{key}:{i}", item)),
        IReadOnlyList<TimeSpan> list => list.Select((item, i) => ($"{key}:{i}", item.ToString("c", CultureInfo.InvariantCulture))),
        _ => throw new InvalidOperationException($"No configuration form for {value.GetType()}."),
    };
}
