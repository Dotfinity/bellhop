using System.Collections.Immutable;

namespace Bellhop.Redis.Scripts;

/// <summary>The store's scripts, read once from the resources embedded in this assembly.</summary>
internal static class RedisScripts
{
    // The part that resolves continuations and batches, which every script that finishes or removes jobs begins with.
    private const string _resolve = "resolve";

    // The part that writes a new job from its record, which every script that creates jobs begins with.
    private const string _create = "create";

    // The part that cancels a job, which the scripts that cancel jobs begin with, after the parts it uses.
    private const string _cancel = "cancel";

    // The part that records a recurring job's last outcome and which of its occurrences hold later ones back.
    private const string _outcome = "outcome";

    // The part that decides a recurring job's occurrences, after every part it uses.
    private const string _occur = "occur";

    // The part that logs the events alert rules watch, and counts the ended attempts of failure rates.
    private const string _alert = "alert";

    // The part that checks the notification lease and writes deliveries as the cooldowns decide.
    private const string _notify = "notify";

    // The part that reads the generation marker, and replaces a missing or older one for a worker, which every script
    // that claims, renews a lease, ends a run or writes a recurring job begins with.
    private const string _generationPart = "generation";

    /// <summary>Records the next layout version while the caller holds the migration lock.</summary>
    public static RedisScript MigrateLayout { get; } = Load("migrate-layout");

    /// <summary>Deletes the migration lock when the caller still holds it.</summary>
    public static RedisScript ReleaseMigrationLock { get; } = Load("release-migration-lock");

    /// <summary>Records the layout version a reset erased, leaving a present one as it is.</summary>
    public static RedisScript RestoreLayout { get; } = Load("restore-layout");

    /// <summary>
    /// Creates the jobs of one create call, checking their unique keys. It spans store-wide keys: a store's first create
    /// records its namespace in the store-wide register of namespaces in the same step.
    /// </summary>
    public static RedisScript CreateJobs { get; } = Load("create-jobs", spansStoreWideKeys: true, _create);

    /// <summary>
    /// Claims the next job a claim may take, or one given job. It spans store-wide keys: the processing controls, the
    /// queues' running counts, the throttles, the concurrency counters and the rate-limit starts are store-wide.
    /// </summary>
    public static RedisScript ClaimJob { get; } = Load("claim-job", spansStoreWideKeys: true, _generationPart);

    /// <summary>
    /// Ends processing runs: success, failure, cancellation, hand-back and recovery, resolving the continuations and
    /// batches of the jobs they finish. It spans store-wide keys: a run that ends frees its slot in the store-wide
    /// running counts and concurrency counters, and logs its dead-letter or failed attempt in the store-wide alert logs.
    /// </summary>
    public static RedisScript EndRuns { get; } = Load("end-runs", spansStoreWideKeys: true, _generationPart, _resolve, _outcome, _alert);

    /// <summary>Renews a processing job's lease.</summary>
    public static RedisScript RenewLease { get; } = Load("renew-lease", spansStoreWideKeys: false, _generationPart);

    /// <summary>Records an attempt's detachment.</summary>
    public static RedisScript RecordDetachment { get; } = Load("record-detachment");

    /// <summary>Cancels a job, resolving its continuations and batch, or records the request of a processing one's cancellation.</summary>
    public static RedisScript CancelJob { get; } = Load("cancel-job", spansStoreWideKeys: false, _resolve, _outcome, _cancel);

    /// <summary>Requeues a finished job.</summary>
    public static RedisScript RequeueJob { get; } = Load("requeue-job", spansStoreWideKeys: false, _outcome);

    /// <summary>
    /// Removes jobs with every key of them, resolving their continuations and batches: a job deleted, the finished jobs
    /// whose retention has passed, or a finished batch with its members.
    /// </summary>
    public static RedisScript RemoveJobs { get; } = Load("remove-jobs", spansStoreWideKeys: false, _resolve);

