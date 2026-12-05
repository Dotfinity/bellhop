using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.SqlServer.Schema;
using Bellhop.SqlServer.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.SqlServer.Tests;

/// <summary>
/// Applications that select the SQL Server store with <c>UseSqlServer</c>, as they would in Program.cs: a host on an
/// empty database migrates it and runs, options that are not valid fail the start before anything is created, and no
/// start, failed or not, logs or throws the connection string or its password.
/// </summary>
public sealed class SqlServerHostTests(SqlServerServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-48")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "NFR-41")]
    public async Task HostWithUseSqlServerAWorkerAndOneJob_AndNoDbContext_MigratesAnEmptyDatabase_RunsAndRunsAJobToSucceeded()
    {
        await using var db = await server.CreateDatabaseAsync();
        var clock = new FakeTimeProvider(await db.NowAsync());
        var logs = new CapturingLoggerProvider();
        var builder = Builder(logs);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddBellhop(bellhop => bellhop
            .UseSqlServer(db.ConnectionString)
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
        var summary = logs.Entries.Where(e => e.EventId.Name == "NodeRunning").Should().ContainSingle().Subject.Message;
        summary.Should().Contain($"Store: SqlServerJobStore, namespace default, schema version {EmbeddedMigrations.ExpectedVersion} (expected {EmbeddedMigrations.ExpectedVersion})");
        SecretScan.Find(summary).Should().BeEmpty("the startup summary never shows the connection string");
        (await reader.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion, "the node migrated the empty database");
        builder.Services.Should().NotContain(
            d => IsDbContext(d.ServiceType) || (d.ImplementationType != null && IsDbContext(d.ImplementationType)),
            "the store needs no DbContext");
        AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name)
            .Should().NotContain(n => n != null && n.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal), "Entity Framework Core is never loaded");
        Leaks(logs).Should().BeEmpty();
        await host.StopAsync(Ct);
    }

    [Fact]
    [Trait("Req", "TECH-36")]
    [Trait("Req", "TECH-48")]
    [Trait("Req", "TECH-40")]
    public void TheStoreAssembly_ReferencesSqlClient_AndNeitherEntityFrameworkCoreNorDapper()
    {
        var references = typeof(SqlServerStoreOptions).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        references.Should().Contain("Microsoft.Data.SqlClient", "the store is plain ADO.NET over SqlClient");
        references.Should().NotContain(n => n.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) || n.StartsWith("Dapper", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-40")]
    [InlineData("Bad-Name")]
    [InlineData("sys")]
    [InlineData("db_owner")]
    [InlineData("")]
    [InlineData(null)]
    public async Task InvalidSchemaName_FailsTheStart_WithAMessageThatNamesTheOption_AndTouchesNoDatabase(string? schema)
    {
        await using var db = await server.CreateDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        var builder = Builder(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UseSqlServer(db.ConnectionString, o => o.Schema = schema!).AddClient());
        using var host = builder.Build();

        var failure = await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<Exception>();

        SecretScan.Scan(failure.Which);
        var validation = Chain(failure.Which).OfType<OptionsValidationException>().Should().ContainSingle().Subject;
        validation.Message.Should().StartWith($"SqlServerStoreOptions.Schema is {(schema is null ? "null" : $"\"{schema}\"")}; it must be 1 to 128 lowercase letters")
            .And.Contain("Set it in UseSqlServer");
        (await db.ObjectsOutsideAsync("bellhop")).Should().BeEmpty();
        (await db.SnapshotAsync()).Should().BeEmpty("nothing is created with a schema name that is not valid");
        Leaks(logs).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-40")]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankConnectionString_ThrowsWhenRegistering(string connectionString)
    {
        var services = new ServiceCollection();

        FluentActions.Invoking(() => services.AddBellhop(b => b.UseSqlServer(connectionString)))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(connectionString));
    }

    [Fact]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "NFR-41")]
    public async Task UnreadableConnectionString_FailsTheStartBeforeAnythingIsCreated_WithoutShowingTheString()
    {
        await using var db = await server.CreateDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        var builder = Builder(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UseSqlServer(db.ConnectionString + ";Bogus Keyword=1").AddWorker());
        using var host = builder.Build();

        var failure = await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<Exception>();

        Chain(failure.Which).OfType<ArgumentException>().Should().NotBeEmpty("SqlClient cannot read the string");
        SecretScan.Find(failure.Which.ToString()).Should().BeEmpty("the failure never quotes the connection string");
        Leaks(logs).Should().BeEmpty();
        (await db.SnapshotAsync()).Should().BeEmpty("the store never connected");
    }

    /// <summary>
    /// A password holding an unquoted <c>;</c> splits the string, and SqlClient reads what follows as a keyword, or as a
    /// value of the keyword before it, which its own message quotes: the store's error says neither.
    /// </summary>
    [Theory]
    [InlineData("Password=Xy7;Qz9wFragment=Wv1", "Qz9wFragment")]
    [InlineData("Password=Xy7;Pooling=Qz9wFragment", "Qz9wFragment")]
    [InlineData("Password=Xy7;Qz9wFragment", "Qz9wFragment")]
    [InlineData("Password=Xy7;Connect Timeout=99999999999999999999", "99999999999999999999")]
    [Trait("Req", "NFR-41")]
    public void AConnectionStringSqlClientCannotRead_IsRefused_WithoutQuotingAnyPartOfIt(string tail, string fragment)
    {
        var connectionString = $"Server=db.invalid;Database=jobs;User ID=u;{tail}";

        var refused = FluentActions.Invoking(() => new SqlServerJobStore(connectionString, new SqlServerStoreOptions(), NullLoggerFactory.Instance))
            .Should().Throw<ArgumentException>().Which;

        refused.ParamName.Should().Be("connectionString");
        refused.ToString().Should().NotContainEquivalentOf(fragment, "a part of the string can be a part of its password");
        refused.ToString().Should().NotContainEquivalentOf("Xy7");
    }

    [Fact]
    [Trait("Req", "TECH-40")]
    public void UseSqlServer_WithAnUnreachableServer_RegistersAndBuildsWithoutConnecting()
    {
        var builder = HostingTesting.Builder();
        builder.Services.AddBellhop(b => b.UseSqlServer("Server=nowhere.invalid;Database=jobs;User ID=u;Password=" + SecretScan.CanaryPassword).AddClient());

        FluentActions.Invoking(() => builder.Build().Dispose()).Should().NotThrow("the store connects when the host starts, not before");
    }

    [Theory]
    [Trait("Req", "NFR-41")]
    [Trait("Req", "REQ-25")]
    [InlineData("login refused")]
    [InlineData("server unreachable")]
    public async Task StoreThatCannotBeReachedAtStart_IsRetried_AndNeitherTheLogsNorTheFailureShowTheConnectionString(string fault)
    {
        await using var db = await server.CreateDatabaseAsync();
        var connectionString = fault == "login refused"
            ? new SqlConnectionStringBuilder(db.ConnectionString) { UserID = "bellhop_nobody", Password = SecretScan.CanaryPassword }.ConnectionString
            : new SqlConnectionStringBuilder(db.ConnectionString) { DataSource = "127.0.0.1,1", ConnectTimeout = 2 }.ConnectionString;
        var logs = new CapturingLoggerProvider();
        var builder = Builder(logs);
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(await db.NowAsync()));
        builder.Services.AddBellhop(bellhop => bellhop.UseSqlServer(connectionString).AddWorker().AddJob<PlainJob, PlainJobHandler>());
        using var host = builder.Build();

        await host.StartAsync(Ct);
        await Polling.UntilAsync(
            () => Task.FromResult(logs.Entries.Any(e => e.EventId.Name == "StoreUnreachableAtStartup")),
            "the node logged that the store cannot be reached");

        host.Node().State.Should().Be(NodeState.Starting, "an unreachable store is retried, not a failed start");
        logs.Entries.Single(e => e.EventId.Name == "StoreUnreachableAtStartup").Exception.Should().BeAssignableTo<SqlException>();
        Leaks(logs).Should().BeEmpty("neither a message nor an exception logged shows the connection string or its password");
        await host.StopAsync(Ct);
        Leaks(logs).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    [Trait("Req", "REQ-23")]
    public async Task FailedStart_NeitherTheLogsNorTheFailureShowTheConnectionString()
    {
        await using var db = await server.CreateDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        var builder = Builder(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UseSqlServer(db.ConnectionString).AddWorker().Configure(o => o.AutoMigrate = false));
        using var host = builder.Build();

        var failure = await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

        failure.Which.Message.Should().StartWith("The store has no Bellhop schema");
        SecretScan.Find(failure.Which.ToString()).Should().BeEmpty();
        logs.Entries.Should().Contain(e => e.EventId.Name == "NodeStartFailed");
        Leaks(logs).Should().BeEmpty();
    }

    /// <summary>A host builder whose every log entry, at every level, is captured as well as scanned.</summary>
    private static HostApplicationBuilder Builder(CapturingLoggerProvider logs)
    {
        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(logs);
        builder.Logging.AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
        return builder;
    }

    /// <summary>The captured entries whose message or exception holds a canary secret.</summary>
    private static IEnumerable<LogEntry> Leaks(CapturingLoggerProvider logs) =>
        logs.Entries.Where(e => SecretScan.Find(e.Message).Count > 0 || SecretScan.Find(e.Exception?.ToString()).Count > 0);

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
