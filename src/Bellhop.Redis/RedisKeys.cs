using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis;

/// <summary>
/// Composes the store's key names, as docs/redis-key-layout.md lays them out: the prefix, the hash tag
/// <see cref="SharedTag"/> in braces, then, for a namespace's key, the namespace in braces, and a colon and the rest.
/// </summary>
/// <remarks>
/// Redis Cluster hashes a key by the text in its first braces, so every key of a store, of every namespace and
/// store-wide, is in the one slot of <see cref="SharedTag"/>: the scripts that change one namespace's keys and
/// store-wide state in one step stay atomic on a Cluster. The cost is capacity: a store lives on one Cluster shard. The
/// prefix holds no brace and a namespace starts with a letter, never <see cref="SharedTag"/>, so the first braces of every
/// key are the tag, and the namespace is in the second braces right after them or, for a store-wide key, absent.
/// </remarks>
internal sealed class RedisKeys
{
    /// <summary>The hash tag of every key of the store, without its braces.</summary>
    public const string SharedTag = "_shared";

    private readonly string _namespacePrefix;
    private readonly string _sharedPrefix;

    /// <summary>Composes the keys of a namespace under a prefix; both must already be valid.</summary>
    public RedisKeys(string prefix, string namespaceName)
    {
        _namespacePrefix = $"{prefix}{{{SharedTag}}}{{{namespaceName}}}:";
        _sharedPrefix = $"{prefix}{{{SharedTag}}}:";
        Store = Shared("store");
        MigrationLock = Shared("migration-lock");
        StoreRoute = _namespacePrefix;
    }

    /// <summary>
    /// A name in the store's hash slot that is never written: on a Cluster, the store checks the primary that owns it,
    /// the server that runs the store's scripts and answers its TIME.
    /// </summary>
    public RedisKey StoreRoute { get; }
    /// <summary>The store-wide hash whose <c>layout</c> field holds the key-layout version.</summary>
    public RedisKey Store { get; }

    /// <summary>The string a migrating node sets, with NX and an expiry, while it migrates the layout.</summary>
    public RedisKey MigrationLock { get; }

    /// <summary>The string counter whose value is the namespace's last job sequence number.</summary>
    public RedisKey Sequence => Namespace("sequence");

    /// <summary>The time-scored set of the namespace's scheduled jobs, by due time.</summary>
    public RedisKey Scheduled => Namespace("scheduled");

    /// <summary>The time-scored set of the namespace's failed jobs, by the time of their next attempt.</summary>
    public RedisKey Retry => Namespace("retry");

    /// <summary>The time-scored set of the namespace's processing jobs, by lease deadline.</summary>
    public RedisKey Leases => Namespace("leases");

    /// <summary>The time-scored set of the namespace's enqueued jobs, by the time they last entered Enqueued.</summary>
    public RedisKey Enqueued => Namespace("enqueued");

    /// <summary>The namespace's queues: every queue a job was created in.</summary>
    public RedisKey Queues => Namespace("queues");

    /// <summary>The namespace's queues, as <see cref="Queues"/> holds them, all scored 0, so they are in byte order.</summary>
    public RedisKey QueuesByName => Namespace("queues:by-name");

    /// <summary>The runs that succeeded, by lease token, scored by the time of the success.</summary>
    public RedisKey SucceededRuns => Namespace("runs:succeeded");

    /// <summary>The attempts that failed, by lease token, scored by the time the attempt ended.</summary>
    public RedisKey FailedAttempts => Namespace("runs:failed");

    /// <summary>The processing jobs whose cancellation was requested, by sequence.</summary>
    public RedisKey CancelRequested => Namespace("cancel-requested");

    /// <summary>The registry of the namespace's worker nodes, by latest heartbeat.</summary>
    public RedisKey Nodes => Namespace("nodes");

    /// <summary>The registry's nodes, as <see cref="Nodes"/> holds them, all scored 0, so they are in byte order.</summary>
    public RedisKey NodesByName => Namespace("nodes:by-name");

    /// <summary>The namespace's worker nodes by latest heartbeat, kept after the registry lets a node go.</summary>
    public RedisKey NodeHeartbeats => Namespace("node-heartbeats");

    /// <summary>
    /// The namespace's generation hash: the forward-only marker that reveals a flush or a rollback, its reconciling flag
    /// and the time of the last reset.
    /// </summary>
    public RedisKey Generation => Namespace("generation");

