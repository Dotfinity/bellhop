using System.Diagnostics;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// A database of the suite's server seeded by <see cref="InventorySeed"/>, for the plans of the cleanup and dashboard
/// commands: seeded with the first half, when every case of <see cref="InventoryCases"/> is measured, then with both,
/// so a test can compare a command's work at the two sizes. The class that uses it reads it only.
/// </summary>
/// <remarks>
/// A million jobs, as the requirement asks: seeding both halves and measuring the first takes 62 to 68 s on a local
/// SQL Server 2025 container, and the class 84 to 93 s with it, about the 90 s the measurements allow a class, so no
/// smaller size is needed. The seed bulk-inserts with the large tables' indexes disabled and rebuilds them after each
/// half, which is what keeps it there.
/// </remarks>
public sealed class InventoryDatabase(SqlServerServer server) : IAsyncLifetime
{
    private TestDatabase? _db;
    private Dictionary<string, QueryPlan>? _atHalf;
    private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);

    /// <summary>The seeded database, holding every job.</summary>
    public TestDatabase Db => _db ?? throw new InvalidOperationException("The database is not seeded yet.");

    /// <summary>The database's clock when the seed began, which the seed's times are placed around.</summary>
    public DateTimeOffset Anchor { get; private set; }

    /// <summary>How long seeding both halves and measuring the first took.</summary>
    public TimeSpan SeedTime { get; private set; }

    /// <summary>Each case of <see cref="InventoryCases"/> measured with half the jobs stored, by name.</summary>
    internal IReadOnlyDictionary<string, QueryPlan> AtHalf => _atHalf ?? throw new InvalidOperationException("The database is not seeded yet.");

    public async ValueTask InitializeAsync()
    {
        var watch = Stopwatch.StartNew();
        _db = await server.CreateDatabaseAsync();
        var store = await _db.CreateMigratedStoreAsync();
        await store.DisposeAsync();
        // The seed writes a few gigabytes of log; with nothing to restore, each checkpoint lets it be reused.
        await _db.ExecuteAsync("ALTER DATABASE CURRENT SET RECOVERY SIMPLE");

        var now = await _db.NowAsync();
        Anchor = new DateTimeOffset(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        await InventorySeed.SeedAsync(_db, Anchor, half: 0);
        _atHalf = new Dictionary<string, QueryPlan>(StringComparer.Ordinal);
        foreach (var inventoryCase in InventoryCases.Cleanup.Concat(InventoryCases.Dashboard))
        {
            _atHalf.Add(inventoryCase.Name, await inventoryCase.MeasureAsync(_db, Anchor));
        }

        await InventorySeed.SeedAsync(_db, Anchor, half: 1);
        SeedTime = watch.Elapsed;
        TestContext.Current.SendDiagnosticMessage(
            "SQL Server inventory: {0} jobs, seeded and measured at half in {1:F1} s", InventorySeed.Jobs, SeedTime.TotalSeconds);
    }

    /// <summary>The count <paramref name="sql"/> reads, once for each text: the tests only read the database.</summary>
    public async Task<long> CountAsync(string sql)
    {
        if (!_counts.TryGetValue(sql, out var count))
        {
            count = await Db.ScalarAsync<long>(sql);
            _counts[sql] = count;
        }

        return count;
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }
}
