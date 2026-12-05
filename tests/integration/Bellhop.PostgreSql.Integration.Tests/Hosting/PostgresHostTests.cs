using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.PostgreSql.Tests.Hosting;

/// <summary>Applications that select the PostgreSQL store with <c>UsePostgres</c>, as they would in Program.cs.</summary>
public sealed class PostgresHostTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-48")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    public async Task HostWithUsePostgresAWorkerAndOneJob_AndNoDbContext_MigratesAnEmptyDatabase_RunsAndRunsAJobToSucceeded()
    {
        await using var db = await server.CreateDatabaseAsync();
        var clock = new FakeTimeProvider(await db.NowAsync());
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddBellhop(bellhop => bellhop
            .UsePostgres(db.ConnectionString)
            .AddWorker()
            .AddJob<PlainJob, PlainJobHandler>());
        using var host = builder.Build();

        await host.StartAsync(Ct);
        var id = (await host.Services.GetRequiredService<IJobClient>().EnqueueAsync(new PlainJob("ada@example.com", 1), ct: Ct)).JobId;
        await using var reader = db.CreateStore();
        await Polling.UntilAsync(
            async () =>
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                return (await reader.GetJobAsync(id, Ct))?.State == JobState.Succeeded;
            },
            "the job has succeeded");

        host.Node().State.Should().Be(NodeState.Running);
        logs.Entries.Where(e => e.EventId.Name == "NodeRunning").Should().ContainSingle()
            .Which.Message.Should().Contain($"Store: PostgreSqlJobStore, namespace default, schema version {EmbeddedMigrations.ExpectedVersion} (expected {EmbeddedMigrations.ExpectedVersion})");
        (await reader.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion, "the node migrated the empty database");
        builder.Services.Should().NotContain(
            d => IsDbContext(d.ServiceType) || (d.ImplementationType != null && IsDbContext(d.ImplementationType)),
            "the store needs no DbContext");
        AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name)
            .Should().NotContain(n => n != null && n.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal), "Entity Framework Core is never loaded");
        await host.StopAsync(Ct);
    }

    [Theory]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-37")]
    [InlineData("Bad-Name")]
    [InlineData("pg_jobs")]
    [InlineData("")]
    public async Task InvalidSchemaName_FailsTheStart_WithAMessageThatNamesTheOption_AndTouchesNoDatabase(string schema)
    {
        await using var db = await server.CreateDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UsePostgres(db.ConnectionString, o => o.Schema = schema).AddClient());
        using var host = builder.Build();

        var failure = await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<Exception>();

        SecretScan.Scan(failure.Which);
        var validation = Chain(failure.Which).OfType<OptionsValidationException>().Should().ContainSingle().Subject;
        validation.Message.Should().StartWith($"PostgreSqlStoreOptions.Schema is \"{schema}\"; it must be 1 to 63 lowercase letters")
            .And.Contain("Set it in UsePostgres");
        (await db.ObjectsOutsideAsync("bellhop")).Should().BeEmpty();
        (await db.SnapshotAsync()).Should().BeEmpty("nothing is created with a schema name that is not valid");
    }

    [Theory]
    [Trait("Req", "TECH-37")]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankConnectionString_ThrowsWhenRegistering(string connectionString)
    {
        var services = new ServiceCollection();

        FluentActions.Invoking(() => services.AddBellhop(b => b.UsePostgres(connectionString)))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(connectionString));
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    public void UsePostgres_WithAnUnreachableServer_RegistersAndBuildsWithoutConnecting()
    {
        var builder = HostingTesting.Builder();
        builder.Services.AddBellhop(b => b.UsePostgres("Host=nowhere.invalid;Database=jobs;Username=u;Password=" + SecretScan.CanaryPassword).AddClient());

        FluentActions.Invoking(() => builder.Build().Dispose()).Should().NotThrow("the store connects when the host starts, not before");
    }

    [Fact]
    [Trait("Req", "REQ-105")]
    [Trait("Req", "REQ-513")]
    public void UsePostgres_KeepsThe1MbDefaultPayloadHardLimit()
    {
        using var host = HostingTesting.Build(b => b.UsePostgres("Host=nowhere.invalid;Database=jobs;Username=u;Password=" + SecretScan.CanaryPassword).AddClient());

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PayloadHardLimit.Should().Be(1024 * 1024, "only the Redis store lowers it");
    }

    private static bool IsDbContext(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.FullName == "Microsoft.EntityFrameworkCore.DbContext")
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