    /// <summary>
    /// The namespace's reset record: the last reset a worker detected, written in the same step as the marker's
    /// replacement, and whether an operator acknowledged it. One per namespace; a later reset overwrites it.
    /// </summary>
    public RedisKey Reset => Namespace("reset");

    /// <summary>The number of LongRunning jobs each node of the namespace is processing, by node id.</summary>
    public RedisKey LongRunning => Namespace("long-running");

    /// <summary>The store-wide processing controls: the maintenance pause and every queue's pause and limit.</summary>
    public RedisKey Processing => Shared("processing");

    /// <summary>The number of jobs each queue is processing across every namespace, by queue name.</summary>
    public RedisKey Running => Shared("running");

    /// <summary>The store-wide throttle settings: every key's concurrency Max and rate limit.</summary>
    public RedisKey Throttles => Shared("throttles");

    /// <summary>The channel the store publishes on when the processing controls may admit claims they refused.</summary>
    public RedisChannel ControlsChannel => Channel(_sharedPrefix + "controls");

    /// <summary>The channel a store that has claimed nothing yet waits on: every enqueue of the namespace publishes on it.</summary>
    public RedisChannel NamespaceChannel => Channel(_namespacePrefix + "wake");

    /// <summary>The channel a store that claims from the queue waits on: every enqueue into it publishes on it.</summary>
    public RedisChannel QueueChannel(string queue) => Channel(_namespacePrefix + QueueWakeRest(queue));

    /// <summary>The channel name of <see cref="QueueChannel"/>, as a script gets it.</summary>
    public string QueueChannelName(string queue) => _namespacePrefix + QueueWakeRest(queue);

    /// <summary>The channel name of <see cref="NamespaceChannel"/>, as a script gets it.</summary>
    public string NamespaceChannelName => _namespacePrefix + "wake";

    /// <summary>The channel name of <see cref="ControlsChannel"/>, as a script gets it.</summary>
    public string ControlsChannelName => _sharedPrefix + "controls";

    /// <summary>One job's hash.</summary>
    public RedisKey Job(JobId id) => Namespace("job:" + id.Value);

    /// <summary>One job's hash, by the id's text.</summary>
    public RedisKey Job(string id) => Namespace("job:" + id);

    /// <summary>One job's history: its transitions, oldest first.</summary>
    public RedisKey History(string id) => Namespace($"job:{id}:history");

    /// <summary>The index sets that list one job, kept after its hash expires so they can be trimmed.</summary>
    public RedisKey Entries(string id) => Namespace($"job:{id}:entries");

    /// <summary>One job's captured log.</summary>
    public RedisKey Log(string id) => Namespace($"job:{id}:log");

    /// <summary>One job's stored result.</summary>
    public RedisKey Result(string id) => Namespace($"job:{id}:result");

    /// <summary>One job's awaiting continuations, by sequence; kept after its hash expires so retention can cancel them.</summary>
    public RedisKey Continuations(string id) => Namespace($"job:{id}:continuations");

    /// <summary>
    /// The jobs created with a parent id, by sequence: the index a page of a job's children reads. Each child's entries
    /// set lists it, so the child's removal or trim takes it out, and the set goes with its last child.
    /// </summary>
    public RedisKey Children(string id) => Namespace(ChildrenEntry(id));

    /// <summary>The rest of the name of a job's set of children, as a child's entries set records it.</summary>
    public static string ChildrenEntry(string id) => $"job:{id}:children";

    /// <summary>The string counter whose value is the namespace's last batch sequence number.</summary>
    public RedisKey BatchSequence => Namespace("batch-sequence");

    /// <summary>One batch's hash.</summary>
    public RedisKey Batch(string id) => Namespace("batch:" + id);

    /// <summary>One batch's stored members, by sequence.</summary>
    public RedisKey BatchMembers(string id) => Namespace($"batch:{id}:members");

    /// <summary>One batch's awaiting batch continuations, by sequence.</summary>
    public RedisKey BatchContinuations(string id) => Namespace($"batch:{id}:continuations");

    /// <summary>The namespace's completed and succeeded batches, by batch sequence: what batch retention removes from.</summary>
    public RedisKey FinishedBatches => Namespace("batches:finished");

