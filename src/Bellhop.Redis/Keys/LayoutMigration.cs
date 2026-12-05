namespace Bellhop.Redis.Keys;

/// <summary>One key-layout migration: what brings a store from the version before it to <see cref="Version"/>.</summary>
/// <param name="Version">The layout version the migration brings the store to.</param>
/// <param name="Description">What it changes, for the startup log.</param>
internal sealed record LayoutMigration(int Version, string Description);
