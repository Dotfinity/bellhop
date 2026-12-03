namespace Bellhop.Sqlite;

/// <summary>
/// The schema migrations shipped inside this assembly, in version order. The last one's version is the version this
/// release of the store expects.
/// </summary>
/// <remarks>
/// Within a major version a migration after the first only adds objects or widens existing ones, so nodes of the
/// release before keep working on the schema it leaves; removals wait for the next major version. Applied migrations
/// are never edited: a change is a new migration.
/// </remarks>
internal static class EmbeddedMigrations
{
    public static IReadOnlyList<Migration> All { get; } =
    [
        new(1, "creates the tables for jobs, their transitions, logs and index entries, batches, queues, throttles, nodes, recurring jobs and notifications", Load("0001-create-schema.sql")),
        new(2, "adds the table of dashboard API keys", Load("0002-api-keys.sql")),
        new(3, "adds the table of node metrics samples", Load("0003-node-samples.sql")),
        new(4, "adds the table of dashboard launches", Load("0004-launches.sql")),
        new(5, "adds the index of the transitions into a finished state, by state and time, that retention walks", Load("0005-query-indexes.sql")),
    ];

    public static int ExpectedVersion => All[^1].Version;

    /// <summary>The migrations after <paramref name="fromVersion"/>, in order.</summary>
    public static IEnumerable<Migration> After(int fromVersion) => All.Where(m => m.Version > fromVersion);

    private static string Load(string fileName)
    {
        var name = $"Bellhop.Sqlite.Migrations.{fileName}";
        using var stream = typeof(EmbeddedMigrations).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded migration {name} is missing from {typeof(EmbeddedMigrations).Assembly.FullName}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
}
