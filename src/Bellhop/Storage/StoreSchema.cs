namespace Bellhop.Storage;

/// <summary>
/// A store's schema versions, as <see cref="IJobStore.GetSchemaAsync"/> reports them: the version stored, the version
/// this release of the store expects, and the oldest one it runs on. A node accepts a stored version from
/// <see cref="MinimumVersion"/> to <see cref="ExpectedVersion"/>.
/// </summary>
public sealed record StoreSchema
{
    /// <summary>Creates the report.</summary>
    /// <param name="storedVersion">The stored schema version; 0 for a store with no Bellhop schema.</param>
    /// <param name="expectedVersion">The schema version this release of the store expects, at least 1.</param>
    /// <param name="migrationScript">
    /// Where an operator gets the script that migrates the store by hand from <paramref name="storedVersion"/>, such
    /// as the <c>BellhopSchema.GetScript</c> call of a SQL store; null when the store has none. Never a secret.
    /// </param>
    /// <param name="minimumVersion">
    /// The oldest stored version this release of the store runs on, from 1 to <paramref name="expectedVersion"/>; null
    /// for the version before the expected one (1 when 1 is expected), so a rolling deploy can run the release before
    /// beside this one. A store whose statements need the expected version's schema gives the expected version.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">A version is out of range.</exception>
    public StoreSchema(int storedVersion, int expectedVersion, string? migrationScript = null, int? minimumVersion = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(storedVersion);
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedVersion, 1);
        var minimum = minimumVersion ?? Math.Max(expectedVersion - 1, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(minimum, 1, nameof(minimumVersion));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minimum, expectedVersion, nameof(minimumVersion));
        StoredVersion = storedVersion;
        ExpectedVersion = expectedVersion;
        MigrationScript = migrationScript;
        MinimumVersion = minimum;
    }

    /// <summary>The stored schema version; 0 for a store with no Bellhop schema.</summary>
    public int StoredVersion { get; }

    /// <summary>The schema version this release of the store expects.</summary>
    public int ExpectedVersion { get; }

    /// <summary>Where an operator gets the script that migrates the store by hand; null when there is none.</summary>
    public string? MigrationScript { get; }

    /// <summary>
    /// The oldest stored schema version this release of the store runs on without migrating; by default the version
    /// before <see cref="ExpectedVersion"/>.
    /// </summary>
    public int MinimumVersion { get; }
}