    /// <summary>Moves due and returning Unroutable jobs into Enqueued.</summary>
    public static RedisScript EnqueueJobs { get; } = Load("enqueue-jobs");

    /// <summary>Marks Unroutable the enqueued jobs no live node has a handler for.</summary>
    public static RedisScript MarkUnroutable { get; } = Load("mark-unroutable");

    /// <summary>Sets or removes a processing control: the maintenance pause, a queue's pause or its limit.</summary>
    public static RedisScript SetProcessingControl { get; } = Load("set-processing-control");

    /// <summary>Sets, replaces or removes a throttle setting: a concurrency key's Max or a rate limit.</summary>
    public static RedisScript SetThrottle { get; } = Load("set-throttle");

    /// <summary>
    /// Records a node's heartbeat and lets the stale registrations go. It spans store-wide keys: a store's first heartbeat
    /// records its namespace in the store-wide register of namespaces in the same step.
    /// </summary>
    public static RedisScript RecordHeartbeat { get; } = Load("record-heartbeat", spansStoreWideKeys: true);

    /// <summary>Records that a node stopped cleanly.</summary>
    public static RedisScript RecordNodeStopped { get; } = Load("record-node-stopped");

    /// <summary>Appends lines to a held job's captured log, up to its limit.</summary>
    public static RedisScript AppendJobLog { get; } = Load("append-job-log");

    /// <summary>Replaces a held job's progress.</summary>
    public static RedisScript SetJobProgress { get; } = Load("set-job-progress");

    /// <summary>Adds or removes one secondary index entry.</summary>
    public static RedisScript SetIndexEntry { get; } = Load("set-index-entry");

    /// <summary>Adds a tag to a held job and files it under the tag.</summary>
    public static RedisScript AddJobTag { get; } = Load("add-job-tag");

    /// <summary>Counts the jobs in each state and the recent outcomes, in one step.</summary>
    public static RedisScript CountJobs { get; } = Load("count-jobs");

    /// <summary>
    /// Adds, replaces or removes a recurring job in a compare-and-set on its version, deciding the occurrences a trigger
    /// creates and skipping those a stop leaves waiting. It spans store-wide keys: recurring job names are unique across
    /// the store, in a store-wide register, a trigger needs the store-wide maintenance pause off, a miss and an
    /// occurrence's start are logged in the store-wide alert logs, and a store's first write records its namespace in the
    /// store-wide register of namespaces.
    /// </summary>
    public static RedisScript WriteRecurring { get; } = Load("write-recurring", spansStoreWideKeys: true, _generationPart, _resolve, _outcome, _cancel, _create, _alert, _occur);

    /// <summary>
    /// Creates and decides one occurrence, or starts or skips a recurring job's waiting occurrences. It spans store-wide
    /// keys: an occurrence's start is logged, with its lateness, in the store-wide alert logs.
    /// </summary>
    public static RedisScript DecideOccurrences { get; } = Load("decide-occurrences", spansStoreWideKeys: true, _generationPart, _resolve, _outcome, _cancel, _create, _alert, _occur);

    /// <summary>Reads the generation marker, and advances it, or ends the reconciliation of its value.</summary>
    public static RedisScript Generation { get; } = Load("generation", spansStoreWideKeys: false, _generationPart);

    /// <summary>
    /// Writes the reset record again for a node that remembers the reset it detected, or records the reset an operator saw
    /// as acknowledged.
    /// </summary>
    public static RedisScript ResetRecord { get; } = Load("reset-record");

    /// <summary>
    /// Re-creates the record of a run a reset erased, for the run's lease renewal or progress write, cancelling a job that
    /// took its unique key during the pause. It spans store-wide keys: the run counts again in the store-wide running
    /// counts and concurrency counters.
    /// </summary>
    public static RedisScript RecreateRun { get; } = Load("recreate-run", spansStoreWideKeys: true, _generationPart, _resolve, _outcome, _cancel);

