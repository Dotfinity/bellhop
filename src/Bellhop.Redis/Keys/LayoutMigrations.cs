namespace Bellhop.Redis.Keys;

/// <summary>
/// The key-layout versions this release knows, in order; the last one is the version it expects. The layout version
/// is the Redis store's schema version, kept in the <c>layout</c> field of the store hash.
/// </summary>
/// <remarks>
/// A migration runs the migrate-layout script from the version before it, which records its version while the caller
/// holds the migration lock. Keys are created when they are first written, so version 1 records the version only. A
/// later version that must rewrite keys does so in short, bounded steps before it records its version.
/// docs/redis-key-layout.md gives, under "Migrating by hand", the command for each version.
/// </remarks>
internal static class LayoutMigrations
{
    public static IReadOnlyList<LayoutMigration> All { get; } =
    [
        new(1, "records key-layout version 1, whose keys are created as they are first written"),
    ];

    public static int ExpectedVersion => All[^1].Version;

    /// <summary>The migrations after <paramref name="fromVersion"/>, in order.</summary>
    public static IEnumerable<LayoutMigration> After(int fromVersion) => All.Where(m => m.Version > fromVersion);
}
