using System.Text.RegularExpressions;
using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Storage.Conformance;
using Npgsql;

namespace AcceptanceConformance.Postgres;

/// <summary>
/// A database of its own for one test, on the server whose connection string the acceptance test sets in
/// <see cref="ServerVariable"/>, dropped when the test's store is disposed.
/// </summary>
/// <remarks>
/// With <see cref="TemplateVariable"/> set, each database is a copy of that template database, whose schema an earlier
/// release created, and the store runs on it unmigrated; otherwise it is empty and the store migrates it.
/// </remarks>
internal sealed partial class ConformanceDatabase : IAsyncDisposable
{
    public const string ServerVariable = "BELLHOP_CONFORMANCE_POSTGRES";

    public const string TemplateVariable = "BELLHOP_CONFORMANCE_TEMPLATE";

    private static readonly Lazy<string> _server = new(() =>
        Environment.GetEnvironmentVariable(ServerVariable) is { Length: > 0 } server
            ? server
            : throw new InvalidOperationException($"Set {ServerVariable} to the connection string of a user that may create databases."));

    // PostgreSQL takes no parameter for a name, so the template's is checked before it reaches the statement.
    private static readonly Lazy<string?> _template = new(() =>
        Environment.GetEnvironmentVariable(TemplateVariable) is not { Length: > 0 } template
            ? null
            : DatabaseName().IsMatch(template)
                ? template
                : throw new InvalidOperationException($"{TemplateVariable} must name a database with a lower-case identifier."));

    private readonly string _name;

    private ConformanceDatabase(string name) => _name = name;

    /// <summary>The PostgreSQL store on a new database: migrated, or a copy of the template's schema.</summary>
    public static async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct)
    {
        var name = $"conformance_{Guid.NewGuid():N}";
        await ExecuteAsync($"CREATE DATABASE {name} TEMPLATE {_template.Value ?? "template0"}", ct);
        var connectionString = new NpgsqlConnectionStringBuilder(_server.Value) { Database = name }.ConnectionString;
        return await PostgresConformanceStore.CreateAsync(connectionString, new ConformanceDatabase(name), null, migrate: _template.Value is null, ct);
    }

    public async ValueTask DisposeAsync() => await ExecuteAsync($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)", CancellationToken.None);

    private static async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(_server.Value);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex DatabaseName();
}
