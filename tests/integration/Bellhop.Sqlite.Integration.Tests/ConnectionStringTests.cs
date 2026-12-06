using System.Globalization;
using Bellhop.Sqlite.Storage;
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
    private const string _password = "canary-5f1c0e7d";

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
        var withPassword = $"{connectionString};Password={_password}";

        var refusal = FluentActions.Invoking(() => db.CreateStore(connectionString: withPassword))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(connectionString)).Which;

        refusal.Message.Should().Contain("needs a database file").And.NotContain(_password);
        var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource.Trim();
        if (dataSource.Length > 0)
        {
            refusal.Message.Should().NotContain(dataSource, "the message names no part of the connection string");
        }
    }

    // {0} is the database file's path.
    [Theory]
    [Trait("Req", "TECH-42")]
    [InlineData("Data Source={0};Mode=ReadOnly")]
    [InlineData("Data Source=file:{0}?mode=ro")]
    [InlineData("Data Source=file:{0}?cache=shared&mode=ro")]
    public async Task ReadOnlyFile_StoreCreation_ThrowsArgumentException_NamingNeitherThePathNorThePassword(string format)
    {
        await using var db = SqliteTestDatabase.Create();
        var path = db.FilePath.Replace('\\', '/');
        var readOnly = string.Format(CultureInfo.InvariantCulture, format, path) + $";Password={_password}";

        var refusal = FluentActions.Invoking(() => db.CreateStore(connectionString: readOnly))
            .Should().Throw<ArgumentException>().WithParameterName("connectionString").Which;

        refusal.Message.Should().Contain("read-only").And.NotContain(_password).And.NotContain(path)
            .And.NotContain(Path.GetFileName(db.Directory), "the message names no part of the connection string");
    }

    [Theory]
    [Trait("Req", "TECH-42")]
    [InlineData("Data Source={0};Mode=ReadWrite")]
    [InlineData("Data Source={0};Mode=ReadWriteCreate")]
    [InlineData("Data Source=file:{0}?mode=rwc")]
    public async Task WritableModes_StoreCreation_IsAccepted_AndMigrates(string format)
    {
        await using var db = SqliteTestDatabase.Create();
        await db.ExecuteAsync("PRAGMA user_version = 0");
        var store = db.CreateStore(connectionString: string.Format(CultureInfo.InvariantCulture, format, db.FilePath.Replace('\\', '/')));

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(1, 2, 3, 4, 5);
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
