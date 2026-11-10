namespace Bellhop;

/// <summary>
/// A store's schema versions, as <see cref="IJobStore.GetSchemaAsync"/> reports them: the version stored and the
/// version this release of the store expects. A node accepts the expected version or the one before it.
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
    /// <exception cref="ArgumentOutOfRangeException">A version is out of range.</exception>
    public StoreSchema(int storedVersion, int expectedVersion, string? migrationScript = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(storedVersion);
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedVersion, 1);
        StoredVersion = storedVersion;
        ExpectedVersion = expectedVersion;
        MigrationScript = migrationScript;
    }

    /// <summary>The stored schema version; 0 for a store with no Bellhop schema.</summary>
    public int StoredVersion { get; }

    /// <summary>The schema version this release of the store expects.</summary>
    public int ExpectedVersion { get; }

    /// <summary>Where an operator gets the script that migrates the store by hand; null when there is none.</summary>
    public string? MigrationScript { get; }
}

/// <summary>An embedded schema migration that <see cref="IJobStore.MigrateAsync"/> applied.</summary>
/// <param name="Version">The schema version the migration brings the store to.</param>
/// <param name="Description">What it changes, for the startup log.</param>
public sealed record SchemaMigration(int Version, string Description);
