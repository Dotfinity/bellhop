using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A now() the test sets, seen by the sessions of the stores it creates: a function of the public schema, searched
/// before pg_catalog for those sessions only, answers it. Every other session keeps the server's clock.
/// </summary>
/// <remarks>
/// A time the store takes from now() is then compared exactly. Two reads of the server's clock in separate statements
/// cannot bound it: the Docker VM's clock can step back a few milliseconds between them.
/// </remarks>
internal sealed class FrozenNow
{
    private readonly TestDatabase _db;

    private FrozenNow(TestDatabase db, DateTimeOffset at)
    {
        _db = db;
        At = at;
    }

    /// <summary>The now() the stores' sessions see.</summary>
    public DateTimeOffset At { get; private set; }

    /// <summary>Installs the function in <paramref name="db"/>, answering the server's now() at the time of the call.</summary>
    public static async Task<FrozenNow> InstallAsync(TestDatabase db)
    {
        var at = await db.NowAsync();
        await db.ExecuteAsync(
            $"""
            CREATE TABLE public.frozen_now (at timestamptz NOT NULL);
            INSERT INTO public.frozen_now VALUES ({Literal(at)});
            CREATE FUNCTION public.now() RETURNS timestamptz LANGUAGE sql STABLE AS 'SELECT at FROM public.frozen_now';
            """);
        return new FrozenNow(db, at);
    }

    /// <summary>The database's connection string for sessions that see <see cref="At"/> as now(), such as an application's.</summary>
    public string ConnectionString => new NpgsqlConnectionStringBuilder(_db.ConnectionString) { SearchPath = "public, pg_catalog" }.ConnectionString;

    /// <summary>A store whose sessions see <see cref="At"/> as now().</summary>
    public PostgreSqlJobStore CreateStore() => new(ConnectionString, new PostgreSqlStoreOptions(), NullLoggerFactory.Instance);

    /// <summary>Moves the now() every store's session sees to <paramref name="at"/>, cut to microseconds as the server keeps it.</summary>
    public async Task SetAsync(DateTimeOffset at)
    {
        await _db.ExecuteAsync($"UPDATE public.frozen_now SET at = {Literal(at)}");
        At = new DateTimeOffset(at.UtcTicks - (at.UtcTicks % 10), TimeSpan.Zero);
    }

    private static string Literal(DateTimeOffset at) => string.Create(CultureInfo.InvariantCulture, $"'{at.UtcDateTime:yyyy-MM-dd HH:mm:ss.ffffff}+00'");
}