    /// <summary>The namespace's Active recurring jobs that have a NextRunAt, by name, scored by it.</summary>
    public RedisKey RecurringDue => Namespace("recurring");

    /// <summary>The names of every recurring job of the namespace.</summary>
    public RedisKey RecurringJobs => Namespace("recurring-jobs");

    /// <summary>The namespace's recurring jobs, as <see cref="RecurringJobs"/> holds them, all scored 0, so they are in byte order.</summary>
    public RedisKey RecurringJobsByName => Namespace("recurring-jobs:by-name");

    /// <summary>The string counter whose value is the last version a recurring job of the namespace was given.</summary>
    public RedisKey RecurringVersion => Namespace("recurring-version");

    /// <summary>The names of the namespace's recurring jobs that have a waiting occurrence.</summary>
    public RedisKey RecurringWaiting => Namespace("recurring-waiting");

    /// <summary>The string counter whose value is the namespace's last occurrence id.</summary>
    public RedisKey OccurrenceSequence => Namespace("occurrence-sequence");

    /// <summary>The string counter whose value is the namespace's last miss record id.</summary>
    public RedisKey MissSequence => Namespace("miss-sequence");

    /// <summary>The namespace's miss records, by id.</summary>
    public RedisKey Misses => Namespace("misses");

    /// <summary>The namespace's miss records, by the time they were recorded.</summary>
    public RedisKey MissTimes => Namespace("misses:recorded");

    /// <summary>The namespace's miss records' texts, by id.</summary>
    public RedisKey MissRecords => Namespace("misses:records");

    /// <summary>The namespace's dashboard API keys: each key's record, by its key hash, in every state.</summary>
    public RedisKey ApiKeys => Namespace("api-keys");

    /// <summary>The names of the namespace's dashboard API keys, each with its key hash, so a name is held once.</summary>
    public RedisKey ApiKeyNames => Namespace("api-key-names");

    /// <summary>The names of <see cref="ApiKeyNames"/>, all scored 0, so they are in byte order.</summary>
    public RedisKey ApiKeysByName => Namespace("api-keys:by-name");

    /// <summary>
    /// The names of the namespace's dashboard API keys created on one dashboard, all scored 0, so they are in byte order;
    /// the dashboard's path is a part of the key's name, encoded as <see cref="RedisText.Part"/> encodes one.
    /// </summary>
    public RedisKey ApiKeysOfDashboard(string dashboard) => Namespace("api-keys:by-dashboard:" + RedisText.Part(dashboard));

    /// <summary>The namespace's Active dashboard API keys that expire, by key hash, scored by their expiry.</summary>
    public RedisKey ExpiringApiKeys => Namespace("api-keys:expiring");

    /// <summary>The namespace's node samples: each sample's record, by its time and node.</summary>
    public RedisKey NodeSamples => Namespace("node-samples");

    /// <summary>The namespace's node samples, by their time and node, scored by when they were taken.</summary>
    public RedisKey NodeSampleTimes => Namespace("node-samples:by-time");

    /// <summary>
    /// The nodes of the namespace's node samples, each scored by when its latest sample was taken, so the nodes seen since
    /// a time are one range of it.
    /// </summary>
    public RedisKey NodeSampleNodes => Namespace("node-samples:by-node");

    /// <summary>
    /// One node's samples in the namespace, by their time and node, scored by when they were taken, so a page of nodes
    /// reads only its own nodes' samples.
    /// </summary>
    public RedisKey NodeSamplesOf(string node) => Namespace("node-samples:node:" + RedisText.Part(node));

    /// <summary>The string counter whose value is the namespace's last dashboard launch id.</summary>
    public RedisKey LaunchSequence => Namespace("launch-sequence");

    /// <summary>The namespace's dashboard launches, the newest a record keeps, each as its id and its record, scored by its id.</summary>
    public RedisKey Launches => Namespace("launches");

    /// <summary>
    /// The namespace's tags in use, each scored by the number the tag counter gave it as it came into use, which the tag
    /// summaries page by.
    /// </summary>
    public RedisKey Tags => Namespace("tags");

    /// <summary>The string counter whose value is the last number a tag of the namespace was given as it came into use.</summary>
    public RedisKey TagSequence => Namespace("tag-sequence");

