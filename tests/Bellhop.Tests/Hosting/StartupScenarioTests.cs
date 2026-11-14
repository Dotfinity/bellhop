using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Hosting;

public sealed class StartupScenarioTests
{
    [Fact]
    [Trait("Req", "SCN-1")]
    [Trait("Req", "REQ-16")]
    [Trait("Req", "REQ-18")]
    public async Task NoStoreInProduction_RunsOnMemory_WithExactlyOneWarning()
    {
        using var node = TestNode.Create(bellhop => bellhop.AddWorker().AddJob<PlainJob, PlainJobHandler>(), environment: "Production");

        await node.StartAsync();

        node.IsRunning.Should().BeTrue();
        node.WorkerIsRunning.Should().BeTrue();
        node.Node.Store.Should().BeOfType<InMemoryJobStore>();
        node.Logs.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle()
            .Which.EventId.Name.Should().Be("InMemoryStoreInUse");
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "SCN-2")]
    [Trait("Req", "REQ-9")]
    public async Task NegativePollIntervalInConfiguration_StopsTheStart_NamingTheOptionAndTheFix()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            storedVersion: 1,
            configuration: new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "-00:00:01" });

        var failure = await node.StartFailsAsync();

        failure.Should().BeOfType<OptionsValidationException>();
        failure.Message.Should().Be(
            "Bellhop:PollInterval is -00:00:01; it must be greater than zero. " +
            "Set a positive duration such as 00:00:01, or remove it for the 1-second default.");
        node.IsRunning.Should().BeFalse();
        node.WorkerIsRunning.Should().BeFalse("no worker, so no job is claimed");
        node.Store.Should().BeNull("the node made no store connection");
    }

    [Fact]
    [Trait("Req", "SCN-3")]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "REQ-18")]
    public async Task SchemaTwoVersionsBehind_WithAutoMigrateOff_StopsTheStart_AndNoWorkerStarts()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker().Configure(o => o.AutoMigrate = false),
            storedVersion: 1,
            expectedVersion: 3);

        var failure = await node.StartFailsAsync();

        failure.Message.Should().Contain(RecordingJobStore.Script);
        node.Node.State.Should().Be(NodeState.StartupFailed);
        node.WorkerIsRunning.Should().BeFalse();
        node.Logged("WorkerStarted").Should().BeEmpty();
        node.Logged("NodeRunning").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "SCN-5")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    public async Task RollingDeploy_NewNodeWithAutoMigrateOff_RunsOnThePreviousSchema_AndAppliesNoMigration()
    {
        using var schema = new SharedSchema(2, 3);
        var inner = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var store = new ObservedStore(inner) { SharedSchema = schema };
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.Configure(o => o.AutoMigrate = false));

        var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: TestContext.Current.CancellationToken)).JobId;
        await node.RunUntilAsync(() => inner.Job(id).State == JobState.Succeeded, "the job ran");

        node.Host.Node().State.Should().Be(NodeState.Running);
        node.Logged("NodeRunning").Should().ContainSingle().Which.Value("SchemaVersion").Should().Be(2, "the node runs on schema N");
        (store.MigrateCalls, schema.StoredVersion).Should().Be((0, 2), "no migration was applied");
        schema.Applied.Should().BeEmpty();
        node.Logged("SchemaMigrated").Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-9")]
    [InlineData("Bellhop:PollInterval", "30", "Bellhop:PollInterval is 30.00:00:00; it must be at most 1 day. A bare number is read as days: write 00:00:30 for 30 seconds.")]
    [InlineData("Bellhop:PollInterval", "00:00:00", "Bellhop:PollInterval is 00:00:00; it must be greater than zero. Set a positive duration*")]
    [InlineData("Bellhop:Worker:Concurrency", "0", "Bellhop:Worker:Concurrency is 0; it must be at least 1. Remove it for the node default.")]
    [InlineData("Bellhop:Worker:Queues:0", "line\nbreak", "Bellhop:Worker:Queues:0 is not a valid queue name. The text holds a control character at position 4.")]
    public async Task InvalidOption_FailsTheStart_WithAMessageNamingTheOptionAndTheFix(string key, string value, string message)
    {
        using var node = TestNode.Create(bellhop => bellhop.AddWorker(), configuration: new Dictionary<string, string?> { [key] = value });

        (await node.StartFailsAsync()).Should().BeOfType<OptionsValidationException>().Which.Message.Should().Match(message);

        node.Node.State.Should().Be(NodeState.NotStarted);
        node.WorkerIsRunning.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-9")]
    public async Task UnreadableAutoMigrate_FailsTheStart_NamingTheKey()
    {
        using var node = TestNode.Create(configuration: new Dictionary<string, string?> { ["Bellhop:AutoMigrate"] = "sometimes" });

        (await node.StartFailsAsync()).Message.Should().Contain("Bellhop:AutoMigrate");
        node.Node.State.Should().Be(NodeState.NotStarted);
    }

    [Theory]
    [Trait("Req", "REQ-9")]
    [InlineData("00:00:00.001")]
    [InlineData("1.00:00:00")]
    [InlineData("1")]
    public async Task ValidOptions_DoNotFailTheStart(string pollInterval)
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker(),
            configuration: new Dictionary<string, string?>
            {
                ["Bellhop:PollInterval"] = pollInterval,
                ["Bellhop:AutoMigrate"] = "false",
                ["Bellhop:Worker:Concurrency"] = "1",
            });

        await node.StartAsync();

        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Theory]
    [Trait("Req", "NFR-41")]
    [InlineData("options")]
    [InlineData("schema too old")]
    [InlineData("schema newer")]
    [InlineData("migration fails")]
    public async Task FailedStart_ShowsNoConnectionString(string failure)
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker().Configure(o => o.AutoMigrate = failure != "schema too old"),
            store: events => new RecordingJobStore(events, failure == "schema newer" ? 3 : 0, 2)
            {
                Description = SecretScan.CanaryConnectionString,
                MigrationFailure = failure == "migration fails" ? new IOException("permission denied") : null,
            },
            configuration: failure == "options" ? new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "-00:00:01" } : null);

        var exception = await node.StartFailsAsync();

        SecretScan.Find(exception.ToString()).Should().BeEmpty();
        node.Logs.Entries.Should().NotContain(e => SecretScan.Find(e.Message + e.Exception).Count > 0);
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    public void Scan_FindsACanary_InAnyCase_AndAPasswordOutsideItsConnectionString()
    {
        SecretScan.Find("connecting with " + SecretScan.CanaryConnectionString).Should().Contain(SecretScan.CanaryConnectionString);
        SecretScan.Find("password=" + SecretScan.CanaryPassword.ToUpperInvariant()).Should().Equal(SecretScan.CanaryPassword);
        SecretScan.Find("Bellhop node running.").Should().BeEmpty();
        SecretScan.Find(null).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    public void EveryTestHost_IsGivenTheCanaries_AndScansWhatItLogs()
    {
        var builder = HostingTesting.Builder();

        builder.Configuration["ConnectionStrings:Bellhop"].Should().Be(SecretScan.CanaryConnectionString);
        builder.Services.Should().Contain(d => d.ImplementationInstance is SecretScanningLoggerProvider);
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    public void EveryTestHost_ScansEntriesBelowInformation()
    {
        // Its own findings, not the suite's: these leaks are on purpose.
        var findings = new ConcurrentQueue<string>();
        using var host = HostingTesting.Builder(findings: findings).Build();
        var logger = host.Services.GetRequiredService<ILogger<StartupScenarioTests>>();

        logger.Log(LogLevel.Debug, new EventId(1, "Leak"), "connecting with " + SecretScan.CanaryConnectionString, null, (s, _) => s);
        logger.Log(LogLevel.Trace, new EventId(2, "Leak"), "Password=" + SecretScan.CanaryPassword, null, (s, _) => s);

        findings.Should().HaveCount(3, "the Debug entry holds both canaries and the Trace entry the password");
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    public void ScanningProvider_RecordsALeakedSecret_FromAMessageOrAnException()
    {
        // Its own findings, not the suite's: this leak is on purpose.
        var findings = new ConcurrentQueue<string>();
        using var factory = LoggerFactory.Create(logging => logging.AddProvider(new SecretScanningLoggerProvider(findings)));
        var logger = factory.CreateLogger<StartupScenarioTests>();

        var leaked = "connected with Server=x;Password=" + SecretScan.CanaryPassword.ToUpperInvariant();
        logger.Log(LogLevel.Information, new EventId(1, "Leak"), leaked, null, (s, _) => s);
        logger.Log(LogLevel.Error, new EventId(2, "Leak"), "failed", new InvalidOperationException("Password=" + SecretScan.CanaryPassword), (s, _) => s);

        findings.Should().HaveCount(2);
        findings.Should().AllSatisfy(f => f.Should().Contain(typeof(StartupScenarioTests).FullName!));
    }
}