    /// <summary>Removes expired miss records.</summary>
    public static RedisScript RemoveMisses { get; } = Load("remove-misses");

    /// <summary>Takes, renews or releases the store-wide notification lease.</summary>
    public static RedisScript NotificationLease { get; } = Load("notification-lease");

    /// <summary>Records the notification rules the lease holder publishes.</summary>
    public static RedisScript PublishNotificationRules { get; } = Load("publish-notification-rules", spansStoreWideKeys: false, _notify);

    /// <summary>
    /// Creates, decides or updates a notification delivery, ends the rule cooldowns that ended with their digests, or
    /// creates a test delivery.
    /// </summary>
    public static RedisScript WriteNotificationDelivery { get; } = Load("write-notification-delivery", spansStoreWideKeys: false, _notify);

    /// <summary>Starts an alert rule's version, or fires it for its events, lost nodes and condition, as the lease holder.</summary>
    public static RedisScript EvaluateNotificationRule { get; } = Load("evaluate-notification-rule", spansStoreWideKeys: false, _notify);

    /// <summary>Stores a dashboard API key's record unless its name or its key hash is taken.</summary>
    public static RedisScript CreateApiKey { get; } = Load("create-api-key");

    /// <summary>Marks an Active dashboard API key Revoked.</summary>
    public static RedisScript RevokeApiKey { get; } = Load("revoke-api-key");

    /// <summary>Marks Expired every Active dashboard API key whose expiry has come.</summary>
    public static RedisScript ExpireApiKeys { get; } = Load("expire-api-keys");

    /// <summary>Stores a node sample's record unless the namespace holds one of its node and time.</summary>
    public static RedisScript WriteNodeSample { get; } = Load("write-node-sample");

    /// <summary>Removes the oldest node samples taken before a time, up to a count.</summary>
    public static RedisScript RemoveNodeSamples { get; } = Load("remove-node-samples");

    /// <summary>Records a dashboard launch and removes the namespace's launches past the newest it keeps.</summary>
    public static RedisScript RecordLaunch { get; } = Load("record-launch");

    /// <summary>Reads one page of a sorted set of names scored 0, after a cursor, in byte order.</summary>
    public static RedisScript PageNames { get; } = Load("page-names");

    /// <summary>Every script, for the checks that read them all.</summary>
    public static ImmutableArray<RedisScript> All { get; } =
    [
        MigrateLayout, ReleaseMigrationLock, RestoreLayout, CreateJobs, ClaimJob, EndRuns, RenewLease, RecordDetachment, CancelJob, RequeueJob, RemoveJobs,
        EnqueueJobs, MarkUnroutable, SetProcessingControl, SetThrottle, RecordHeartbeat, RecordNodeStopped, AppendJobLog, SetJobProgress,
        SetIndexEntry, AddJobTag, CountJobs, WriteRecurring, DecideOccurrences, RemoveMisses, NotificationLease, PublishNotificationRules,
        WriteNotificationDelivery, EvaluateNotificationRule, Generation, ResetRecord, RecreateRun, CreateApiKey, RevokeApiKey, ExpireApiKeys,
        WriteNodeSample, RemoveNodeSamples, RecordLaunch, PageNames,
    ];

    private static RedisScript Load(string name, bool spansStoreWideKeys = false, params string[] parts)
    {
        // Every script begins with the common part, before the parts it uses.
        parts = ["common", .. parts];
        var source = string.Concat(parts.Select(part => Read($"Bellhop.Redis.ScriptParts.{part}.lua"))) + Read($"Bellhop.Redis.Scripts.{name}.lua");
        return new RedisScript(name, source, spansStoreWideKeys, [.. parts]);
    }

    private static string Read(string resource)
    {
        using var stream = typeof(RedisScripts).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The embedded script {resource} is missing from {typeof(RedisScripts).Assembly.FullName}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