    /// <summary>The store-wide register of recurring job names: the namespace that holds each.</summary>
    public RedisKey RecurringNames => Shared("recurring-names");

    /// <summary>One recurring job's definition.</summary>
    public RedisKey Recurring(string name) => Namespace("recurring:" + RedisText.Part(name));

    /// <summary>The occurrences of the recurring job with a name, by id; a waiting one's job beside it.</summary>
    public RedisKey Occurrences(string name) => Namespace($"recurring:{RedisText.Part(name)}:occurrences");

    /// <summary>
    /// The ids of the occurrences of the recurring job with a name, scored by id, so the newest are read without the
    /// occurrences hash's other entries.
    /// </summary>
    public RedisKey OccurrenceIds(string name) => Namespace($"recurring:{RedisText.Part(name)}:occurrence-ids");

    /// <summary>The waiting occurrences of the recurring job with a name, by id.</summary>
    public RedisKey WaitingOccurrences(string name) => Namespace($"recurring:{RedisText.Part(name)}:waiting");

    /// <summary>The started occurrences of the recurring job with a name whose job is unfinished, by id.</summary>
    public RedisKey ActiveOccurrences(string name) => Namespace($"recurring:{RedisText.Part(name)}:active");

    /// <summary>The last outcome of the recurring job with a name.</summary>
    public RedisKey Outcome(string name) => Namespace($"recurring:{RedisText.Part(name)}:outcome");

    /// <summary>The ready list of a queue's enqueued jobs of one priority, first in first out.</summary>
    public RedisKey Ready(string queue, int priority) =>
        Namespace($"queue:{RedisText.Part(queue)}:ready:{priority.ToString(System.Globalization.CultureInfo.InvariantCulture)}");

    /// <summary>The priorities of a queue that have a ready list.</summary>
    public RedisKey Priorities(string queue) => Namespace($"queue:{RedisText.Part(queue)}:priorities");

    /// <summary>The list of the jobs a node claimed from a queue.</summary>
    public RedisKey Working(string queue, string node) => Namespace($"queue:{RedisText.Part(queue)}:working:{RedisText.Part(node)}");

    /// <summary>The index of the jobs in a state, by sequence.</summary>
    public RedisKey State(JobState state) => Namespace("state:" + StateName(state));

    /// <summary>The finished jobs of a state, by the time they entered it: what retention removes from.</summary>
    public RedisKey Finished(JobState state) => Namespace("finished:" + StateName(state));

    /// <summary>The Unroutable jobs of a job name, by sequence.</summary>
    public RedisKey Unroutable(string name) => Namespace("unroutable:" + RedisText.Part(name));

    /// <summary>The secondary index set of an index and a value, by sequence.</summary>
    public RedisKey Index(string index, string value) => Namespace(IndexEntry(index, value));

    /// <summary>The string that names the active job holding a unique key.</summary>
    public RedisKey Unique(string key) => Namespace("unique:" + RedisText.Part(key));

    /// <summary>One worker node's record.</summary>
    public RedisKey Node(string node) => Namespace("node:" + RedisText.Part(node));

    /// <summary>The number of running jobs with a concurrency key, across every namespace.</summary>
    public RedisKey Concurrency(string key) => Shared("concurrency:" + RedisText.Part(key));

    /// <summary>
    /// The concurrency keys a running job holds, across every namespace: the keys whose counter is above zero, so the
    /// throttles page and the starvation alert find them without reading a Processing job.
    /// </summary>
    public RedisKey HeldConcurrencyKeys => Shared("concurrency-keys");

    /// <summary>The namespace's Processing jobs that hold a concurrency key, by sequence.</summary>
    public RedisKey ConcurrencyHolders(string key) => Namespace("concurrency:" + RedisText.Part(key) + ":holders");

    /// <summary>The namespace's Enqueued jobs of a concurrency key, scored by when each last entered Enqueued.</summary>
    public RedisKey ConcurrencyWaiting(string key) => Namespace("concurrency:" + RedisText.Part(key) + ":waiting");

    /// <summary>The namespace's Enqueued jobs of a rate-limit key, scored by when each last entered Enqueued.</summary>
    public RedisKey RateWaiting(string key) => Namespace("rate:" + RedisText.Part(key) + ":waiting");

    /// <summary>The recorded starts of a rate-limit key, by time.</summary>
    public RedisKey Starts(string key) => Shared("starts:" + RedisText.Part(key));

