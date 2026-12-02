namespace Bellhop.Redis;

/// <summary>The store's scripts, read once from the resources embedded in this assembly.</summary>
internal static class RedisScripts
{
    /// <summary>Records the next layout version while the caller holds the migration lock.</summary>
    public static RedisScript MigrateLayout { get; } = Load("migrate-layout");

    /// <summary>Deletes the migration lock when the caller still holds it.</summary>
    public static RedisScript ReleaseMigrationLock { get; } = Load("release-migration-lock");

    /// <summary>Creates the jobs of one create call, checking their unique keys.</summary>
    public static RedisScript CreateJobs { get; } = Load("create-jobs");

    /// <summary>
    /// Claims the next job a claim may take, or one given job. It spans the shared tag: the processing controls, the
    /// queues' running counts, the throttles, the concurrency counters and the rate-limit starts are store-wide.
    /// </summary>
    public static RedisScript ClaimJob { get; } = Load("claim-job", spansSharedTag: true);

    /// <summary>
    /// Ends processing runs: success, failure, cancellation, hand-back and recovery. It spans the shared tag: a run that
    /// ends frees its slot in the store-wide running counts and concurrency counters.
    /// </summary>
    public static RedisScript EndRuns { get; } = Load("end-runs", spansSharedTag: true);

    /// <summary>Renews a processing job's lease.</summary>
    public static RedisScript RenewLease { get; } = Load("renew-lease");

    /// <summary>Records an attempt's detachment.</summary>
    public static RedisScript RecordDetachment { get; } = Load("record-detachment");

    /// <summary>Every script, for the checks that read them all.</summary>
    public static IReadOnlyList<RedisScript> All { get; } = [MigrateLayout, ReleaseMigrationLock, CreateJobs, ClaimJob, EndRuns, RenewLease, RecordDetachment];

    private static RedisScript Load(string name, bool spansSharedTag = false)
    {
        var resource = $"Bellhop.Redis.Scripts.{name}.lua";
        using var stream = typeof(RedisScripts).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The embedded script {resource} is missing from {typeof(RedisScripts).Assembly.FullName}.");
        using var reader = new StreamReader(stream);
        return new RedisScript(name, reader.ReadToEnd(), spansSharedTag);
    }
}
