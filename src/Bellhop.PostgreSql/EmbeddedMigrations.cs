namespace Bellhop.PostgreSql;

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
        new(1, "creates the schema with its tables for jobs, transitions, the index, queues, nodes and recurring jobs", Load("0001-create-schema.sql")),
        new(2, "adds jobs' cancellation requests, and the claims' lease tokens and detached handlers to the transitions", Load("0002-cancellation.sql")),
        new(3, "adds jobs' unique keys with their unique index, and recurring occurrences, outcomes and missed-instant records", Load("0003-unique-keys-and-occurrences.sql")),
        new(4, "adds recurring jobs' validity windows", Load("0004-validity-windows.sql")),
        new(5, "adds the notification lease, the published notification rules and notification deliveries", Load("0005-notifications.sql")),
        new(6, "adds jobs' continuation conditions and the index of awaiting continuations by parent", Load("0006-continuations.sql")),
        new(7, "adds jobs' concurrency keys, rate-limit keys and LongRunning flags, the throttle settings and the rate limits' recorded starts", Load("0007-throttles.sql")),
        new(8, "adds jobs' stored results and their sizes", Load("0008-job-results.sql")),
        new(9, "adds batches, jobs' batch ids, and the indexes of batch members and awaiting batch continuations", Load("0009-batches.sql")),
        new(10, "adds the index of the secondary index's entries by job id", Load("0010-job-index-by-job.sql")),
        new(11, "adds notification deliveries' due times and last errors, and the indexes of the due and of the latest deliveries by state", Load("0011-notification-sending.sql")),
        new(12, "adds jobs' tags and correlation ids, and the tags, correlation ids and parameters of waiting occurrences' jobs", Load("0012-tags-and-correlation.sql")),
        new(13, "adds the namespace of jobs, batches, index entries, recurring jobs and nodes, holds unique keys per namespace, and adds the claim index by namespace", Load("0013-namespaces.sql")),
        new(14, "adds notification deliveries' cooldowns, cap marks and digests, the rule cooldowns, and the indexes of subject cooldowns and capped deliveries", Load("0014-notification-cooldowns.sql")),
        new(15, "adds jobs' latest progress and captured log sizes and truncation marks, and the captured log lines", Load("0015-captured-logs-and-progress.sql")),
        new(16, "adds the transaction ids of transitions, jobs and missed-instant records, failed attempts' attempt numbers, nodes' clean stops, the rule versions, event marks and failure-rate counts, and the indexes of the events rules watch", Load("0016-alert-events.sql")),
        new(17, "adds the dashboard API keys of each namespace", Load("0017-api-keys.sql")),
        new(18, "adds the metrics samples of each namespace's nodes", Load("0018-node-samples.sql")),
        new(19, "adds the dashboard launches of each namespace", Load("0019-launches.sql")),
        new(20, "adds the index of the transitions into a finished state, by state and time, that retention walks", Load("0020-query-indexes.sql")),
    ];

    public static int ExpectedVersion => All[^1].Version;

    /// <summary>The migrations after <paramref name="fromVersion"/>, in order.</summary>
    public static IEnumerable<Migration> After(int fromVersion) => All.Where(m => m.Version > fromVersion);

    private static string Load(string fileName)
    {
        var name = $"Bellhop.PostgreSql.Migrations.{fileName}";
        using var stream = typeof(EmbeddedMigrations).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded migration {name} is missing from {typeof(EmbeddedMigrations).Assembly.FullName}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
}