    /// <summary>The store-wide register of namespaces: every namespace whose store wrote jobs, recurring jobs or nodes.</summary>
    public RedisKey Namespaces => Shared("namespaces");

    /// <summary>
    /// The store-wide notification hash: the notification lease, and the counters of lease tokens, deliveries, rule
    /// cooldowns, alert events and rule versions.
    /// </summary>
    public RedisKey Notifications => Shared("notifications");

    /// <summary>The store-wide notification deliveries: each one's fields, by its zero-padded id.</summary>
    public RedisKey Deliveries => Shared("notification-deliveries");

    /// <summary>Every notification delivery, by id.</summary>
    public RedisKey DeliveryIds => Shared("notification-delivery-ids");

    /// <summary>The notification deliveries in a state, by id.</summary>
    public RedisKey DeliveriesIn(NotificationDeliveryState state) => Shared("notification-deliveries:" + DeliveryStateName(state));

    /// <summary>The pending notification deliveries, by the time of their next attempt.</summary>
    public RedisKey DueDeliveries => Shared("notification-due");

    /// <summary>The pending test delivery of each published rule, by rule name.</summary>
    public RedisKey TestDeliveries => Shared("notification-tests");

    /// <summary>The subject cooldowns: each rule and subject's opener and end.</summary>
    public RedisKey SubjectCooldowns => Shared("notification-subject-cooldowns");

    /// <summary>The subject cooldowns by their end, which the digest pass drops once closed.</summary>
    public RedisKey SubjectCooldownEnds => Shared("notification-subject-cooldown-ends");

    /// <summary>The rule cooldowns not yet ended by a digest pass, and each rule's latest.</summary>
    public RedisKey RuleCooldowns => Shared("notification-rule-cooldowns");

    /// <summary>The rule cooldowns not yet ended by a digest pass, by their end.</summary>
    public RedisKey RuleCooldownEnds => Shared("notification-rule-cooldown-ends");

    /// <summary>The notification rules last published.</summary>
    public RedisKey NotificationRules => Shared("notification-rules");

    /// <summary>
    /// The fourteen keys every notification script but the lease's takes first, in the order Scripts/Parts/notify.lua
    /// reads them.
    /// </summary>
    public RedisKey[] NotificationKeys =>
    [
        Notifications, Deliveries, DeliveryIds,
        DeliveriesIn(NotificationDeliveryState.Pending), DeliveriesIn(NotificationDeliveryState.Sent),
        DeliveriesIn(NotificationDeliveryState.Suppressed), DeliveriesIn(NotificationDeliveryState.Failed),
        DueDeliveries, TestDeliveries, SubjectCooldowns, SubjectCooldownEnds, RuleCooldowns, RuleCooldownEnds, NotificationRules,
    ];

    /// <summary>The rule versions of the rules that watch events, each with how far it has read.</summary>
    public RedisKey AlertVersions => Shared("alert-versions");

    /// <summary>The log of an alert event kind: <c>dead-letters</c>, <c>misses</c>, <c>starts</c> or <c>failures:&lt;attempt&gt;</c>.</summary>
    public RedisKey AlertEvents(string log) => Shared("alert-events:" + log);

    /// <summary>The rule versions that read an alert event log, by the position each has reached in it.</summary>
    public RedisKey AlertReaders(string log) => Shared("alert-readers:" + log);

    /// <summary>The events of a log, or the lost nodes (<c>nodes</c>), delivered for each rule name.</summary>
    public RedisKey AlertMarks(string log) => Shared("alert-marks:" + log);

    /// <summary>Each job name's ended and failed attempts since failure rates began to be counted, across every namespace.</summary>
    public RedisKey RateTotals => Shared("alert-rate-totals");

    /// <summary>A job name's ended and failed attempts at the end of each minute they changed in.</summary>
    public RedisKey Rate(string name) => Shared("alert-rate:" + RedisText.Part(name));

