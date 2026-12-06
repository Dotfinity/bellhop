using Bellhop.Hosting;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// A role that owns the schema a DBA created for it, with no <c>CREATE</c> on the database, migrates it: PostgreSQL checks
/// that privilege for <c>CREATE SCHEMA IF NOT EXISTS</c> even when the schema exists, so the first migration skips the
/// statement then.
/// </summary>
public sealed class LeastPrivilegeMigrationTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Expected => EmbeddedMigrations.ExpectedVersion;

    [Theory]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    [InlineData("bellhop")]
    [InlineData("user")]
    public async Task RoleOwningAPreCreatedSchema_WithoutCreateOnTheDatabase_NodeWithAutoMigrateStarts_AndMigratesIt(string schema)
    {
        await using var reference = await server.CreateDatabaseAsync();
        await using var referenceRole = await MigratedByItsOwnerAsync(reference, schema);
        await using var db = await server.CreateDatabaseAsync();
        await using var role = await PreCreatedSchemaOwnerAsync(db, schema);

        using (var host = Host(role, schema))
        {
            await host.StartAsync(Ct);

            host.Node().State.Should().Be(NodeState.Running);
            await host.StopAsync(Ct);
        }

        await using var reader = db.CreateStore(schema);
        (await reader.GetSchemaAsync(Ct)).StoredVersion.Should().Be(Expected);
        SchemaSnapshot.Diff(await db.SnapshotAsync(schema), await reference.SnapshotAsync(schema))
            .Should().BeEmpty("the role's migration creates what any other does");
        (await db.ObjectsOutsideAsync(schema)).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "REQ-23")]
    [InlineData("bellhop")]
    [InlineData("user")]
    public async Task RoleOwningAPreCreatedSchema_WithoutCreateOnTheDatabase_AppliesTheScriptFromVersionZero_AndAgain(string schema)
    {
        await using var reference = await server.CreateDatabaseAsync();
        await using var referenceRole = await MigratedByItsOwnerAsync(reference, schema);
        await using var db = await server.CreateDatabaseAsync();
        await using var role = await PreCreatedSchemaOwnerAsync(db, schema);
        var script = BellhopSchema.GetScript(BellhopSchema.Postgres, 0, schema);

        await role.ExecuteAsync(script);
        await role.ExecuteAsync(script);

        await using var reader = db.CreateStore(schema);
        (await reader.GetSchemaAsync(Ct)).StoredVersion.Should().Be(Expected);
        SchemaSnapshot.Diff(await db.SnapshotAsync(schema), await reference.SnapshotAsync(schema)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    public async Task RoleWithCreateOnTheDatabase_OnAnEmptyDatabase_CreatesTheSchema_OwnedByItself()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var role = await AppRole.CreateAsync(db, mayCreateSchemas: true);

        using (var host = Host(role, "bellhop"))
        {
            await host.StartAsync(Ct);
            await host.StopAsync(Ct);
        }

        (await db.ScalarAsync<string>("SELECT nspowner::regrole::text FROM pg_namespace WHERE nspname = 'bellhop'"))
            .Should().Be(role.Name);
        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(Expected);
    }

    [Fact]
    [Trait("Req", "TECH-46")]
    public async Task RoleWithoutCreateOnTheDatabase_OnAnEmptyDatabase_FailsTheStart_AndCreatesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var role = await AppRole.CreateAsync(db);

        using (var host = Host(role, "bellhop"))
        {
            var failure = await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<Exception>();

            Chain(failure.Which).OfType<PostgresException>().Should().ContainSingle()
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        }

        (await db.ScalarAsync<bool>("SELECT to_regnamespace('bellhop') IS NULL")).Should().BeTrue();
    }

    /// <summary>
    /// The schema as a DBA creates it for the application's role, which owns it and has nothing on the database but
    /// <c>CONNECT</c>; the plain statement the first migration used to run fails for it.
    /// </summary>
    private static async Task<AppRole> PreCreatedSchemaOwnerAsync(TestDatabase db, string schema)
    {
        var role = await AppRole.CreateAsync(db);
        await role.ThenAsync(async () =>
        {
            await db.ExecuteAsync($"CREATE SCHEMA \"{schema}\" AUTHORIZATION {role.Name}");

            (await db.ScalarAsync<bool>($"SELECT has_database_privilege('{role.Name}', current_database(), 'CREATE')"))
                .Should().BeFalse();
            (await FluentActions.Awaiting(() => role.ExecuteAsync($"CREATE SCHEMA IF NOT EXISTS \"{schema}\""))
                    .Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "the database's CREATE is checked before IF NOT EXISTS");
        });
        return role;
    }

    /// <summary>
    /// The schema as a role with <c>CREATE</c> on the database migrates an empty one, for comparing with: the snapshot
    /// records whether the objects belong to the session's user, and neither database's do.
    /// </summary>
    private static async Task<AppRole> MigratedByItsOwnerAsync(TestDatabase db, string schema)
    {
        var role = await AppRole.CreateAsync(db, mayCreateSchemas: true);
        await role.ThenAsync(async () =>
        {
            await using var store = new PostgreSqlJobStore(
                role.ConnectionString, new PostgreSqlStoreOptions { Schema = schema }, NullLoggerFactory.Instance, StoreNamespace.Default);
            await store.MigrateAsync(Ct);
        });
        return role;
    }

    private static IHost Host(AppRole role, string schema)
    {
        var builder = HostingTesting.Builder();
        builder.Services.AddBellhop(bellhop => bellhop.UsePostgres(role.ConnectionString, o => o.Schema = schema).AddClient());
        return builder.Build();
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
