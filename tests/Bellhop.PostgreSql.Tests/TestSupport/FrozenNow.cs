using System.Globalization;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A now() the test sets, seen by the sessions of the stores it creates: a function of the public schema, searched
/// before pg_catalog for those sessions only, answers it. Every other session keeps the server's clock.
/// </summary>
/// <remarks>
/// A time the store takes from now() is then compared exactly. Two reads of the server's clock in separate statements
/// cannot bound it: the Docker VM's clock can step back a few milliseconds between them. This file needs only Npgsql and
/// a connection string, as <see cref="PostgresConformanceStore"/>'s, which the acceptance run compiles with it.
/// </remarks>
internal sealed partial class FrozenNow
{
    private readonly string _databaseConnectionString;

    private FrozenNow(string databaseConnectionString, DateTimeOffset at)
    {
        _databaseConnectionString = databaseConnectionString;
        At = at;
    }

    /// <summary>The now() the stores' sessions see.</summary>
    public DateTimeOffset At { get; private set; }

    /// <summary>The database's connection string for sessions that see <see cref="At"/> as now(), such as an application's.</summary>
    public string ConnectionString => new NpgsqlConnectionStringBuilder(_databaseConnectionString) { SearchPath = "public, pg_catalog" }.ConnectionString;

    /// <summary>Installs the function in the database, answering the server's now() at the time of the call.</summary>
    /// <param name="connectionString">The database's connection string.</param>
    /// <param name="ct">Cancels the installation.</param>
    public static async Task<FrozenNow> InstallAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = await OpenAsync(connectionString, ct);
        DateTimeOffset at;
        await using (var now = new NpgsqlCommand("SELECT now()", connection))
        await using (var reader = await now.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            at = await reader.GetFieldValueAsync<DateTimeOffset>(0, ct);
        }

        await using var install = new NpgsqlCommand(
            $"""
            CREATE TABLE public.frozen_now (at timestamptz NOT NULL);
            INSERT INTO public.frozen_now VALUES ({Literal(at)});
            CREATE FUNCTION public.now() RETURNS timestamptz LANGUAGE sql STABLE AS 'SELECT at FROM public.frozen_now';
            """,
            connection);
        await install.ExecuteNonQueryAsync(ct);
        return new FrozenNow(connectionString, at);
    }

    /// <summary>Moves the now() every store's session sees to <paramref name="at"/>, cut to microseconds as the server keeps it.</summary>
    public async Task SetAsync(DateTimeOffset at)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync(_databaseConnectionString, ct);
        await using var command = new NpgsqlCommand($"UPDATE public.frozen_now SET at = {Literal(at)}", connection);
        await command.ExecuteNonQueryAsync(ct);
        At = new DateTimeOffset(at.UtcTicks - (at.UtcTicks % 10), TimeSpan.Zero);
    }

    // Unpooled: the database is dropped at the end of the test, and a pooled session would outlive it.
    private static async Task<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken ct)
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    private static string Literal(DateTimeOffset at) => string.Create(CultureInfo.InvariantCulture, $"'{at.UtcDateTime:yyyy-MM-dd HH:mm:ss.ffffff}+00'");
}