    /// <summary>The name a delivery state goes by in key names.</summary>
    public static string DeliveryStateName(NotificationDeliveryState state) => state switch
    {
        NotificationDeliveryState.Pending => "pending",
        NotificationDeliveryState.Sent => "sent",
        NotificationDeliveryState.Suppressed => "suppressed",
        NotificationDeliveryState.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "The state is not a defined value."),
    };

    /// <summary>The rest of the name of the index of every job of the namespace, as the job's entries set records it.</summary>
    public const string AllJobsEntry = "jobs";

    /// <summary>The index of every job of the namespace, by sequence.</summary>
    public RedisKey AllJobs => Namespace(AllJobsEntry);

    /// <summary>The rest of the name of a queue's index, as the job's entries set records it.</summary>
    public static string QueueJobsEntry(string queue) => $"queue:{RedisText.Part(queue)}:jobs";

    /// <summary>The rest of the name of a job name's index, as the job's entries set records it.</summary>
    public static string NameJobsEntry(string name) => $"name:{RedisText.Part(name)}:jobs";

    // What every entry of the tag index starts with, as the job's entries set records it.
    private static readonly string TagEntryPrefix = IndexEntry(IJobIndex.TagIndex, "");

    /// <summary>The rest of the name of a secondary index entry's set, as the job's entries set records it.</summary>
    public static string IndexEntry(string index, string value) => $"index:{RedisText.Part(index)}:{RedisText.Part(value)}";

    /// <summary>The tag an entry of a job's entries set files it under, or null for an entry of no tag.</summary>
    public static string? TagOfEntry(string entry) =>
        entry.StartsWith(TagEntryPrefix, StringComparison.Ordinal) ? RedisText.Unpart(entry[TagEntryPrefix.Length..]) : null;

    /// <summary>The name a state goes by in key names.</summary>
    public static string StateName(JobState state) => state switch
    {
        JobState.Scheduled => "scheduled",
        JobState.Enqueued => "enqueued",
        JobState.Processing => "processing",
        JobState.Succeeded => "succeeded",
        JobState.Failed => "failed",
        JobState.DeadLettered => "dead-lettered",
        JobState.Cancelled => "cancelled",
        JobState.Awaiting => "awaiting",
        JobState.Unroutable => "unroutable",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "The state is not a defined value."),
    };

    private static string QueueWakeRest(string queue) => $"queue:{RedisText.Part(queue)}:wake";

    /// <summary>
    /// A key of the namespace: the prefix, the shared hash tag, the namespace in braces, a colon, then
    /// <paramref name="rest"/>.
    /// </summary>
    public RedisKey Namespace(string rest) => _namespacePrefix + rest;

    /// <summary>A store-wide key: the prefix, the shared hash tag, a colon, then <paramref name="rest"/>.</summary>
    public RedisKey Shared(string rest) => _sharedPrefix + rest;

    // StackExchange.Redis sends a literal channel's SUBSCRIBE to any primary of a Cluster; key routing sends it, still
    // as a classic SUBSCRIBE, to the primary that owns the shared hash tag's slot, which holds every key of the store.
    private static RedisChannel Channel(string name) => RedisChannel.Literal(name).WithKeyRouting();

    /// <summary>
    /// The hash tag Redis Cluster hashes a key by: the text between the first <c>{</c> and the first <c>}</c> after it,
    /// when that text is not empty; otherwise the whole key.
    /// </summary>
    public static string HashTag(string key) => HashTag(key.AsSpan()).ToString();

    /// <summary>As <see cref="HashTag(string)"/>, without allocating.</summary>
    public static ReadOnlySpan<char> HashTag(ReadOnlySpan<char> key)
    {
        var open = key.IndexOf('{');
        if (open >= 0)
        {
            var close = key[(open + 1)..].IndexOf('}');
            if (close > 0)
            {
                return key.Slice(open + 1, close);
            }
        }

        return key;
    }

    /// <summary>
    /// The namespace a key of the store belongs to: the text in the braces right after its hash tag's; empty for a
    /// store-wide key, whose hash tag the colon follows. A namespace is never empty, so empty means store-wide.
    /// </summary>
    public static ReadOnlySpan<char> NamespaceOf(ReadOnlySpan<char> key)
    {
        var open = key.IndexOf('{');
        var close = open < 0 ? -1 : key[(open + 1)..].IndexOf('}');
        if (close <= 0)
        {
            return [];
        }

        var after = key[(open + close + 2)..];
        if (after.IsEmpty || after[0] != '{')
        {
            return [];
        }

        var end = after[1..].IndexOf('}');
        return end > 0 ? after.Slice(1, end) : [];
    }
}
