using System.Reflection;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Logging;

/// <summary>
/// Capture is an ordinary logging provider: AddBellhop registers it once beside the application's providers, which keep
/// receiving every line, its alias takes filter rules like any provider's, and Bellhop offers no console of its own.
/// </summary>
public sealed class CaptureProviderTests
{
    private const string _alias = "BellhopJobLogs";

    private static readonly EnqueueOptions _noTimeout = new() { Timeout = TimeSpan.FromDays(30) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> FilterRuleSources => new("configuration", "a filter rule");

    [Fact]
    [Trait("Req", "TECH-100")]
    [Trait("Req", "TECH-16")]
    public void Capture_IsALoggingProviderThatAddBellhopRegistersOnce_UnderItsAlias_ReadingScopes_AndNoPublicTypeOffersAConsole()
    {
        using var host = HostingTesting.Build(b => b.AddClient());

        var providers = host.Services.GetServices<ILoggerProvider>().ToList();
        providers.OfType<JobLogCaptureProvider>().Should().ContainSingle("AddBellhop registers the capture with the logger factory's providers");
        providers.Should().HaveCountGreaterThan(1, "the capture sits beside the application's own providers");
        typeof(JobLogCaptureProvider).Should().Implement<ISupportExternalScope>("it files lines by the job scope the factory keeps");
        typeof(JobLogCaptureProvider).GetCustomAttribute<ProviderAliasAttribute>()!.Alias.Should().Be(_alias);
        typeof(JobContext).GetProperty(nameof(JobContext.Logger))!.PropertyType.Should().Be<ILogger>();

        var exported = typeof(BellhopOptions).Assembly.GetExportedTypes();
        exported.Should().NotContain(t => t.Name.Contains("Console", StringComparison.OrdinalIgnoreCase) || typeof(TextWriter).IsAssignableFrom(t));
        var members = exported.SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)).ToList();
        members.Should().NotBeEmpty();
        members.Should().NotContain(
            m => m.Name.Contains("Console", StringComparison.OrdinalIgnoreCase) || SignatureTypes(m).Any(t => typeof(TextWriter).IsAssignableFrom(t)),
            "a handler logs through ILogger alone; no public API hands out a console or a writer for logs");
    }

    [Fact]
    [Trait("Req", "TECH-100")]
    [Trait("Req", "REQ-165")]
    public async Task AnotherLoggingProviderBesideTheCapture_ReceivesEveryLineTheHandlerWrites_AndTheJobsLogStoresThemToo()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        LogLevel[] levels = [LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical];
        var script = new LogScript().On("beside", (ctx, injected, _) =>
        {
            foreach (var level in levels)
            {
                LogLines.Line(ctx.Logger, level, "beside", 1000 + (int)level, "context");
                LogLines.Line(injected, level, "beside", 1100 + (int)level, "injected");
            }

            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddLogJobs(script));

        var id = (await node.Client.EnqueueAsync(new LogJob("beside"), _noTimeout, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var written = levels.SelectMany(l => new[] { $"beside line {1000 + (int)l} via context", $"beside line {1100 + (int)l} via injected" }).ToList();
        node.Logs.Entries.Where(e => e.EventId.Name == "TestLine").Select(e => e.Message)
            .Should().Equal(written, "the provider beside the capture receives every line");
        (await store.GetJobLogAsync(id, Ct))!.Lines.Select(l => l.Message).Should().Equal(written, "the capture stores them too");
    }

    [Theory]
    [Trait("Req", "TECH-100")]
    [Trait("Req", "REQ-165")]
    [MemberData(nameof(FilterRuleSources))]
    public async Task AFilterRuleForTheCapturesAlias_KeepsLinesBelowItsLevelOutOfTheJobsLog_WhileTheOtherProviderStillReceivesThem(string source)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var script = new LogScript().On("filtered", (ctx, _, _) =>
        {
            LogLines.Line(ctx.Logger, LogLevel.Information, "filtered", 1001, "context");
            LogLines.Line(ctx.Logger, LogLevel.Warning, "filtered", 1002, "context");
            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b =>
        {
            b.AddLogJobs(script);
            if (source == "configuration")
            {
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { [$"Logging:{_alias}:LogLevel:Default"] = "Warning" })
                    .Build();
                b.Services.AddLogging(logging => logging.AddConfiguration(configuration.GetSection("Logging")));
            }
            else
            {
                b.Services.Configure<LoggerFilterOptions>(o => o.Rules.Add(new LoggerFilterRule(_alias, null, LogLevel.Warning, null)));
            }
        });

        var id = (await node.Client.EnqueueAsync(new LogJob("filtered"), _noTimeout, Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        (await store.GetJobLogAsync(id, Ct))!.Lines.Select(l => l.Message).Should().Equal("filtered line 1002 via context");
        node.Logs.Entries.Where(e => e.EventId.Name == "TestLine").Select(e => e.Message)
            .Should().Equal("filtered line 1001 via context", "filtered line 1002 via context");
    }

    private static IEnumerable<Type> SignatureTypes(MemberInfo member) => member switch
    {
        MethodInfo method => method.GetParameters().Select(p => p.ParameterType).Append(method.ReturnType),
        ConstructorInfo constructor => constructor.GetParameters().Select(p => p.ParameterType),
        PropertyInfo property => [property.PropertyType],
        FieldInfo field => [field.FieldType],
        EventInfo @event => [@event.EventHandlerType!],
        _ => [],
    };
}
