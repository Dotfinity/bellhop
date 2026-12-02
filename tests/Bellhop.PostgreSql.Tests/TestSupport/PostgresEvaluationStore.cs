using System.Globalization;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The PostgreSQL store, on a database of its own, under the rule-evaluation checks. Time passes by moving every stored
/// time of the schema back. An evaluation reads only the rows of transactions below the snapshot's xmin, which every
/// session on the server holds back, the other tests' included, so before each evaluation the checks wait until that
/// horizon has passed every write made so far.
/// </summary>
internal sealed class PostgresEvaluationStore : EvaluationStore
{
    private readonly PostgreSqlJobStore _store;
    private readonly List<PostgreSqlJobStore> _namespaces = [];

    private PostgresEvaluationStore(TestDatabase db, PostgreSqlJobStore store)
    {
        Db = db;
        _store = store;
    }

    public override IJobStore Store => _store;

    /// <summary>The store's database, for what a test writes or reads by SQL.</summary>
    public TestDatabase Db { get; }

    /// <param name="loggerFactory">Gives the store its logger, for what it logs as it evaluates; none when null.</param>
    public static async Task<PostgresEvaluationStore> CreateAsync(PostgresServer server, ILoggerFactory? loggerFactory = null)
    {
        var db = await server.CreateDatabaseAsync();
        var store = db.CreateStore(loggerFactory: loggerFactory);
        await store.MigrateAsync(Ct);
        return new PostgresEvaluationStore(db, store);
    }

    public override Task<IJobStore> NamespaceAsync(string namespaceName)
    {
        var store = Db.CreateStore(namespaceName: namespaceName);
        _namespaces.Add(store);
        return Task.FromResult<IJobStore>(store);
    }

    // A second more than asked, as now() can step back a little between two statements.
    public override Task PassTimeAsync(TimeSpan time) =>
        Db.ExecuteAsync(
            $$"""
            DO $$
            DECLARE t record;
            BEGIN
                FOR t IN
                    SELECT table_name, string_agg(format('%I = %I - interval %L', column_name, column_name, '{{((time + TimeSpan.FromSeconds(1)).Ticks / TimeSpan.TicksPerMicrosecond).ToString(CultureInfo.InvariantCulture)}} microseconds'), ', ') AS moves
                    FROM information_schema.columns
                    WHERE table_schema = 'bellhop' AND data_type = 'timestamp with time zone'
                    GROUP BY table_name
                LOOP
                    EXECUTE format('UPDATE bellhop.%I SET %s', t.table_name, t.moves);
                END LOOP;
            END
            $$
            """);

    public override Task RemoveOccurrencesAsync(string recurringName) =>
        Db.ExecuteAsync($"DELETE FROM bellhop.recurring_occurrences WHERE name = '{recurringName}'");

    /// <summary>
    /// Takes a transaction id after every write so far committed, and waits until no transaction at or below it runs: an
    /// evaluation's horizon is then past every row those writes inserted.
    /// </summary>
    public override async Task SettleAsync()
    {
        var after = await Db.ScalarAsync<long>("SELECT txid_current()");
        await Polling.UntilAsync(
            async () => await Db.ScalarAsync<long>("SELECT txid_snapshot_xmin(txid_current_snapshot())") > after,
            $"every transaction up to {after} on the server has ended");
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var store in _namespaces)
        {
            await store.DisposeAsync();
        }

        await _store.DisposeAsync();
        await Db.DisposeAsync();
    }
}
