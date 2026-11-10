namespace Bellhop.Storage;

/// <summary>An embedded schema migration that <see cref="IJobStore.MigrateAsync"/> applied.</summary>
/// <param name="Version">The schema version the migration brings the store to.</param>
/// <param name="Description">What it changes, for the startup log.</param>
public sealed record SchemaMigration(int Version, string Description);
