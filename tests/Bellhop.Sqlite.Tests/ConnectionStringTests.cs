using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests;

/// <summary>
/// The connection string an application gives <c>UseSqlite</c>: a database file, never one private to each connection,
/// and never echoed, as it may carry a password.
/// </summary>
public sealed class ConnectionStringTests
{
    private const string Password = "canary-5f1c0e7d";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "TECH-42")]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=:MEMORY:")]
    [InlineData("Data Source=jobs;Mode=Memory")]
    [InlineData("Data Source=jobs;Mode=Memory;Cache=Shared")]
    [InlineData("Data Source=file::memory:?cache=shared")]
    [InlineData("Data Source=file:jobs?mode=memory&cache=shared")]
    [InlineData("Data Source=")]
    [InlineData("Data Source=   ")]
    [InlineData("Cache=Shared")]
    public async Task InMemoryOrTemporaryDatabase_StoreCreation_ThrowsArgumentException_WithoutEchoingTheConnectionString(string connectionString)
    {
        await using var db = SqliteTestDatabase.Create();
        var withPassword = $"{connectionString};Password={Password}";

        var refusal = FluentActions.Invoking(() => db.CreateStore(connectionString: withPassword))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(connectionString)).Which;

        refusal.Message.Should().Contain("needs a database file").And.NotContain(Password);
        var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource.Trim();
        if (dataSource.Length > 0)
        {
            refusal.Message.Should().NotContain(dataSource, "the message names no part of the connection string");
        }
    }

    [Theory]
    [Trait("Req", "TECH-42")]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankConnectionString_ThrowsWhenRegistering(string connectionString)
    {
        var services = new ServiceCollection();

        FluentActions.Invoking(() => services.AddBellhop(b => b.UseSqlite(connectionString)))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(connectionString));
    }

    [Fact]
    [Trait("Req", "TECH-42")]
    public async Task FileConnectionString_RegisteringAndCreatingTheStore_DoNotOpenTheFile()
    {
        await using var db = SqliteTestDatabase.Create();

        var store = db.CreateStore();

        store.Should().NotBeNull();
        File.Exists(db.FilePath).Should().BeFalse("the store opens the file on its first call");
    }

    [Fact]
    [Trait("Req", "TECH-42")]
    public async Task FileThatDoesNotExistYet_Migrating_CreatesIt()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();

        await store.MigrateAsync(Ct);

        File.Exists(db.FilePath).Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "TECH-42")]
    public async Task DisposedStore_ReleasesTheFile_SoItCanBeDeleted()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = new SqliteJobStore(
            db.ConnectionString, new SqliteStoreOptions(), new FakeTimeProvider(), NullLoggerFactory.Instance);
        await store.MigrateAsync(Ct);
        await store.GetSchemaAsync(Ct);
        await store.ForNamespace("other").GetSchemaAsync(Ct);

        await store.DisposeAsync();

        FluentActions.Invoking(() => File.Delete(db.FilePath)).Should().NotThrow("no pooled connection holds the file any longer");
    }

    [Fact]
    [Trait("Req", "TECH-42")]
    public async Task InvalidNamespace_StoreCreation_ThrowsArgumentException()
    {
        await using var db = SqliteTestDatabase.Create();

        FluentActions.Invoking(() => new SqliteJobStore(
                db.ConnectionString, new SqliteStoreOptions(), new FakeTimeProvider(), NullLoggerFactory.Instance, "Not A Namespace"))
            .Should().Throw<ArgumentException>().WithParameterName("namespaceName");
    }
}
