using System.Diagnostics;
using System.Globalization;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// A database file seeded by <see cref="InventorySeed"/>, for the plans of the cleanup and dashboard statements: seeded with
/// the first half, when every case of <see cref="InventoryCases"/> is measured, then with both, so a test can compare a
/// statement's work at the two sizes. The class that uses it reads it only.
/// </summary>
public sealed class InventoryDatabase : IAsyncLifetime
{
    private SqliteTestDatabase? _db;
    private Dictionary<string, MeasuredStatement>? _atHalf;
    private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);

    /// <summary>The store's clock in every case, which the seed's times are placed around.</summary>
    public DateTimeOffset Anchor { get; } = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    /// <summary>How long seeding each half took, and measuring the first.</summary>
    public string Timings { get; private set; } = "";

    /// <summary>The seeded database, holding every job.</summary>
    internal SqliteTestDatabase Db => _db ?? throw new InvalidOperationException("The database is not seeded yet.");

    /// <summary>Each case of <see cref="InventoryCases"/> measured with half the jobs stored, by name.</summary>
    internal IReadOnlyDictionary<string, MeasuredStatement> AtHalf => _atHalf ?? throw new InvalidOperationException("The database is not seeded yet.");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var watch = Stopwatch.StartNew();
        _db = SqliteTestDatabase.Create();
        await _db.CreateStore().MigrateAsync(Ct);

        await InventorySeed.SeedAsync(_db, Anchor, half: 0);
        var firstHalf = watch.Elapsed;
        _atHalf = new Dictionary<string, MeasuredStatement>(StringComparer.Ordinal);
        foreach (var inventoryCase in InventoryCases.Cleanup.Concat(InventoryCases.Dashboard))
        {
            _atHalf.Add(inventoryCase.Name, await inventoryCase.MeasureAsync(_db, Anchor));
        }

        var measured = watch.Elapsed;
        await InventorySeed.SeedAsync(_db, Anchor, half: 1);
        Timings = string.Create(
            CultureInfo.InvariantCulture,
            $"first half seeded in {firstHalf.TotalSeconds:F1} s, measured in {(measured - firstHalf).TotalSeconds:F1} s, second half seeded in {(watch.Elapsed - measured).TotalSeconds:F1} s");
    }

    /// <summary>The count <paramref name="sql"/> reads, once for each text: the tests only read the database.</summary>
    public async Task<long> CountAsync(string sql)
    {
        if (!_counts.TryGetValue(sql, out var count))
        {
            count = long.Parse((await Db.ReadAsync(sql))[0], CultureInfo.InvariantCulture);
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
