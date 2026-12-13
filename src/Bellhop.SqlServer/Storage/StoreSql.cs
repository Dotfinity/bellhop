using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.SqlServer.Schema;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.SqlServer.Storage;

/// <summary>
/// The statements the SQL Server store runs, written once for its schema. Every one is a single atomic statement, or
/// runs inside the transaction its caller opens.
/// </summary>
/// <remarks>
/// <para>
/// States and reasons are written into the text as numbers, not passed as parameters: the filtered indexes are declared
/// on literal states, and the optimizer uses one only when the query names the same literal.
/// </para>
/// <para>
/// The namespace is the parameter <c>@namespace</c>, which the store gives every command, so one text serves every
/// namespace. Jobs, batches, index entries, recurring jobs with their occurrences, outcomes and misses, nodes, their
/// samples, API keys and launches are read and written within it; queues, the maintenance pause and throttles are the
/// whole store's, so a queue's limit and a concurrency key's Max count the processing jobs of every namespace.
/// </para>
/// <para>
/// The columns <c>key</c>, <c>rule</c> and <c>trigger</c> are reserved words in T-SQL, so every statement quotes them
/// in brackets.
/// </para>
/// <para>
/// A statement of several steps is a batch whose steps share variables, as PostgreSQL's CTEs share rows. Each one that
/// writes runs inside <c>BEGIN TRY</c>, so the first error ends the batch rather than letting the steps after it run, and
/// in a transaction the store opens, unless it says otherwise. The time a batch judges by is taken once, into
/// <c>@now</c>, as PostgreSQL's <c>now()</c> is fixed for its statement.
/// </para>
/// <para>
/// A list a statement takes (queues, names, a bulk call's jobs) is one JSON parameter read with <c>OPENJSON</c>. Text read
/// from JSON has the database's collation, so it is cast to the binary collation of the column it meets.
/// </para>
/// </remarks>
internal sealed class StoreSql
{
    /// <summary>How many columns a job is read from: see <see cref="JobColumns"/>.</summary>
    public const int JobColumnCount = 34;

    /// <summary>How many columns a batch is read from, ahead of anything else in the row: see <see cref="BatchColumns"/>.</summary>
    public const int BatchColumnCount = 5;

    /// <summary>The ticks of the latest time .NET and datetime2 represent, 9999-12-31 23:59:59.9999999.</summary>
    public const long MaxTicks = 3155378975999999999;

    /// <summary>
    /// The error a batch fails with when it lost a race on the unique index over the active jobs' keys to a job it could
    /// not see, and cannot settle the race itself; the store runs it again. The store's own errors, which its batches
    /// THROW and its code tells apart by number only, are numbered from 51000.
    /// </summary>
    public const int LostKeyRaceError = 51001;

    /// <summary>
    /// The error a batch fails with when sp_getapplock chose its transaction as a deadlock's victim: sp_getapplock reports
    /// that by its result, not with SQL Server's error 1205, and the store runs the transaction again as it does after 1205.
    /// </summary>
    public const int AppLockDeadlockError = 51002;

    /// <summary>The error a batch fails with when sp_getapplock refused its lock for any other reason.</summary>
    public const int AppLockRefusedError = 51000;

    /// <summary>The collation of every identifier column, which text from a parameter or JSON is cast to.</summary>
    public const string Binary = "Latin1_General_100_BIN2";

    /// <summary>
    /// The filter the dashboard's indexes of jobs have, true of every job. A plan made for any namespace cannot match it,
    /// so only the dashboard's statements, which name it and are planned for their values, use those indexes.
    /// </summary>
    private const string _dashboardFilter = "namespace <> N''";

    /// <summary>
    /// Which database a connection is on (<see cref="DatabaseIdentity"/>), from sys.databases, whose row of the
    /// connection's own database every login can see. It touches no Bellhop table, so it works on a database without
    /// Bellhop's schema and leaves a transaction it runs in usable.
    /// </summary>
    public const string ReadDatabaseIdentity =
        "SELECT d.database_id, d.service_broker_guid, d.create_date FROM sys.databases AS d WHERE d.database_id = DB_ID()";

    /// <summary>
    /// <see cref="ReadDatabaseIdentity"/>, then the savepoint of a create in the application's transaction, in the same
    /// round trip and before the create's batch is sent: a batch cut short before its own first statement then still
    /// rolls back to this call's savepoint (<see cref="RollBackCreateJob"/>), never to one an earlier create of the
    /// transaction took under the same name.
    /// </summary>
    public const string ReadDatabaseIdentityAndSaveCreate = $"{ReadDatabaseIdentity}; SAVE TRANSACTION {_createJobSavepoint};";

    /// <summary>
    /// Rolls the application's transaction back to the latest create's savepoint, after the create's batch failed: a
    /// cancel or a command timeout ends the batch without running its CATCH, and with XACT_ABORT off SQL Server keeps the
    /// transaction and the writes made so far. A transaction SQL Server has rolled back or doomed is left as it is.
    /// </summary>
    public const string RollBackCreateJob = $"IF XACT_STATE() = 1 ROLLBACK TRANSACTION {_createJobSavepoint};";

    // The savepoint a create's writes start after. SQL Server rolls back to the latest savepoint of a name.
    private const string _createJobSavepoint = "bellhop_create_job";

    /// <summary>The tag index's name as a literal of a statement's text.</summary>
    private const string _tagIndex = $"N'{IJobIndex.TagIndex}'";

    /// <summary>The earliest datetime2, from which a time's ticks are counted, as .NET counts them.</summary>
    public const string TickZero = "CAST('0001-01-01T00:00:00' AS datetime2(7))";

    // The ticks of the Unix epoch, where fixed rate-limit windows start, as the other stores align them.
    private const long _unixEpochTicks = 621355968000000000;

    private readonly string _schema;

    public StoreSql(string schema)
    {
        var s = SchemaName.Quote(schema);
        _schema = s;
        var scheduled = Number(JobState.Scheduled);
        var enqueued = Number(JobState.Enqueued);
        var processing = Number(JobState.Processing);
        var failed = Number(JobState.Failed);
        var active = string.Join(", ", scheduled, enqueued, processing, failed, Number(JobState.Awaiting), Number(JobState.Unroutable));
        var controls = AppLockResource.Controls(schema);
        var limits = AppLockResource.ConcurrencyLimits(schema);

        // Files each job the source created in the secondary index: under the tag index once for each of its tags, and
        // under the correlation-id index when it has an id. The source, aliased c, gives the job's id, tags (a JSON
        // array) and correlation_id. An entry already there is left alone: the primary key has no namespace. The index
        // names are constants of the code, never application data.
        string IndexCreated(string source) => $"""
            INSERT INTO {s}.job_index (index_name, value, job_id, namespace)
            SELECT e.index_name, e.value, e.job_id, @namespace
            FROM (
                SELECT N'{IJobIndex.TagIndex}' AS index_name, CAST(t.value AS nvarchar({IJobIndex.MaxValueLength})) COLLATE {Binary} AS value,
                    {IdText("c.id")} AS job_id
                FROM {source}
                CROSS APPLY OPENJSON(c.tags) AS t
                UNION ALL
                SELECT N'{IJobIndex.CorrelationIdIndex}', c.correlation_id, {IdText("c.id")}
                FROM {source}
                WHERE c.correlation_id IS NOT NULL
            ) AS e
            WHERE NOT EXISTS (
                SELECT 1 FROM {s}.job_index AS x
                WHERE {Entry("x.", "e.index_name", "e.value")} AND x.job_id = e.job_id
            );
            """;

        StoreStateTable = $"{s}.store_state";
        RecurringJobsTable = $"{s}.recurring_jobs";

        StoredVersion = $"SELECT schema_version FROM {s}.store_state";

        // One row always: whether the time fits, then the job created, or the active job holding its key and whether its
        // scheduledAt moved. With neither, a create of the key that this batch could not see won the unique index; the
        // caller runs the batch again. Any error rolls the batch back to its savepoint, so the caller's transaction keeps
        // none of the job and stays usable unless the error doomed it. The update checks the holder's state again on the
        // row, so a holder that has left Scheduled meanwhile is not moved. The delay is checked against the room left from
        // the clock before it is added, as a sum past datetime2's range raises an error.
        string CreateJobStatement(string holderHint) => $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @now_ticks bigint = {Ticks("@now")};
            DECLARE @fits bit = CASE WHEN @delay IS NULL OR @delay BETWEEN -@now_ticks AND {MaxTicks} - @now_ticks THEN 1 ELSE 0 END;
            DECLARE @due datetime2(7) = CASE WHEN @fits = 1 THEN COALESCE(@scheduled_at, {FromTicks("@now_ticks + @delay")}) END;
            DECLARE @holder bigint, @holder_state int, @rescheduled bit = 0, @created bigint, @state int, @enqueue_order bigint;
            DECLARE @writing_job bit = 0;
            SAVE TRANSACTION {_createJobSavepoint};
            BEGIN TRY
                IF @unique_key IS NOT NULL
                    SELECT @holder = j.id, @holder_state = j.state
                    FROM {s}.jobs AS j{holderHint}
                    WHERE j.unique_key = @unique_key AND j.unique_key IS NOT NULL AND j.namespace = @namespace AND j.state IN ({active});

                IF @holder IS NOT NULL
                BEGIN
                    IF @holder_state = {scheduled} AND @replace_schedule = 1 AND @due IS NOT NULL
                    BEGIN
                        UPDATE {s}.jobs SET scheduled_at = @due WHERE id = @holder AND state = {scheduled};
                        SET @rescheduled = CASE WHEN @@ROWCOUNT = 1 THEN 1 ELSE 0 END;
                    END
                END
                ELSE IF @fits = 1
                BEGIN
                    SET @state = CASE WHEN @due > @now THEN {scheduled} ELSE {enqueued} END;
                    IF @state = {enqueued}
                        SET @enqueue_order = NEXT VALUE FOR {s}.enqueue_order;

                    SET @writing_job = 1;
                    INSERT INTO {s}.jobs (name, queue, priority, state, payload, created_at, scheduled_at, enqueued_at,
                        enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, unique_key,
                        concurrency_key, rate_limit_key, long_running, tags, correlation_id, parameters, namespace)
                    VALUES (@name, @queue, @priority, @state, @payload, @now, @due, CASE WHEN @state = {enqueued} THEN @now END,
                        @enqueue_order, @max_attempts, @retry_delay_ticks, @timeout_ticks, @parent_id, @trace_parent, @trace_state,
                        @unique_key, @concurrency_key, @rate_limit_key, @long_running, @tags, @correlation_id, @parameters, @namespace);
                    SET @writing_job = 0;
                    SET @created = SCOPE_IDENTITY();

                    INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                    VALUES (@created, NULL, @state, @now, @node, {Number(JobTransitionReason.Created)});

                    {IndexCreated("(SELECT @created AS id, @tags AS tags, @correlation_id AS correlation_id) AS c")}
                END
            END TRY
            BEGIN CATCH
                IF XACT_STATE() = 1
                BEGIN
                    ROLLBACK TRANSACTION {_createJobSavepoint};
                    IF {_isLostKeyRace}
                    BEGIN
                        SELECT @fits, CAST(NULL AS bigint), CAST(NULL AS bigint), CAST(0 AS bit);
                        RETURN;
                    END;
                END;
                THROW;
            END CATCH;
            SELECT @fits, @created, @holder, @rescheduled;
            """;

        // The holder is locked, so its schedule moves only from the state this batch read.
        CreateJob = CreateJobStatement(" WITH (UPDLOCK, ROWLOCK)");

        // In the application's transaction a lock would last until the application commits, keeping workers from renewing,
        // finishing or cancelling the holder all that time, so the holder is read without one.
        CreateJobInTransaction = CreateJobStatement(string.Empty);

        // One row per job, in the call's order: the job created, or the active job holding its key. When a job under the
        // Error policy has a holder, nothing is written and every row names the first such job (counted from 1) and its
        // holder. A create of a key that this batch could not see yet fails it on the unique index, and the caller runs it
        // again in a new transaction. Ids and enqueue orders are drawn in the call's order: the identity follows the
        // insert's ORDER BY, and the enqueue orders are one range of the sequence, which also tells which job each new id
        // belongs to. Each job is one element of the JSON array @jobs, its retry delays, tags and parameters JSON of their
        // own.
        // The batch is its own transaction, so a call is one round trip: a SqlClient transaction would add its begin and
        // commit as requests of their own. XACT_ABORT rolls the transaction back when the batch is cut short by a cancel
        // or a timeout, where no CATCH runs. The setting outlasts the batch on its pooled session, where the other
        // statements expect it off, so the batch sets it off again whether it commits or fails; one cut short leaves that
        // to the reset of the session when the pool next hands it out.
        CreateJobs = $"""
            SET XACT_ABORT ON;
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @refused_ord int, @refused_holder bigint, @count int, @range_first sql_variant, @first_order bigint, @writing_job bit = 0;
            DECLARE @input TABLE (
                ord int NOT NULL PRIMARY KEY,
                name nvarchar(200) COLLATE {Binary} NOT NULL,
                queue nvarchar(200) COLLATE {Binary} NOT NULL,
                priority int NOT NULL,
                payload nvarchar(max) NOT NULL,
                max_attempts int NOT NULL,
                retry_delay_ticks nvarchar(max) NOT NULL,
                timeout_ticks bigint NOT NULL,
                parent_id nvarchar(64) COLLATE {Binary} NULL,
                trace_parent nvarchar(max) NULL,
                trace_state nvarchar(512) NULL,
                unique_key nvarchar(200) COLLATE {Binary} NULL,
                rejects_duplicate bit NOT NULL,
                concurrency_key nvarchar(200) COLLATE {Binary} NULL,
                rate_limit_key nvarchar(200) COLLATE {Binary} NULL,
                long_running bit NOT NULL,
                tags nvarchar(max) NOT NULL,
                correlation_id nvarchar(128) COLLATE {Binary} NULL,
                parameters nvarchar(max) NOT NULL);
            DECLARE @holder TABLE (unique_key nvarchar(200) COLLATE {Binary} NOT NULL PRIMARY KEY, id bigint NOT NULL);
            DECLARE @plan TABLE (ord int NOT NULL PRIMARY KEY, position bigint NOT NULL);
            DECLARE @created TABLE (
                id bigint NOT NULL PRIMARY KEY,
                enqueue_order bigint NOT NULL UNIQUE,
                tags nvarchar(max) NOT NULL,
                correlation_id nvarchar(128) COLLATE {Binary} NULL);
            BEGIN TRY
                BEGIN TRANSACTION;
                INSERT INTO @input
                SELECT CAST(a.[key] AS int) + 1, j.name, j.queue, j.priority, j.payload, j.max_attempts, j.retry_delay_ticks,
                    j.timeout_ticks, j.parent_id, j.trace_parent, j.trace_state, j.unique_key, j.rejects_duplicate, j.concurrency_key,
                    j.rate_limit_key, j.long_running, j.tags, j.correlation_id, j.parameters
                FROM OPENJSON(@jobs) AS a
                CROSS APPLY OPENJSON(a.value) WITH (
                    name nvarchar(200) '$.name',
                    queue nvarchar(200) '$.queue',
                    priority int '$.priority',
                    payload nvarchar(max) '$.payload',
                    max_attempts int '$.max_attempts',
                    retry_delay_ticks nvarchar(max) '$.retry_delay_ticks' AS JSON,
                    timeout_ticks bigint '$.timeout_ticks',
                    parent_id nvarchar(64) '$.parent_id',
                    trace_parent nvarchar(max) '$.trace_parent',
                    trace_state nvarchar(512) '$.trace_state',
                    unique_key nvarchar(200) '$.unique_key',
                    rejects_duplicate bit '$.rejects_duplicate',
                    concurrency_key nvarchar(200) '$.concurrency_key',
                    rate_limit_key nvarchar(200) '$.rate_limit_key',
                    long_running bit '$.long_running',
                    tags nvarchar(max) '$.tags' AS JSON,
                    correlation_id nvarchar(128) '$.correlation_id',
                    parameters nvarchar(max) '$.parameters' AS JSON) AS j;

                INSERT INTO @holder (unique_key, id)
                SELECT j.unique_key, j.id
                FROM {s}.jobs AS j WITH (UPDLOCK, ROWLOCK)
                WHERE j.unique_key IN (SELECT i.unique_key FROM @input AS i WHERE i.unique_key IS NOT NULL)
                    AND j.unique_key IS NOT NULL AND j.namespace = @namespace AND j.state IN ({active});

                SELECT TOP (1) @refused_ord = i.ord, @refused_holder = h.id
                FROM @input AS i
                JOIN @holder AS h ON h.unique_key = i.unique_key
                WHERE i.rejects_duplicate = 1
                ORDER BY i.ord;

                IF @refused_ord IS NULL
                BEGIN
                    INSERT INTO @plan (ord, position)
                    SELECT i.ord, ROW_NUMBER() OVER (ORDER BY i.ord)
                    FROM @input AS i
                    WHERE NOT EXISTS (SELECT 1 FROM @holder AS h WHERE h.unique_key = i.unique_key);
                    SET @count = @@ROWCOUNT;

                    IF @count > 0
                    BEGIN
                        EXEC sp_sequence_get_range @sequence_name = N'{s}.enqueue_order', @range_size = @count,
                            @range_first_value = @range_first OUTPUT;
                        SET @first_order = CAST(@range_first AS bigint);

                        SET @writing_job = 1;
                        INSERT INTO {s}.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order,
                            max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, unique_key,
                            concurrency_key, rate_limit_key, long_running, tags, correlation_id, parameters, namespace)
                        OUTPUT inserted.id, inserted.enqueue_order, inserted.tags, inserted.correlation_id
                            INTO @created (id, enqueue_order, tags, correlation_id)
                        SELECT i.name, i.queue, i.priority, {enqueued}, i.payload, @now, @now, @first_order + p.position - 1,
                            i.max_attempts, i.retry_delay_ticks, i.timeout_ticks, i.parent_id, i.trace_parent, i.trace_state,
                            i.unique_key, i.concurrency_key, i.rate_limit_key, i.long_running, i.tags, i.correlation_id,
                            i.parameters, @namespace
                        FROM @plan AS p
                        JOIN @input AS i ON i.ord = p.ord
                        ORDER BY p.ord;
                        SET @writing_job = 0;

                        INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                        SELECT c.id, NULL, {enqueued}, @now, @node, {Number(JobTransitionReason.Created)} FROM @created AS c;

                        {IndexCreated("@created AS c")}
                    END
                END
                COMMIT TRANSACTION;
            END TRY
            BEGIN CATCH
                IF @@TRANCOUNT > 0
                    ROLLBACK TRANSACTION;
                SET XACT_ABORT OFF;
                IF {_isLostKeyRace}
                    {ThrowLostKeyRace}
                THROW;
            END CATCH;
            SET XACT_ABORT OFF;
            SELECT c.id, h.id, @refused_ord, @refused_holder
            FROM @input AS i
            LEFT JOIN @plan AS p ON p.ord = i.ord
            LEFT JOIN @created AS c ON c.enqueue_order = @first_order + p.position - 1
            LEFT JOIN @holder AS h ON h.unique_key = i.unique_key
            ORDER BY i.ord;
            """;

        // With READ_COMMITTED_SNAPSHOT off, a plain read of a job an application's open transaction created would wait
        // for that transaction, so the read first checks, passing over locked rows, that the job is committed: its row
        // or one of its transitions can be read without waiting. A job whose row a store write holds still has its
        // committed transitions, and is read once that short write ends; one whose create has not committed has neither,
        // and reads as no job, as it does with the setting on.
        string IfCommitted(string select) => $"""
            IF EXISTS (SELECT 1 FROM {s}.jobs WITH (READPAST) WHERE id = @id AND namespace = @namespace)
                OR EXISTS (SELECT 1 FROM {s}.job_transitions WITH (READPAST) WHERE job_id = @id)
                {select};
            """;

        GetJob = IfCommitted($"SELECT {JobColumns("j")} FROM {s}.jobs AS j WHERE j.id = @id AND j.namespace = @namespace");

        // The due jobs are locked as they are read, skipping any another session holds; the two states are read by their
        // own filtered indexes and merged in due order. Their enqueue orders are one range of the sequence, drawn in that
        // order. The update seeks them by id: a plan made while the table was small scans it and waits on any row another
        // session holds, such as that of a node stalled inside a write.
        PromoteDueJobs = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @count int, @range_first sql_variant, @first_order bigint;
            DECLARE @now_ticks bigint, @until datetime2(7), @next_scheduled datetime2(7), @next_retry datetime2(7), @next_due datetime2(7);
            DECLARE @due TABLE (id bigint NOT NULL PRIMARY KEY, from_state int NOT NULL, due_at datetime2(7) NOT NULL, position bigint NOT NULL);
            BEGIN TRY
                -- Each branch names its filtered index: @now is a local variable, so the optimizer guesses that about 30%
                -- of the rows are due and scans the whole table, future jobs and all, on every pass. A renamed or dropped
                -- index fails this statement outright.
                INSERT INTO @due (id, from_state, due_at, position)
                SELECT TOP (@max_count) d.id, d.state, d.due_at, ROW_NUMBER() OVER (ORDER BY d.due_at, d.id)
                FROM (
                    SELECT j.id, j.state, j.scheduled_at AS due_at
                    FROM {s}.jobs AS j WITH (UPDLOCK, READPAST, ROWLOCK, INDEX(jobs_scheduled))
                    WHERE j.state = {scheduled} AND j.scheduled_at <= @now AND j.namespace = @namespace
                    UNION ALL
                    SELECT j.id, j.state, j.retry_at
                    FROM {s}.jobs AS j WITH (UPDLOCK, READPAST, ROWLOCK, INDEX(jobs_failed))
                    WHERE j.state = {failed} AND j.retry_at <= @now AND j.namespace = @namespace
                ) AS d
                ORDER BY d.due_at, d.id;
                SET @count = @@ROWCOUNT;

                IF @count > 0
                BEGIN
                    EXEC sp_sequence_get_range @sequence_name = N'{s}.enqueue_order', @range_size = @count,
                        @range_first_value = @range_first OUTPUT;
                    SET @first_order = CAST(@range_first AS bigint);

                    UPDATE j
                    SET state = {enqueued}, retry_at = NULL, enqueued_at = @now, enqueue_order = @first_order + d.position - 1
                    FROM {s}.jobs AS j WITH (FORCESEEK)
                    JOIN @due AS d ON d.id = j.id;

                    INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                    SELECT d.id, d.from_state, {enqueued}, @now, @node, {Number(JobTransitionReason.Promoted)} FROM @due AS d;
                END

                -- Only a hint for pacing the next pass: a row another transaction holds is passed over, not waited for.
                -- It may then report a later job than the earliest, or none; the wait is at most a PollInterval, and the
                -- next pass finds the job. The indexes are named for the same reason as in the pick above.
                SET @now_ticks = {Ticks("@now")};
                SET @until = {FromTicks($"CASE WHEN @look_ahead >= {MaxTicks} - @now_ticks THEN {MaxTicks} ELSE @now_ticks + @look_ahead END")};
                SET @next_scheduled = (
                    SELECT TOP (1) j.scheduled_at FROM {s}.jobs AS j WITH (READPAST, INDEX(jobs_scheduled))
                    WHERE j.state = {scheduled} AND j.scheduled_at > @now AND j.scheduled_at <= @until AND j.namespace = @namespace
                    ORDER BY j.scheduled_at);
                SET @next_retry = (
                    SELECT TOP (1) j.retry_at FROM {s}.jobs AS j WITH (READPAST, INDEX(jobs_failed))
                    WHERE j.state = {failed} AND j.retry_at > @now AND j.retry_at <= @until AND j.namespace = @namespace
                    ORDER BY j.retry_at);
                SET @next_due = CASE WHEN @next_retry IS NULL OR @next_scheduled < @next_retry THEN @next_scheduled ELSE @next_retry END;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT d.id FROM @due AS d ORDER BY d.position;
            SELECT {Ticks("@next_due")} - @now_ticks AS next_due_in;
            """;

        TakeControlsExclusive = $"""
            {_lockVariables}
            {TakeLock(controls, "Exclusive")}
            """;

        TakeControlsShared = $"""
            {_lockVariables}
            {TakeLock(controls, "Shared")}
            """;

        // One cheap indexed read for an idle node: whether any job of the claim's names waits in its queues at all. A row
        // another session has locked is passed over rather than waited for: an uncommitted create is not there yet, and a
        // job being claimed is no longer there to claim.
        HasClaimableJob = $"""
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM {s}.jobs AS j WITH (READPAST)
                WHERE j.state = {enqueued} AND j.queue IN {JsonTexts("@queues", NewJob.MaxQueueLength)} AND j.namespace = @namespace
                    AND j.name IN {JsonTexts("@names", NewJob.MaxNameLength)}
            ) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
            """;

        // The claim holds the controls lock shared, then the limits lock while one of its queues has a concurrency limit or
        // a job of its names with a throttle key waits in one, so two claims never both count the same slot, key or rate
        // free. Taking the limits lock is kept in @limits_locked: a job with a throttle key is claimed only then, so one
        // enqueued after the check is never claimed without the lock, while claims of jobs without keys stay unserialized.
        // The check passes over rows other sessions hold, as an application's uncommitted create would otherwise hold
        // every claim until it commits; a job it passes over is one the pick below would pass over too.
        //
        // The queues are judged once each, before any job: a paused queue, or one with as many jobs processing as its
        // limit, admits no claim. A queue's limit and a concurrency key's Max count the processing jobs of every
        // namespace, as queues and throttles are the whole store's; only the candidates are the claim's namespace's. Under
        // the limits lock the throttles are judged once per claim: the concurrency keys with as many jobs processing as
        // their Max, and the rate-limit keys with as many starts in their window as their limit; the node's processing
        // LongRunning jobs are counted when the claim has a limit. Every count runs after the locks, so it sees what the
        // claim before it committed, with READ_COMMITTED_SNAPSHOT on or off. Windows are judged, and starts recorded, at
        // the batch's time, taken after the locks, so the claims they serialize record their starts in the order they were
        // made. A start at or after a window's start counts, with no upper bound.
        //
        // The counts of a queue's and a key's processing jobs read their filtered index alone and pass over the keys
        // another session holds there. Under the limits lock no other claim of such a job is in flight, so a held key is a
        // job leaving Processing: a success, failure, cancel, release or lease recovery being written. Counting it would
        // wait for that write, and a node stalled inside it would hold every claim of the queue or key until it woke;
        // passed over, the job counts as gone a moment early. If that write rolls back, as a deadlock's victim's does, the
        // stored count can pass the limit until it is written again, but no more jobs run: the job's handler has ended,
        // or its lease has. The node's LongRunning count seeks its own keys in its filtered index, so it reads no other
        // node's rows. The indexes are named in the statements: renaming one fails every claim.
        //
        // The queues are tried in the claim's order, each by one ordered seek of its waiting jobs, so a queue's backlog
        // is never sorted; the first job found is the first by queue order, priority and enqueue order, as on the other
        // SQL stores.
        ClaimJob = $"""
            {_lockVariables}
            DECLARE @throttled bit = 0, @limits_locked bit = 0, @now datetime2(7), @now_ticks bigint, @fits bit;
            DECLARE @long_running_held int = 0, @position int = -1, @queue nvarchar(200), @id bigint;
            DECLARE @queue_list TABLE (position int NOT NULL PRIMARY KEY, name nvarchar(200) COLLATE {Binary} NOT NULL UNIQUE);
            DECLARE @name_list TABLE (name nvarchar(200) COLLATE {Binary} NOT NULL PRIMARY KEY);
            DECLARE @admitted TABLE (position int NOT NULL PRIMARY KEY, name nvarchar(200) COLLATE {Binary} NOT NULL);
            DECLARE @full_keys TABLE ([key] nvarchar(200) COLLATE {Binary} NOT NULL PRIMARY KEY);
            DECLARE @exhausted_keys TABLE ([key] nvarchar(200) COLLATE {Binary} NOT NULL PRIMARY KEY);
            {_claimVariables}
            BEGIN TRY
                {TakeLock(controls, "Shared")}

                INSERT INTO @queue_list (position, name) SELECT CAST(q.[key] AS int), q.value FROM OPENJSON(@queues) AS q;
                INSERT INTO @name_list (name) SELECT n.value FROM OPENJSON(@names) AS n;

                IF EXISTS (
                    SELECT 1 FROM {s}.jobs AS j WITH (READPAST)
                    JOIN @queue_list AS q ON j.queue = q.name
                    WHERE j.state = {enqueued} AND j.concurrency_key IS NOT NULL AND j.namespace = @namespace
                        AND j.name IN (SELECT n.name FROM @name_list AS n))
                    OR EXISTS (
                    SELECT 1 FROM {s}.jobs AS j WITH (READPAST)
                    JOIN @queue_list AS q ON j.queue = q.name
                    WHERE j.state = {enqueued} AND j.rate_limit_key IS NOT NULL AND j.namespace = @namespace
                        AND j.name IN (SELECT n.name FROM @name_list AS n))
                    SET @throttled = 1;

                IF @throttled = 1 OR EXISTS (
                    SELECT 1 FROM {s}.queues AS c JOIN @queue_list AS q ON q.name = c.name
                    WHERE c.concurrency_limit IS NOT NULL AND c.is_paused = 0)
                BEGIN
                    {TakeLock(limits, "Exclusive")}
                    SET @limits_locked = 1;
                END

                SET @now = SYSUTCDATETIME();
                SET @now_ticks = {Ticks("@now")};
                SET @fits = CASE WHEN @lease <= {MaxTicks} - @now_ticks THEN 1 ELSE 0 END;

                IF @fits = 1 AND (SELECT maintenance_on FROM {s}.store_state) = 0
                    INSERT INTO @admitted (position, name)
                    SELECT q.position, q.name
                    FROM @queue_list AS q
                    LEFT JOIN {s}.queues AS c ON c.name = q.name
                    WHERE c.name IS NULL OR (c.is_paused = 0 AND (c.concurrency_limit IS NULL
                        OR (SELECT COUNT(*) FROM {s}.jobs AS p WITH (READPAST, INDEX(jobs_processing_queue))
                            WHERE p.state = {processing} AND p.queue = q.name) < c.concurrency_limit));

                IF @limits_locked = 1
                BEGIN
                    INSERT INTO @full_keys ([key])
                    SELECT p.concurrency_key
                    FROM {s}.jobs AS p WITH (READPAST, INDEX(jobs_processing_concurrency_key))
                    LEFT JOIN {s}.throttles AS t ON t.[key] = p.concurrency_key
                    WHERE p.state = {processing} AND p.concurrency_key IS NOT NULL
                    GROUP BY p.concurrency_key, t.concurrency_key_max
                    HAVING COUNT(*) >= COALESCE(t.concurrency_key_max, 1);

                    INSERT INTO @exhausted_keys ([key])
                    SELECT t.[key] FROM {s}.throttles AS t WHERE {RateExhausted(s, "t")};
                END

                IF @long_running_limit IS NOT NULL
                    SELECT @long_running_held = COUNT(*)
                    FROM {s}.jobs AS p WITH (INDEX(jobs_processing_long_running), FORCESEEK)
                    WHERE p.state = {processing} AND p.long_running = 1 AND p.lease_owner = @node;

                WHILE @id IS NULL
                BEGIN
                    SET @queue = NULL;
                    SELECT TOP (1) @position = a.position, @queue = a.name FROM @admitted AS a WHERE a.position > @position ORDER BY a.position;
                    IF @queue IS NULL
                        BREAK;

                    -- The pick: UPDLOCK keeps the row from every other claim until this transaction ends, and READPAST passes
                    -- over a row another transaction has locked rather than waiting for it.
                    SELECT TOP (1) @id = j.id
                    FROM {s}.jobs AS j WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE j.queue = @queue AND j.state = {enqueued} AND j.namespace = @namespace
                        AND j.name IN (SELECT n.name FROM @name_list AS n)
                        AND (j.concurrency_key IS NULL OR (@limits_locked = 1 AND j.concurrency_key NOT IN (SELECT k.[key] FROM @full_keys AS k)))
                        AND (j.rate_limit_key IS NULL OR (@limits_locked = 1 AND j.rate_limit_key NOT IN (SELECT k.[key] FROM @exhausted_keys AS k)))
                        AND (j.long_running = 0 OR @long_running_limit IS NULL OR @long_running_held < @long_running_limit)
                    ORDER BY j.priority DESC, j.enqueue_order;
                END

                {ClaimPicked(s)}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            {ClaimResult(s, string.Empty)}
            """;

        // The job is judged as ClaimJob judges a candidate, and the first refusal that holds is returned in the trailing
        // outcome column; only a job no refusal holds back is locked and claimed. A job that the judgement admits but the
        // pick does not take, as another session holds it or it left Enqueued meanwhile, is NotEnqueued. The limits lock
        // is taken while the job's queue has a concurrency limit, or the job has a concurrency or rate-limit key; a job's
        // keys and queue never change, so whether it needs the lock does not depend on its state, which is read again
        // after the lock. Both reads of the job pass over its row while another session holds it, as an application's
        // uncommitted create would otherwise hold the claim until it commits; a job the first read passed over is
        // NotEnqueued, as its keys decided no lock.
        var byIdOutcome =
            $", CASE WHEN @id IS NOT NULL THEN {Number(JobClaimByIdOutcome.Claimed)} " +
            $"ELSE COALESCE(NULLIF(@outcome, {Number(JobClaimByIdOutcome.Claimed)}), {Number(JobClaimByIdOutcome.NotEnqueued)}) END AS outcome";
        ClaimJobById = $"""
            {_lockVariables}
            DECLARE @now datetime2(7), @now_ticks bigint, @fits bit, @state int, @queue nvarchar(200), @outcome int;
            DECLARE @concurrency_key nvarchar(200), @rate_limit_key nvarchar(200), @id bigint;
            {_claimVariables}
            BEGIN TRY
                {TakeLock(controls, "Shared")}

                SELECT @queue = j.queue, @concurrency_key = j.concurrency_key, @rate_limit_key = j.rate_limit_key
                FROM {s}.jobs AS j WITH (READPAST)
                WHERE j.id = @job_id AND j.namespace = @namespace;

                IF @concurrency_key IS NOT NULL OR @rate_limit_key IS NOT NULL OR EXISTS (
                    SELECT 1 FROM {s}.queues AS q WHERE q.name = @queue AND q.concurrency_limit IS NOT NULL AND q.is_paused = 0)
                BEGIN
                    {TakeLock(limits, "Exclusive")}
                END

                SET @now = SYSUTCDATETIME();
                SET @now_ticks = {Ticks("@now")};
                SET @fits = CASE WHEN @lease <= {MaxTicks} - @now_ticks THEN 1 ELSE 0 END;

                IF @queue IS NOT NULL
                    SELECT @state = j.state FROM {s}.jobs AS j WITH (READPAST) WHERE j.id = @job_id AND j.namespace = @namespace;

                SET @outcome = CASE
                    WHEN @state IS NULL OR @state <> {enqueued} THEN {Number(JobClaimByIdOutcome.NotEnqueued)}
                    WHEN (SELECT maintenance_on FROM {s}.store_state) = 1 OR EXISTS (
                        SELECT 1 FROM {s}.queues AS c
                        WHERE c.name = @queue AND (c.is_paused = 1 OR (c.concurrency_limit IS NOT NULL
                            AND (SELECT COUNT(*) FROM {s}.jobs AS p WITH (READPAST, INDEX(jobs_processing_queue))
                                WHERE p.state = {processing} AND p.queue = @queue) >= c.concurrency_limit)))
                        THEN {Number(JobClaimByIdOutcome.ProcessingControls)}
                    WHEN @concurrency_key IS NOT NULL
                        AND (SELECT COUNT(*) FROM {s}.jobs AS p WITH (READPAST, INDEX(jobs_processing_concurrency_key))
                            WHERE p.state = {processing} AND p.concurrency_key = @concurrency_key)
                            >= COALESCE((SELECT k.concurrency_key_max FROM {s}.throttles AS k WHERE k.[key] = @concurrency_key), 1)
                        THEN {Number(JobClaimByIdOutcome.ConcurrencyKeyHeld)}
                    WHEN EXISTS (SELECT 1 FROM {s}.throttles AS r WHERE r.[key] = @rate_limit_key AND {RateExhausted(s, "r")})
                        THEN {Number(JobClaimByIdOutcome.RateLimitReached)}
                    ELSE {Number(JobClaimByIdOutcome.Claimed)} END;

                -- As ClaimJob's pick: UPDLOCK keeps the row from every other claim until this transaction ends, and READPAST
                -- passes over a row another transaction has locked rather than waiting for it.
                IF @fits = 1 AND @outcome = {Number(JobClaimByIdOutcome.Claimed)}
                    SELECT @id = j.id
                    FROM {s}.jobs AS j WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE j.id = @job_id AND j.namespace = @namespace AND j.state = {enqueued};

                {ClaimPicked(s)}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            {ClaimResult(s, byIdOutcome)}
            """;

        // One row always: whether the lease fits, then the lease's new end, or null when the attempt no longer holds the job.
        RenewLease = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @now_ticks bigint = {Ticks("@now")};
            DECLARE @fits bit = CASE WHEN @lease <= {MaxTicks} - @now_ticks THEN 1 ELSE 0 END;
            DECLARE @expires datetime2(7) = CASE WHEN @fits = 1 THEN {FromTicks("@now_ticks + @lease")} END;
            DECLARE @renewed datetime2(7);
            UPDATE {s}.jobs
            SET @renewed = lease_expires_at = CASE WHEN lease_expires_at > @expires THEN lease_expires_at ELSE @expires END
            WHERE id = @id AND namespace = @namespace AND state = {processing} AND {Exact("lease_token", "@lease_token")} AND @fits = 1;
            SELECT @fits, @renewed;
            """;

        // No row means no such job: creating a job records its first transition in the same batch. Read as GetJob is.
        GetJobHistory = IfCommitted($"""
            SELECT t.from_state, t.to_state, t.at, t.node, t.reason, t.exception_type, t.message, t.stack_trace, t.detachment
                FROM {s}.jobs AS j
                JOIN {s}.job_transitions AS t ON t.job_id = j.id
                WHERE j.id = @id AND j.namespace = @namespace
                ORDER BY t.id
            """);

        GetQueue = $"SELECT is_paused, concurrency_limit FROM {s}.queues WHERE name = @name";

        // Run under the controls lock, so no other write of the queue's row comes between the update and the insert.
        UpsertQueue = $"""
            UPDATE {s}.queues SET is_paused = @is_paused, concurrency_limit = @concurrency_limit WHERE name = @name;
            IF @@ROWCOUNT = 0
                INSERT INTO {s}.queues (name, is_paused, concurrency_limit) VALUES (@name, @is_paused, @concurrency_limit);
            """;

        DeleteQueue = $"DELETE FROM {s}.queues WHERE name = @name";

        SetMaintenance = $"UPDATE {s}.store_state SET maintenance_on = @maintenance_on WHERE maintenance_on <> @maintenance_on";

        // Queue names are in the binary collation, so they come back in ordinal order.
        GetProcessingControls = $"""
            SELECT maintenance_on FROM {s}.store_state;
            SELECT name, is_paused, concurrency_limit FROM {s}.queues ORDER BY name;
            """;

        // The primary key has no namespace: an entry another namespace holds for the same job id is not added again. The
        // range is locked as it is read, so two adds of one entry take turns and the second adds nothing. SQL Server
        // compares text padded with trailing spaces, so the lengths are compared too: values that differ only in trailing
        // spaces are entries of their own.
        AddIndexEntry = $"""
            INSERT INTO {s}.job_index (index_name, value, job_id, namespace)
            SELECT @index_name, @value, @job_id, @namespace
            WHERE NOT EXISTS (
                SELECT 1 FROM {s}.job_index WITH (UPDLOCK, HOLDLOCK)
                WHERE {Entry(string.Empty, "@index_name", "@value")} AND {Exact("job_id", "@job_id")})
            """;

        // One batch, in a transaction, so the check of the job's state, lease and tags and the write are one atomic step.
        // The row is locked first, which reads its latest committed version, and two adds to one job take turns, so neither
        // passes the limit. No row back when the attempt does not hold the job; otherwise whether it already carried the
        // tag and whether this call added it, neither meaning it was full.
        AddJobTag = $"""
            DECLARE @tags nvarchar(max), @held bit = 0, @had bit = 0, @added bit = 0;
            BEGIN TRY
                SELECT @tags = j.tags, @held = 1
                FROM {s}.jobs AS j WITH (UPDLOCK, ROWLOCK)
                WHERE j.id = @id AND j.namespace = @namespace AND j.state = {processing} AND {Exact("j.lease_token", "@lease_token")};

                IF @held = 1
                BEGIN
                    IF EXISTS (SELECT 1 FROM OPENJSON(@tags) AS t WHERE {Exact($"CAST(t.value AS nvarchar({NewJob.MaxTagLength})) COLLATE {Binary}", "@tag")})
                        SET @had = 1;
                    ELSE IF (SELECT COUNT(*) FROM OPENJSON(@tags)) < {NewJob.MaxTagCount}
                    BEGIN
                        UPDATE {s}.jobs SET tags = JSON_MODIFY(tags, 'append $', @tag) WHERE id = @id;
                        SET @added = 1;
                        INSERT INTO {s}.job_index (index_name, value, job_id, namespace)
                        SELECT N'{IJobIndex.TagIndex}', @tag, {IdText("@id")}, @namespace
                        WHERE NOT EXISTS (
                            SELECT 1 FROM {s}.job_index AS x
                            WHERE {Entry("x.", _tagIndex, "@tag")} AND x.job_id = {IdText("@id")});
                    END
                END
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            IF @held = 1
                SELECT @had, @added;
            """;

        RemoveIndexEntry = $"""
            DELETE FROM {s}.job_index
            WHERE {Entry(string.Empty, "@index_name", "@value")} AND {Exact("job_id", "@job_id")} AND namespace = @namespace
            """;

        // Ids in the binary collation are in ordinal order. The entries are read passing over locked ones, as the
        // entries of a job an application's open transaction created would otherwise hold the read until it commits;
        // an entry a store write is adding or removing at that moment is passed over too.
        QueryIndex = $"""
            SELECT TOP (@size) job_id
            FROM {s}.job_index WITH (READPAST)
            WHERE {Entry(string.Empty, "@index_name", "@value")} AND (@after IS NULL OR job_id > @after)
                AND namespace = @namespace
            ORDER BY job_id
            """;

        // Read as QueryIndex is.
        CountIndex = $"""
            SELECT COUNT_BIG(*) FROM {s}.job_index WITH (READPAST)
            WHERE {Entry(string.Empty, "@index_name", "@value")} AND namespace = @namespace
            """;

        GetThrottle = $"SELECT concurrency_key_max, rate_limit, window_ticks, sliding FROM {s}.throttles WHERE [key] = @key";

        // Run under the controls lock, so no other write of the key's row comes between the update and the insert.
        UpsertThrottle = $"""
            UPDATE {s}.throttles
            SET concurrency_key_max = @concurrency_key_max, rate_limit = @rate_limit, window_ticks = @window_ticks, sliding = @sliding
            WHERE [key] = @key;
            IF @@ROWCOUNT = 0
                INSERT INTO {s}.throttles ([key], concurrency_key_max, rate_limit, window_ticks, sliding)
                VALUES (@key, @concurrency_key_max, @rate_limit, @window_ticks, @sliding);
            """;

        DeleteThrottle = $"DELETE FROM {s}.throttles WHERE [key] = @key";

        DeleteThrottleStarts = $"DELETE FROM {s}.throttle_starts WHERE [key] = @key";

        // Keys are in the binary collation, so they come back in ordinal order.
        GetThrottles = $"SELECT [key], concurrency_key_max, rate_limit, window_ticks, sliding FROM {s}.throttles ORDER BY [key]";

        var succeeded = Number(JobState.Succeeded);
        var deadLettered = Number(JobState.DeadLettered);
        var cancelled = Number(JobState.Cancelled);
        var awaiting = Number(JobState.Awaiting);
        var finished = string.Join(", ", succeeded, deadLettered, cancelled);
        var cancellable = string.Join(", ", scheduled, enqueued, awaiting, failed, Number(JobState.Unroutable));
        var onSuccess = Number(ContinuationCondition.OnSuccess);
        var onFailure = Number(ContinuationCondition.OnFailure);
        var batchConditions = string.Join(", ", Number(ContinuationCondition.OnBatchSucceeded), Number(ContinuationCondition.OnBatchCompleted));
        var batchOpen = Number(BatchState.Open);
        var batchSucceeded = Number(BatchState.Succeeded);
        var batchCompleted = Number(BatchState.Completed);

        // Draws one range of the enqueue order sequence for the rows a statement enqueues, in the order their positions
        // (from 1) give: NEXT VALUE FOR cannot be used in the CASE that decides which rows are enqueued.
        string DrawEnqueueOrders(string count, string range, string first) => $"""
            IF {count} > 0
                    BEGIN
                        EXEC sp_sequence_get_range @sequence_name = N'{s}.enqueue_order', @range_size = {count},
                            @range_first_value = {range} OUTPUT;
                        SET {first} = CAST({range} AS bigint);
                    END
            """;

        // Records the outcome of each occurrence's job that the source table moved into a finished state, replacing the
        // name's last one; of two jobs of one name in the same batch, the later occurrence's. The source, a table variable,
        // has the jobs' id, state and occurrence_id. Outcomes are kept by name, unique across the store, so a name's outcome
        // moves to the namespace that records the latest one; but not while another namespace holds the name, whose
        // outcome a late job of an occurrence the writing namespace created before it removed the name must not replace.
        // The rows are locked as they are read, so two writes of one name take turns between the update and the insert.
        // Every table is sought by its key: a plan made while the tables were small scans them, and under HOLDLOCK a scan
        // locks every name's range for the rest of the transaction, so a node stalled in this write would hold up the
        // outcome of every other recurring job.
        string RecordOutcomes(string source) => $"""
            DECLARE @outcomes TABLE (
                        name nvarchar(200) COLLATE {Binary} NOT NULL PRIMARY KEY, kind int NOT NULL, occurrence_id bigint NOT NULL,
                        scheduled_for datetime2(7) NOT NULL, job_id bigint NOT NULL);
                    IF EXISTS (SELECT 1 FROM {source} AS m WHERE m.occurrence_id IS NOT NULL)
                    BEGIN
                        INSERT INTO @outcomes (name, kind, occurrence_id, scheduled_for, job_id)
                        SELECT x.name, x.kind, x.occurrence_id, x.scheduled_for, x.job_id
                        FROM (
                            SELECT o.name,
                                CASE m.state WHEN {succeeded} THEN {Number(RecurringJobOutcomeKind.Succeeded)}
                                    WHEN {deadLettered} THEN {Number(RecurringJobOutcomeKind.DeadLettered)}
                                    ELSE {Number(RecurringJobOutcomeKind.Cancelled)} END AS kind,
                                o.id AS occurrence_id, o.scheduled_for, m.id AS job_id,
                                ROW_NUMBER() OVER (PARTITION BY o.name ORDER BY o.id DESC) AS position
                            FROM {source} AS m
                            JOIN {s}.recurring_occurrences AS o WITH (FORCESEEK) ON o.id = m.occurrence_id AND o.namespace = @namespace
                            WHERE m.state IN ({finished})
                        ) AS x
                        WHERE x.position = 1;

                        UPDATE r
                        SET kind = n.kind, occurrence_id = n.occurrence_id, scheduled_for = n.scheduled_for, job_id = n.job_id,
                            skip_reason = NULL, at = @now, namespace = @namespace
                        FROM {s}.recurring_outcomes AS r WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
                        JOIN @outcomes AS n ON n.name = r.name
                        WHERE NOT EXISTS (
                            SELECT 1 FROM {s}.recurring_jobs AS holder WITH (FORCESEEK) WHERE holder.name = n.name AND holder.namespace <> @namespace);

                        INSERT INTO {s}.recurring_outcomes (name, kind, occurrence_id, scheduled_for, job_id, skip_reason, at, namespace)
                        SELECT n.name, n.kind, n.occurrence_id, n.scheduled_for, n.job_id, NULL, @now, @namespace
                        FROM @outcomes AS n
                        WHERE NOT EXISTS (SELECT 1 FROM {s}.recurring_outcomes AS r WITH (UPDLOCK, HOLDLOCK, FORCESEEK) WHERE r.name = n.name);
                    END
            """;

        // Locks the recurring job of the occurrence whose job @id is, when it is one, before a run's outcome write touches the
        // job, held to the end of the transaction. RecordOutcomes reads that row once the job is locked, and a trigger
        // locks the row before it locks the jobs of the name's open occurrences: read after the job, the two took the
        // locks in opposite orders, and SQL Server ended one as a deadlock's victim. The occurrence's name never changes,
        // so the job and the occurrence are read without a lock. With no recurring job of the name, the range lock keeps
        // one from being added until the write ends, which is what RecordOutcomes' read of the holder decides by. The read
        // is sought: a scan, as a plan made on a small table is, would range-lock every recurring job until the write ends.
        string LockOutcomeHolder() => $"""
            DECLARE @holder_name nvarchar(200);
                    SELECT @holder_name = o.name
                    FROM {s}.jobs AS j WITH (FORCESEEK)
                    JOIN {s}.recurring_occurrences AS o WITH (FORCESEEK) ON o.id = j.occurrence_id
                    WHERE j.id = @id AND j.namespace = @namespace AND j.occurrence_id IS NOT NULL;
                    IF @holder_name IS NOT NULL
                        SELECT @holder_name = r.name FROM {s}.recurring_jobs AS r WITH (HOLDLOCK, ROWLOCK, FORCESEEK) WHERE r.name = @holder_name;
            """;

        // Resolves the awaiting continuations of the jobs the table @ids names by each one's current state, so running it
        // again, or for a job that is not finished, changes nothing. A continuation it cancels takes its own awaiting
        // continuations with it, all the way down. It runs after the write that finished the jobs, as a statement of its
        // own: with READ_COMMITTED_SNAPSHOT on, its version is read after that write locked the jobs, so a continuation
        // added under a shared lock of a parent (LockContinuationParent) has committed by then and is seen; with it off,
        // the read waits for any add still open. The continuations are then locked, which reads their latest committed
        // state, and only those still awaiting move; SQL Server takes the locks of one statement in no set order, so two
        // cascades through one chain can deadlock, and the store runs the write again. Its one result: the jobs moved, in
        // the order of their depth below the finished jobs, then id. Here, in MoveBatches and in CancelOrphans, each
        // table joined to a table variable is sought (FORCESEEK): a plan made while the jobs table was small, as a node's
        // first plans are, scans it, and with READ_COMMITTED_SNAPSHOT off a scan waits for every row another transaction
        // holds, so one node stalled inside a write would hold up every other node's write that reaches this point.
        string Resolve() => $"""
            DECLARE @resolved TABLE (id bigint NOT NULL PRIMARY KEY, to_state int NOT NULL, reason int NOT NULL, depth int NOT NULL);
                    DECLARE @resolve_locked TABLE (id bigint NOT NULL PRIMARY KEY, position bigint NULL);
                    DECLARE @resolve_count int, @resolve_range sql_variant, @resolve_first bigint;
                    WITH parents AS (
                        SELECT p.id, p.state
                        FROM {s}.jobs AS p WITH (FORCESEEK)
                        JOIN @ids AS i ON i.id = p.id
                        WHERE p.namespace = @namespace AND p.state IN ({finished})
                    ), resolved AS (
                        SELECT c.id,
                            CASE WHEN p.state = {cancelled} OR (p.state = {succeeded} AND c.continuation_condition = {onFailure})
                                THEN {cancelled} ELSE {enqueued} END AS to_state,
                            CASE WHEN p.state = {cancelled} THEN {Number(JobTransitionReason.ParentCancelled)}
                                WHEN p.state = {deadLettered} THEN {Number(JobTransitionReason.ParentDeadLettered)}
                                WHEN c.continuation_condition = {onFailure} THEN {Number(JobTransitionReason.ConditionNotMet)}
                                ELSE {Number(JobTransitionReason.ParentSucceeded)} END AS reason,
                            1 AS depth
                        FROM parents AS p
                        JOIN {s}.jobs AS c WITH (FORCESEEK) ON c.parent_id = {IdText("p.id")}
                        WHERE c.state = {awaiting} AND c.continuation_condition IS NOT NULL AND c.namespace = @namespace
                            AND NOT (p.state = {deadLettered} AND c.continuation_condition = {onSuccess})
                        UNION ALL
                        SELECT c.id, {cancelled}, {Number(JobTransitionReason.ParentCancelled)}, r.depth + 1
                        FROM resolved AS r
                        JOIN {s}.jobs AS c WITH (FORCESEEK) ON c.parent_id = {IdText("r.id")}
                        WHERE r.to_state = {cancelled} AND c.state = {awaiting} AND c.continuation_condition IS NOT NULL
                            AND c.namespace = @namespace
                    )
                    INSERT INTO @resolved (id, to_state, reason, depth)
                    SELECT id, to_state, reason, depth FROM resolved
                    OPTION (MAXRECURSION 0);

                    INSERT INTO @resolve_locked (id, position)
                    SELECT j.id, CASE WHEN r.to_state = {enqueued} THEN ROW_NUMBER() OVER (
                        PARTITION BY CASE WHEN r.to_state = {enqueued} THEN 0 ELSE 1 END ORDER BY r.depth, j.id) END
                    FROM {s}.jobs AS j WITH (UPDLOCK, ROWLOCK, FORCESEEK)
                    JOIN @resolved AS r ON r.id = j.id
                    WHERE j.state = {awaiting};

                    SELECT @resolve_count = COUNT(l.position) FROM @resolve_locked AS l;
                    {DrawEnqueueOrders("@resolve_count", "@resolve_range", "@resolve_first")}

                    UPDATE j
                    SET state = r.to_state,
                        enqueued_at = CASE WHEN r.to_state = {enqueued} THEN @now ELSE j.enqueued_at END,
                        enqueue_order = CASE WHEN r.to_state = {enqueued} THEN @resolve_first + l.position - 1 ELSE j.enqueue_order END
                    FROM {s}.jobs AS j WITH (FORCESEEK)
                    JOIN @resolve_locked AS l ON l.id = j.id
                    JOIN @resolved AS r ON r.id = l.id;

                    INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                    SELECT r.id, {awaiting}, r.to_state, @now, @node, r.reason
                    FROM @resolve_locked AS l
                    JOIN @resolved AS r ON r.id = l.id;

                    SELECT {JobColumns("j")}
                    FROM @resolve_locked AS l
                    JOIN @resolved AS r ON r.id = l.id
                    JOIN {s}.jobs AS j WITH (FORCESEEK) ON j.id = l.id
                    ORDER BY r.depth, j.id;
            """;

        // Locks the batch of the job @id, when it is a member, before the job itself, for a write that finishes the job
        // and then moves the batch (MoveBatches): two members of one batch finishing at once then take turns from the
        // start, and neither holds its member's row while it waits for the batch whose holder must read that row to
        // decide. A job's batch never changes, so it is read without a lock.
        string LockMemberBatch() => $"""
            DECLARE @member_batch bigint;
                    SELECT @member_batch = j.batch_id
                    FROM {s}.jobs AS j
                    WHERE j.id = @id AND j.namespace = @namespace AND j.batch_id IS NOT NULL AND j.continuation_condition IS NULL;
                    IF @member_batch IS NOT NULL
                        SELECT @member_batch = b.id FROM {s}.batches AS b WITH (UPDLOCK, ROWLOCK) WHERE b.id = @member_batch AND b.state <> {batchSucceeded};
            """;

        // Moves each batch the table @batch_targets names by its stored members, as BatchRules.Evaluate decides, and
        // enqueues the awaiting batch continuations its new state releases, as BatchRules.Release decides. The batches
        // are locked first, a succeeded one, which is final, excepted; so two members finishing at once on two nodes take
        // turns, and the second decides by a read that follows the first's commit. Run after the write that moved the
        // member and the resolution of its continuations: a cancel, a delete or a lease recovery locks the member, its
        // continuations, its batch, the batch's continuations, in that order, while a member's own finish has locked its
        // batch before the member (LockMemberBatch). With READ_COMMITTED_SNAPSHOT off, deciding reads the members' rows
        // and waits for one another write holds; two finishes of one batch's members never do, as the second waits for
        // the batch before it touches its member, but a cancel, delete or lease recovery of a member may hold it while it
        // waits for the batch in turn, and SQL Server then ends one of them as a deadlock's victim, and the store runs that
        // write again. A batch with an unfinished member costs one probe of the members' index; only a batch none of whose
        // stored members is dead-lettered or cancelled has its succeeded members counted, to tell a deleted member. The
        // update moves a batch only from the state it was decided from. Its one result: a row per batch moved, with each
        // continuation it released, or nulls for none.
        string MoveBatches() => $"""
            DECLARE @batch_locked TABLE (id bigint NOT NULL PRIMARY KEY);
                    DECLARE @batch_decided TABLE (id bigint NOT NULL PRIMARY KEY, from_state int NOT NULL, to_state int NULL);
                    DECLARE @batch_moved TABLE (id bigint NOT NULL PRIMARY KEY, state int NOT NULL);
                    DECLARE @batch_released TABLE (id bigint NOT NULL PRIMARY KEY, batch_id bigint NOT NULL, reason int NOT NULL, position bigint NOT NULL);
                    DECLARE @batch_count int, @batch_range sql_variant, @batch_first bigint;

                    INSERT INTO @batch_locked (id)
                    SELECT b.id
                    FROM {s}.batches AS b WITH (UPDLOCK, ROWLOCK, FORCESEEK)
                    JOIN @batch_targets AS t ON t.id = b.id
                    WHERE b.namespace = @namespace AND b.state <> {batchSucceeded};

                    INSERT INTO @batch_decided (id, from_state, to_state)
                    SELECT b.id, b.state,
                        CASE
                            WHEN EXISTS (
                                SELECT 1 FROM {s}.jobs AS m WITH (FORCESEEK)
                                WHERE m.batch_id = b.id AND m.batch_id IS NOT NULL AND m.continuation_condition IS NULL AND m.state IN ({active}))
                                THEN NULL
                            WHEN EXISTS (
                                SELECT 1 FROM {s}.jobs AS m WITH (FORCESEEK)
                                WHERE m.batch_id = b.id AND m.batch_id IS NOT NULL AND m.continuation_condition IS NULL
                                    AND m.state IN ({deadLettered}, {cancelled}))
                                THEN CASE WHEN b.state = {batchOpen} THEN {batchCompleted} END
                            WHEN (
                                SELECT COUNT(*) FROM {s}.jobs AS m WITH (FORCESEEK)
                                WHERE m.batch_id = b.id AND m.batch_id IS NOT NULL AND m.continuation_condition IS NULL AND m.state = {succeeded}
                            ) = b.member_count
                                THEN {batchSucceeded}
                            WHEN b.state = {batchOpen} THEN {batchCompleted}
                        END
                    FROM {s}.batches AS b WITH (FORCESEEK)
                    JOIN @batch_locked AS l ON l.id = b.id;

                    UPDATE b
                    SET state = d.to_state
                    OUTPUT inserted.id, inserted.state INTO @batch_moved (id, state)
                    FROM {s}.batches AS b WITH (FORCESEEK)
                    JOIN @batch_decided AS d ON d.id = b.id
                    WHERE d.to_state IS NOT NULL AND b.state = d.from_state;

                    INSERT INTO @batch_released (id, batch_id, reason, position)
                    SELECT c.id, c.batch_id,
                        CASE WHEN m.state = {batchSucceeded} THEN {Number(JobTransitionReason.BatchSucceeded)}
                            ELSE {Number(JobTransitionReason.BatchCompleted)} END,
                        ROW_NUMBER() OVER (ORDER BY m.id, c.id)
                    FROM {s}.jobs AS c WITH (UPDLOCK, ROWLOCK, FORCESEEK)
                    JOIN @batch_moved AS m ON c.batch_id = m.id
                    WHERE c.batch_id IS NOT NULL AND c.state = {awaiting} AND c.continuation_condition IN ({batchConditions})
                        AND (m.state = {batchSucceeded} OR c.continuation_condition = {Number(ContinuationCondition.OnBatchCompleted)});
                    SET @batch_count = @@ROWCOUNT;
                    {DrawEnqueueOrders("@batch_count", "@batch_range", "@batch_first")}

                    UPDATE c
                    SET state = {enqueued}, enqueued_at = @now, enqueue_order = @batch_first + r.position - 1
                    FROM {s}.jobs AS c WITH (FORCESEEK)
                    JOIN @batch_released AS r ON r.id = c.id;

                    INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                    SELECT r.id, {awaiting}, {enqueued}, @now, @node, r.reason FROM @batch_released AS r;

                    SELECT {BatchColumns("b")}, {JobColumns("c")}
                    FROM @batch_moved AS m
                    JOIN {s}.batches AS b WITH (FORCESEEK) ON b.id = m.id
                    LEFT JOIN @batch_released AS r ON r.batch_id = m.id
                    LEFT JOIN {s}.jobs AS c WITH (FORCESEEK) ON c.id = r.id
                    ORDER BY m.id, r.id;
            """;

        // What a write that finishes the jobs @ids names resolves in the same transaction: their continuations, then,
        // for members, their batches. Two results: the continuations moved, then the batches moved.
        string Resolution() => $"""
            {Resolve()}

                    DECLARE @batch_targets TABLE (id bigint NOT NULL PRIMARY KEY);
                    INSERT INTO @batch_targets (id)
                    SELECT DISTINCT j.batch_id
                    FROM {s}.jobs AS j WITH (FORCESEEK)
                    JOIN @ids AS i ON i.id = j.id
                    WHERE j.namespace = @namespace AND j.batch_id IS NOT NULL AND j.continuation_condition IS NULL
                        AND j.state IN ({finished});

                    {MoveBatches()}
            """;

        // Cancels the awaiting continuations of the jobs the table @parent_ids names and of the batches @orphan_batches
        // names that are no longer stored, run after the write that removed them in the same transaction; one still
        // stored, such as a processing job a delete left, keeps its continuations. A job's continuations get reason
        // ParentRemoved and a batch's BatchRemoved; those below them go with them, with ParentCancelled, all the way down,
        // as Resolve cancels. The removing write locked every root first (a removed job, or for a batch its awaiting
        // continuations), and an add locks the root of its chain, so this read sees every continuation added before.
        // Each row carries the job or batch whose removal reached it. Its one result: the jobs cancelled, by depth, then
        // id, each with its reason, depth, and the store id of the removed job or batch.
        string CancelOrphans() => $"""
            DECLARE @orphans TABLE (
                        id bigint NOT NULL PRIMARY KEY, reason int NOT NULL, root_job bigint NULL, root_batch bigint NULL, depth int NOT NULL);
                    DECLARE @orphans_cancelled TABLE (id bigint NOT NULL PRIMARY KEY);
                    WITH roots AS (
                        SELECT c.id, {Number(JobTransitionReason.ParentRemoved)} AS reason, r.id AS root_job, CAST(NULL AS bigint) AS root_batch
                        FROM @parent_ids AS r
                        JOIN {s}.jobs AS c WITH (FORCESEEK) ON c.parent_id = {IdText("r.id")}
                        WHERE NOT EXISTS (SELECT 1 FROM {s}.jobs AS p WITH (FORCESEEK) WHERE p.id = r.id AND p.namespace = @namespace)
                            AND c.state = {awaiting} AND c.continuation_condition IS NOT NULL AND c.namespace = @namespace
                        UNION ALL
                        SELECT c.id, {Number(JobTransitionReason.BatchRemoved)}, CAST(NULL AS bigint), c.batch_id
                        FROM @orphan_batches AS r
                        JOIN {s}.jobs AS c WITH (FORCESEEK) ON c.batch_id = r.id
                        WHERE NOT EXISTS (SELECT 1 FROM {s}.batches AS b WITH (FORCESEEK) WHERE b.id = r.id AND b.namespace = @namespace)
                            AND c.batch_id IS NOT NULL AND c.state = {awaiting} AND c.continuation_condition IN ({batchConditions})
                            AND c.namespace = @namespace
                    ), orphans AS (
                        SELECT o.id, o.reason, o.root_job, o.root_batch, 1 AS depth FROM roots AS o
                        UNION ALL
                        SELECT c.id, {Number(JobTransitionReason.ParentCancelled)}, o.root_job, o.root_batch, o.depth + 1
                        FROM orphans AS o
                        JOIN {s}.jobs AS c WITH (FORCESEEK) ON c.parent_id = {IdText("o.id")}
                        WHERE c.state = {awaiting} AND c.continuation_condition IS NOT NULL AND c.namespace = @namespace
                    )
                    INSERT INTO @orphans (id, reason, root_job, root_batch, depth)
                    SELECT id, reason, root_job, root_batch, depth FROM orphans
                    OPTION (MAXRECURSION 0);

                    UPDATE j
                    SET state = {cancelled}
                    OUTPUT inserted.id INTO @orphans_cancelled (id)
                    FROM {s}.jobs AS j WITH (ROWLOCK, FORCESEEK)
                    JOIN @orphans AS o ON o.id = j.id
                    WHERE j.state = {awaiting};

                    INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                    SELECT o.id, {awaiting}, {cancelled}, @now, @node, o.reason
                    FROM @orphans_cancelled AS c
                    JOIN @orphans AS o ON o.id = c.id;

                    SELECT {JobColumns("j")}, o.reason, o.depth, o.root_job, o.root_batch
                    FROM @orphans_cancelled AS c
                    JOIN @orphans AS o ON o.id = c.id
                    JOIN {s}.jobs AS j WITH (FORCESEEK) ON j.id = c.id
                    ORDER BY o.depth, j.id;
            """;

        // The result is written only with one, so a success without a result leaves the stored one: only a requeue,
        // which clears it, lets a job succeed again. Three results: the job's id when it was marked, then the resolution.
        string MarkSucceeded(string result) => $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @done TABLE (id bigint NOT NULL PRIMARY KEY, state int NOT NULL, occurrence_id bigint NULL);
            DECLARE @ids TABLE (id bigint NOT NULL PRIMARY KEY);
            BEGIN TRY
                {LockMemberBatch()}
                {LockOutcomeHolder()}

                UPDATE {s}.jobs
                SET state = {succeeded}, parameters = COALESCE(@parameters, parameters),
                    lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL{result}
                OUTPUT inserted.id, inserted.state, inserted.occurrence_id INTO @done (id, state, occurrence_id)
                WHERE id = @id AND namespace = @namespace AND state = {processing} AND {Exact("lease_token", "@lease_token")};

                {RecordOutcomes("@done")}

                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT d.id, {processing}, {succeeded}, @now, @node, {Number(JobTransitionReason.Succeeded)} FROM @done AS d;

                SELECT d.id FROM @done AS d;

                INSERT INTO @ids (id) VALUES (@id);
                {Resolution()}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        MarkJobSucceeded = MarkSucceeded(string.Empty);

        MarkJobSucceededWithResult = MarkSucceeded(", result = @result, result_size = @result_size");

        // One row for a job, with nulls when it has no result; none for an unknown id. Read as GetJob is.
        GetJobResult = IfCommitted($"SELECT result, result_size FROM {s}.jobs WHERE id = @id AND namespace = @namespace");

        // Three results: one row always, whether retryAt fits and the job's id when it was marked; then the resolution.
        MarkJobFailed = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @now_ticks bigint = {Ticks("@now")};
            DECLARE @fits bit = CASE WHEN @retry_delay IS NULL OR @retry_delay <= {MaxTicks} - @now_ticks THEN 1 ELSE 0 END;
            DECLARE @retry_at datetime2(7) = CASE WHEN @fits = 1 AND @retry_delay IS NOT NULL THEN {FromTicks("@now_ticks + @retry_delay")} END;
            DECLARE @done TABLE (id bigint NOT NULL PRIMARY KEY, state int NOT NULL, occurrence_id bigint NULL, attempt int NOT NULL);
            DECLARE @ids TABLE (id bigint NOT NULL PRIMARY KEY);
            BEGIN TRY
                {LockMemberBatch()}
                {LockOutcomeHolder()}

                UPDATE {s}.jobs
                SET state = CASE WHEN @retry_delay IS NULL THEN {deadLettered} ELSE {failed} END,
                    retry_at = @retry_at,
                    parameters = COALESCE(@parameters, parameters),
                    lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL
                OUTPUT inserted.id, inserted.state, inserted.occurrence_id, inserted.attempt INTO @done (id, state, occurrence_id, attempt)
                WHERE id = @id AND namespace = @namespace AND state = {processing} AND {Exact("lease_token", "@lease_token")} AND @fits = 1
                    AND NOT (cancel_requested = 1 AND (@retry_delay IS NOT NULL OR @reason = {Number(JobTransitionReason.Timeout)}));

                {RecordOutcomes("@done")}

                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason, exception_type, message, stack_trace, attempt)
                SELECT d.id, {processing}, d.state, @now, @node, @reason, @exception_type, @message, @stack_trace, d.attempt FROM @done AS d;

                SELECT @fits, (SELECT d.id FROM @done AS d);

                INSERT INTO @ids (id) VALUES (@id);
                {Resolution()}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        // The expired leases are locked as they are read, skipping any row another session holds, such as a job getting a
        // continuation, which is left for a later call. The jobs enqueued again draw their enqueue orders as one range, in
        // the order the leases expired. The jobs found are then sought by id: a plan made while the table was small scans
        // it, and would wait on a job another node holds, such as one stalled inside its success. Three results: the jobs
        // moved, in that order; then the resolution of those dead-lettered or cancelled.
        RecoverExpiredLeases = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @expired TABLE (
                id bigint NOT NULL PRIMARY KEY, lease_expires_at datetime2(7) NOT NULL, state int NOT NULL, occurrence_id bigint NULL,
                position bigint NULL);
            DECLARE @ids TABLE (id bigint NOT NULL PRIMARY KEY);
            DECLARE @recover_count int, @recover_range sql_variant, @recover_first bigint;
            BEGIN TRY
                INSERT INTO @expired (id, lease_expires_at, state, occurrence_id, position)
                SELECT e.id, e.lease_expires_at, e.to_state, e.occurrence_id,
                    CASE WHEN e.to_state = {enqueued} THEN ROW_NUMBER() OVER (
                        PARTITION BY CASE WHEN e.to_state = {enqueued} THEN 0 ELSE 1 END ORDER BY e.lease_expires_at, e.id) END
                FROM (
                    SELECT TOP (@max_count) j.id, j.lease_expires_at, j.occurrence_id,
                        CASE WHEN j.attempt >= j.max_attempts THEN {deadLettered}
                            WHEN j.cancel_requested = 1 THEN {cancelled}
                            ELSE {enqueued} END AS to_state
                    FROM {s}.jobs AS j WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE j.state = {processing} AND j.lease_expires_at < @now AND j.namespace = @namespace
                    ORDER BY j.lease_expires_at, j.id
                ) AS e;

                SELECT @recover_count = COUNT(e.position) FROM @expired AS e;
                {DrawEnqueueOrders("@recover_count", "@recover_range", "@recover_first")}

                UPDATE j
                SET state = e.state, lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL,
                    enqueued_at = CASE WHEN e.state = {enqueued} THEN @now ELSE j.enqueued_at END,
                    enqueue_order = CASE WHEN e.state = {enqueued} THEN @recover_first + e.position - 1 ELSE j.enqueue_order END
                FROM {s}.jobs AS j WITH (FORCESEEK)
                JOIN @expired AS e ON e.id = j.id;

                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT e.id, {processing}, e.state, @now, @node, {Number(JobTransitionReason.Interrupted)} FROM @expired AS e;

                {RecordOutcomes("@expired")}

                SELECT {JobColumns("j")}
                FROM @expired AS e
                JOIN {s}.jobs AS j WITH (FORCESEEK) ON j.id = e.id
                ORDER BY e.lease_expires_at, e.id;

                INSERT INTO @ids (id) SELECT e.id FROM @expired AS e WHERE e.state <> {enqueued};
                {Resolution()}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        // One row always: how many jobs were released, 0 or 1. The enqueue order is drawn before the update, which then
        // may not need it; a gap in the sequence changes no order.
        ReleaseJob = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @order bigint;
            DECLARE @released TABLE (id bigint NOT NULL PRIMARY KEY);
            BEGIN TRY
                SET @order = NEXT VALUE FOR {s}.enqueue_order;
                UPDATE {s}.jobs
                SET state = {enqueued}, attempt = attempt - 1, lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL,
                    enqueued_at = @now, enqueue_order = @order
                OUTPUT inserted.id INTO @released (id)
                WHERE id = @id AND namespace = @namespace AND state = {processing} AND {Exact("lease_token", "@lease_token")} AND cancel_requested = 0;

                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT r.id, {processing}, {enqueued}, @now, @node, {Number(JobTransitionReason.Shutdown)} FROM @released AS r;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT COUNT(*) FROM @released;
            """;

        // The row is locked first, so a claim, promotion or recovery of the job either commits before and is seen, or
        // waits; the lock reads its latest committed version. One update either cancels the job or records the request;
        // an unchanged job is returned as the lock read it. With @only_state, a job in any other state is left as it is,
        // as a superseding start cancels only a job still Unroutable. Three results: no row for no such job, or one with
        // whether it changed, the job and the state it was in; then the resolution.
        CancelJob = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @found bit = 0, @from_state int, @was_requested bit, @changed bit = 0;
            DECLARE @done TABLE (id bigint NOT NULL PRIMARY KEY, state int NOT NULL, occurrence_id bigint NULL);
            DECLARE @ids TABLE (id bigint NOT NULL PRIMARY KEY);
            BEGIN TRY
                SELECT @found = 1, @from_state = j.state, @was_requested = j.cancel_requested
                FROM {s}.jobs AS j WITH (UPDLOCK, ROWLOCK)
                WHERE j.id = @id AND j.namespace = @namespace;

                IF @found = 1 AND (@only_state IS NULL OR @from_state = @only_state)
                    AND (@from_state IN ({cancellable}) OR (@from_state = {processing} AND @was_requested = 0))
                BEGIN
                    UPDATE {s}.jobs
                    SET state = CASE WHEN @from_state = {processing} THEN {processing} ELSE {cancelled} END,
                        cancel_requested = CASE WHEN @from_state = {processing} THEN 1 ELSE cancel_requested END,
                        retry_at = CASE WHEN @from_state = {processing} THEN retry_at END
                    OUTPUT inserted.id, inserted.state, inserted.occurrence_id INTO @done (id, state, occurrence_id)
                    WHERE id = @id;
                    SET @changed = 1;

                    INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                    SELECT d.id, @from_state, {cancelled}, @now, @node, @reason FROM @done AS d WHERE @from_state <> {processing};
                END

                {RecordOutcomes("@done")}

                SELECT @changed, {JobColumns("j")}, @from_state
                FROM {s}.jobs AS j
                WHERE j.id = @id AND @found = 1;

                INSERT INTO @ids (id) VALUES (@id);
                {Resolution()}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        // A row another session holds, such as one whose cancellation is being requested, is passed over rather than
        // waited for, as PostgreSQL's snapshot would not wait; the node asks again at its next poll.
        GetCancellationRequests = $"""
            SELECT j.id FROM {s}.jobs AS j WITH (READPAST)
            WHERE j.state = {processing} AND j.lease_owner = @node AND j.cancel_requested = 1 AND j.namespace = @namespace
            ORDER BY j.id
            """;

        // Three results: the job's id when it was marked, then the resolution.
        MarkJobCancelled = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @done TABLE (id bigint NOT NULL PRIMARY KEY, state int NOT NULL, occurrence_id bigint NULL);
            DECLARE @ids TABLE (id bigint NOT NULL PRIMARY KEY);
            BEGIN TRY
                {LockMemberBatch()}
                {LockOutcomeHolder()}

                UPDATE {s}.jobs
                SET state = {cancelled}, parameters = COALESCE(@parameters, parameters),
                    lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL
                OUTPUT inserted.id, inserted.state, inserted.occurrence_id INTO @done (id, state, occurrence_id)
                WHERE id = @id AND namespace = @namespace AND state = {processing} AND {Exact("lease_token", "@lease_token")} AND cancel_requested = 1;

                {RecordOutcomes("@done")}

                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason, exception_type, message, stack_trace)
                SELECT d.id, {processing}, {cancelled}, @now, @node, {Number(JobTransitionReason.Cancelled)}, @exception_type, @message, @stack_trace
                FROM @done AS d;

                SELECT d.id FROM @done AS d;

                INSERT INTO @ids (id) VALUES (@id);
                {Resolution()}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        RecordDetachment = $"""
            UPDATE {s}.job_transitions
            SET detachment = COALESCE(detachment, @detachment)
            WHERE job_id = @id AND reason = {Number(JobTransitionReason.Claimed)} AND {Exact("lease_token", "@lease_token")}
                AND EXISTS (SELECT 1 FROM {s}.jobs AS j WHERE j.id = @id AND j.namespace = @namespace)
            """;

        // Locked first, as CancelJob is, so a racing requeue, delete or cancel either commits before and is seen, or
        // waits. A job whose key another active job holds is refused with the holder's id. A holder this batch cannot
        // see yet makes the update fail on the unique index instead, and the caller runs the batch again. No row for no
        // such job; otherwise whether it was requeued, the job, the state it was in and the holder of its key.
        RequeueJob = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @found bit = 0, @from_state int, @unique_key nvarchar(200), @holder bigint, @requeued bit = 0, @order bigint;
            DECLARE @writing_job bit = 0;
            BEGIN TRY
                SELECT @found = 1, @from_state = j.state, @unique_key = j.unique_key
                FROM {s}.jobs AS j WITH (UPDLOCK, ROWLOCK)
                WHERE j.id = @id AND j.namespace = @namespace;

                IF @unique_key IS NOT NULL
                    SELECT TOP (1) @holder = h.id
                    FROM {s}.jobs AS h
                    WHERE h.unique_key = @unique_key AND h.unique_key IS NOT NULL AND h.namespace = @namespace
                        AND h.state IN ({active}) AND h.id <> @id;

                IF @found = 1 AND (@from_state = @required_state OR (@required_state IS NULL AND @from_state IN ({finished})))
                    AND @holder IS NULL
                BEGIN
                    SET @order = NEXT VALUE FOR {s}.enqueue_order;
                    SET @writing_job = 1;
                    UPDATE {s}.jobs
                    SET state = {enqueued}, attempt = 0, cancel_requested = 0, retry_at = NULL, result = NULL, result_size = NULL,
                        enqueued_at = @now, enqueue_order = @order
                    WHERE id = @id;
                    SET @writing_job = 0;

                    INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                    VALUES (@id, @from_state, {enqueued}, @now, @node, {Number(JobTransitionReason.Requeued)});
                    SET @requeued = 1;
                END
            END TRY
            BEGIN CATCH
                IF {_isLostKeyRace}
                    {ThrowLostKeyRace}
                THROW;
            END CATCH;
            SELECT @requeued, {JobColumns("j")}, @from_state, CASE WHEN @requeued = 1 THEN NULL ELSE @holder END
            FROM {s}.jobs AS j
            WHERE j.id = @id AND @found = 1;
            """;

        // A dead-lettered job's latest transition is the one into DeadLettered. Ids are compared as the 19-digit text
        // JobId holds, in the binary collation, which is their ordinal order. Rows another session holds are passed over
        // rather than waited for: with READ_COMMITTED_SNAPSHOT off, the scan would otherwise wait for every uncommitted
        // write of a job, an application's open create among them; a job being changed is leaving or entering
        // DeadLettered, and a later page sees where it ends up.
        string DeadLettered(string source, string position, string order) => $"""
            SELECT TOP (@size) j.id
            {source}
            CROSS APPLY (
                SELECT TOP (1) t.at FROM {s}.job_transitions AS t WHERE t.job_id = j.id ORDER BY t.id DESC
            ) AS latest
            WHERE {position}
                AND j.state = {deadLettered} AND j.namespace = @namespace
                AND (@names IS NULL OR j.name IN {JsonTexts("@names", NewJob.MaxNameLength)})
                AND (@queue IS NULL OR j.queue = @queue)
                AND (@from IS NULL OR latest.at >= @from)
                AND (@before IS NULL OR latest.at < @before)
            ORDER BY {order}
            """;

        // QueryDeadLetteredJobs for one tag, walked from the tag's index entries in id order, so a rare tag costs a few
        // entries and a common one stops at the page's end. Entries are passed over while another session holds them, as
        // QueryIndex does. The namespace is judged on the job alone: an entry's job is in the namespace that wrote it.
        QueryDeadLetteredJobsByTag = DeadLettered(
            $"FROM {s}.job_index AS x WITH (READPAST) JOIN {s}.jobs AS j WITH (READPAST) ON j.id = {StoreIdOf("x.job_id")}",
            $"{Entry("x.", _tagIndex, "@tag")} AND (@after IS NULL OR x.job_id > @after)",
            "x.job_id");

        // Locked first, so a claim either committed before and the job is refused as processing, or passes over the
        // locked row and finds it gone. History and log lines go with the job by their foreign keys; index entries are
        // removed by the job's id. Then the job's awaiting continuations are cancelled, and, for a member, its batch is
        // moved, as a member's finish moves it. Three results: the job as found, or no row; the continuations cancelled;
        // the batches moved.
        DeleteJob = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @found bit = 0, @state int, @batch_id bigint, @condition int, @removed bit = 0;
            DECLARE @parent_ids TABLE (id bigint NOT NULL PRIMARY KEY);
            DECLARE @orphan_batches TABLE (id bigint NOT NULL PRIMARY KEY);
            DECLARE @batch_targets TABLE (id bigint NOT NULL PRIMARY KEY);
            BEGIN TRY
                SELECT @found = 1, @state = j.state, @batch_id = j.batch_id, @condition = j.continuation_condition
                FROM {s}.jobs AS j WITH (UPDLOCK, ROWLOCK)
                WHERE j.id = @id AND j.namespace = @namespace;

                SELECT {JobColumns("j")} FROM {s}.jobs AS j WHERE j.id = @id AND @found = 1;

                IF @found = 1 AND @state <> {processing}
                BEGIN
                    DELETE FROM {s}.job_index WHERE job_id = @job_id AND namespace = @namespace;
                    DELETE FROM {s}.jobs WHERE id = @id;
                    SET @removed = 1;
                END

                INSERT INTO @parent_ids (id) VALUES (@id);
                {CancelOrphans()}

                IF @removed = 1 AND @batch_id IS NOT NULL AND @condition IS NULL
                    INSERT INTO @batch_targets (id) VALUES (@batch_id);
                {MoveBatches()}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        // The cutoff before which a job finished in each state has expired: the batch's time less the state's retention,
        // or the earliest time, before which nothing finished, for a retention longer than the time since then.
        var retentionCutoffs = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @now_ticks bigint = {Ticks("@now")};
            DECLARE @succeeded_before datetime2(7) = CASE WHEN @succeeded_retention < @now_ticks
                THEN {FromTicks("@now_ticks - @succeeded_retention")} ELSE {TickZero} END;
            DECLARE @cancelled_before datetime2(7) = CASE WHEN @cancelled_retention < @now_ticks
                THEN {FromTicks("@now_ticks - @cancelled_retention")} ELSE {TickZero} END;
            DECLARE @dead_lettered_before datetime2(7) = CASE WHEN @dead_lettered_retention < @now_ticks
                THEN {FromTicks("@now_ticks - @dead_lettered_retention")} ELSE {TickZero} END;
            """;

        // A job has been in its state since its latest transition, or since its creation when it has none. Always true or
        // false, never unknown, so NOT of it is the jobs that have not expired.
        string Expired(string alias) => $"""
            {alias}.state IN ({finished})
                            AND COALESCE(
                                (SELECT TOP (1) t.at FROM {s}.job_transitions AS t WITH (FORCESEEK) WHERE t.job_id = {alias}.id ORDER BY t.id DESC),
                                {alias}.created_at)
                            < CASE {alias}.state
                                WHEN {succeeded} THEN @succeeded_before
                                WHEN {cancelled} THEN @cancelled_before
                                ELSE @dead_lettered_before END
            """;

        // A member of a batch that is open or completed is kept, so the batch can still complete or succeed; removing the
        // batch takes it (RemoveBatches). A batch continuation is no member, and a job whose batch is gone is a member of
        // nothing.
        var releasedByBatch = $"""
            (j.batch_id IS NULL OR j.continuation_condition IS NOT NULL
                OR COALESCE((SELECT CASE WHEN b.state = {batchSucceeded} THEN 1 ELSE 0 END FROM {s}.batches AS b WITH (FORCESEEK) WHERE b.id = j.batch_id), 1) = 1)
            """;
        var expired = $"""
            {Expired("j")}
                            AND {releasedByBatch}
            """;

        // One state's expired jobs, oldest finished first: a walk of job_transitions_finished up to the state's cutoff,
        // keeping each transition that is its job's latest while the job is still in that state, which is when Expired
        // holds. The index's filter is repeated so the optimizer matches it. A row another session holds is passed over, as
        // its job is being written. The TOP applies after every filter, so the walk stops at @max_count jobs or at the
        // cutoff, passing over the transitions before it that give no job: other namespaces' (the index has no namespace),
        // earlier ones of jobs that have left the state since, and those of members kept for their batch. The latest
        // transition is the one with no later one: as an equality with a TOP (1), the optimizer expected one expired job
        // and sorted every transition before the cutoff.
        string ExpiredIn(string state, string before) => $"""
            SELECT TOP (@max_count) j.id, t.at, t.id AS transition_id
            FROM {s}.job_transitions AS t WITH (READPAST)
            JOIN {s}.jobs AS j WITH (READPAST) ON j.id = t.job_id
            WHERE t.to_state IN ({finished}) AND t.to_state = {state} AND t.at < {before}
                AND j.state = {state} AND j.namespace = @namespace
                AND NOT EXISTS (SELECT 1 FROM {s}.job_transitions AS l WITH (FORCESEEK) WHERE l.job_id = j.id AND l.id > t.id)
                AND {releasedByBatch}
            ORDER BY t.at, t.id
            """;

        // The expired jobs are found passing over rows another session holds, then locked, the read deciding again on
        // the latest committed version once each row is locked, so a job another session is writing is left for a later
        // call. Each state is walked on its own and the oldest of the three walks' jobs are taken. Each LOOP JOIN keeps a
        // probe per row where the optimizer, from its estimates, joined whole tables: the walk to the jobs (a hash join
        // once many have expired), the candidates to their locks and the removal to each job's log lines (merge joins
        // reading from the lowest id, as the candidates' ids lie across the table). No index is named, so it runs on a
        // schema from before job_transitions_finished, and the plan suits any cutoff, so it is cached. A job's
        // transitions, its batch and the rows the removal writes are sought by key, as a plan made while the tables were
        // small scans them and would wait on rows another node holds, such as a transition a stalled success wrote. Two
        // results: the jobs removed, in ascending id order, then the continuations their removal cancelled.
        RemoveExpiredJobs = $"""
            {retentionCutoffs}
            DECLARE @candidates TABLE (id bigint NOT NULL PRIMARY KEY);
            DECLARE @parent_ids TABLE (id bigint NOT NULL PRIMARY KEY);
            DECLARE @orphan_batches TABLE (id bigint NOT NULL PRIMARY KEY);
            BEGIN TRY
                INSERT INTO @candidates (id)
                SELECT TOP (@max_count) e.id
                FROM (
                    SELECT * FROM ({ExpiredIn(succeeded, "@succeeded_before")}) AS succeeded
                    UNION ALL
                    SELECT * FROM ({ExpiredIn(cancelled, "@cancelled_before")}) AS cancelled
                    UNION ALL
                    SELECT * FROM ({ExpiredIn(deadLettered, "@dead_lettered_before")}) AS dead_lettered
                ) AS e
                ORDER BY e.at, e.transition_id
                OPTION (LOOP JOIN);

                INSERT INTO @parent_ids (id)
                SELECT j.id
                FROM {s}.jobs AS j WITH (UPDLOCK, READPAST, ROWLOCK)
                JOIN @candidates AS c ON c.id = j.id
                WHERE j.namespace = @namespace AND {expired}
                OPTION (LOOP JOIN);

                SELECT {JobColumns("j")}
                FROM @parent_ids AS r
                JOIN {s}.jobs AS j WITH (FORCESEEK) ON j.id = r.id
                ORDER BY j.id;

                DELETE x
                FROM {s}.job_index AS x WITH (FORCESEEK)
                JOIN @parent_ids AS r ON x.job_id = {IdText("r.id")}
                WHERE x.namespace = @namespace;

                DELETE j
                FROM {s}.jobs AS j WITH (FORCESEEK)
                JOIN @parent_ids AS r ON r.id = j.id
                OPTION (LOOP JOIN);

                {CancelOrphans()}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        // Locks a job about to get a continuation with a shared lock held to the end of the transaction, with its
        // ancestors while they are awaiting continuations, up to and including the first that is not; a row deleted
        // meanwhile drops out. Every write that could resolve the new continuation, a finish or cancel of one of these
        // jobs, updates or locks that job's row first, so it waits for the add to commit and its resolution then sees the
        // new row. The rows are locked one at a time, root first, the order in which a cascade reaches them, so an add and
        // a cascade never wait on each other in a cycle: a statement locking several rows takes them in no set order.
        // Each row is read at its latest committed version once locked, so its state stays as read until the add ends.
        // One row: the job's locked state, or null when no job has the id.
        LockContinuationParent = $"""
            DECLARE @chain TABLE (id bigint NOT NULL PRIMARY KEY, depth int NOT NULL);
            DECLARE @depth int, @lock_id bigint, @lock_state int, @parent_state int;
            WITH chain AS (
                SELECT j.id, j.state, j.continuation_condition, j.parent_id, 0 AS depth
                FROM {s}.jobs AS j
                WHERE j.id = @id AND j.namespace = @namespace
                UNION ALL
                SELECT a.id, a.state, a.continuation_condition, a.parent_id, c.depth + 1
                FROM chain AS c
                JOIN {s}.jobs AS a
                    ON a.id = CASE WHEN c.state = {awaiting} AND c.continuation_condition IS NOT NULL THEN TRY_CAST(c.parent_id AS bigint) END
                WHERE a.id < c.id AND a.namespace = @namespace
            )
            INSERT INTO @chain (id, depth)
            SELECT id, depth FROM chain
            OPTION (MAXRECURSION 0);

            SET @depth = (SELECT MAX(c.depth) FROM @chain AS c);
            WHILE @depth >= 0
            BEGIN
                SET @lock_id = (SELECT c.id FROM @chain AS c WHERE c.depth = @depth);
                SET @lock_state = NULL;
                SELECT @lock_state = j.state FROM {s}.jobs AS j WITH (REPEATABLEREAD, ROWLOCK) WHERE j.id = @lock_id;
                IF @depth = 0
                    SET @parent_state = @lock_state;
                SET @depth = @depth - 1;
            END
            SELECT @parent_state;
            """;

        // Stores jobs with no time, each in the state its caller decided, a continuation's from its parent's, one after
        // another in the order given, unless an active job holds its key: an earlier job of the caller's transaction, such
        // as an earlier member of a batch, is a holder too. A job under the Error policy whose key is held stops the
        // batch. A job that continues another (continues, which the caller locked in its transaction) takes that job's
        // correlation id, and the one given only when that job has none. One row per job decided, in order: the job
        // created, or the holder, then the time the jobs are created at. A create of a key that this batch could not see
        // yet wins the unique index; the batch then rolls back to its savepoint, so the caller's transaction stays
        // usable, and answers one row of nulls, and the caller runs it again. The jobs are the JSON array @jobs, one
        // object per job. They are created at @at when given, as a batch's jobs are at the batch's time and a chain's
        // later steps at its first step's, PostgreSQL's now() being fixed for its transaction; at the time the statement
        // reads otherwise.
        StoreJobs = $"""
            DECLARE @now datetime2(7) = COALESCE(@at, SYSUTCDATETIME());
            DECLARE @input TABLE (
                ord int NOT NULL PRIMARY KEY,
                name nvarchar(200) COLLATE {Binary} NOT NULL,
                queue nvarchar(200) COLLATE {Binary} NOT NULL,
                priority int NOT NULL,
                payload nvarchar(max) NOT NULL,
                max_attempts int NOT NULL,
                retry_delay_ticks nvarchar(max) NOT NULL,
                timeout_ticks bigint NOT NULL,
                parent_id nvarchar(64) COLLATE {Binary} NULL,
                trace_parent nvarchar(max) NULL,
                trace_state nvarchar(512) NULL,
                unique_key nvarchar(200) COLLATE {Binary} NULL,
                rejects_duplicate bit NOT NULL,
                concurrency_key nvarchar(200) COLLATE {Binary} NULL,
                rate_limit_key nvarchar(200) COLLATE {Binary} NULL,
                long_running bit NOT NULL,
                tags nvarchar(max) NOT NULL,
                correlation_id nvarchar(128) COLLATE {Binary} NULL,
                parameters nvarchar(max) NOT NULL,
                state int NOT NULL,
                reason int NOT NULL,
                condition int NULL,
                continues bigint NULL);
            DECLARE @decided TABLE (ord int NOT NULL PRIMARY KEY, created bigint NULL, holder bigint NULL);
            DECLARE @ord int = 0, @holder bigint, @created bigint, @order bigint, @lost bit = 0, @refused bit = 0, @writing_job bit = 0;
            INSERT INTO @input
            SELECT CAST(a.[key] AS int) + 1, j.name, j.queue, j.priority, j.payload, j.max_attempts, j.retry_delay_ticks,
                j.timeout_ticks, j.parent_id, j.trace_parent, j.trace_state, j.unique_key, j.rejects_duplicate, j.concurrency_key,
                j.rate_limit_key, j.long_running, j.tags, j.correlation_id, j.parameters, j.state, j.reason, j.condition, j.continues
            FROM OPENJSON(@jobs) AS a
            CROSS APPLY OPENJSON(a.value) WITH (
                name nvarchar(200) '$.name',
                queue nvarchar(200) '$.queue',
                priority int '$.priority',
                payload nvarchar(max) '$.payload',
                max_attempts int '$.max_attempts',
                retry_delay_ticks nvarchar(max) '$.retry_delay_ticks' AS JSON,
                timeout_ticks bigint '$.timeout_ticks',
                parent_id nvarchar(64) '$.parent_id',
                trace_parent nvarchar(max) '$.trace_parent',
                trace_state nvarchar(512) '$.trace_state',
                unique_key nvarchar(200) '$.unique_key',
                rejects_duplicate bit '$.rejects_duplicate',
                concurrency_key nvarchar(200) '$.concurrency_key',
                rate_limit_key nvarchar(200) '$.rate_limit_key',
                long_running bit '$.long_running',
                tags nvarchar(max) '$.tags' AS JSON,
                correlation_id nvarchar(128) '$.correlation_id',
                parameters nvarchar(max) '$.parameters' AS JSON,
                state int '$.state',
                reason int '$.reason',
                condition int '$.condition',
                continues bigint '$.continues') AS j;
            SAVE TRANSACTION bellhop_store_jobs;
            BEGIN TRY
                WHILE @refused = 0
                BEGIN
                    SET @ord = (SELECT MIN(i.ord) FROM @input AS i WHERE i.ord > @ord);
                    IF @ord IS NULL
                        BREAK;

                    SELECT @holder = NULL, @created = NULL, @order = NULL;
                    SELECT TOP (1) @holder = j.id
                    FROM @input AS i
                    JOIN {s}.jobs AS j ON j.unique_key = i.unique_key
                    WHERE i.ord = @ord AND j.unique_key IS NOT NULL AND j.namespace = @namespace AND j.state IN ({active});

                    IF @holder IS NULL
                    BEGIN
                        IF (SELECT i.state FROM @input AS i WHERE i.ord = @ord) = {enqueued}
                            SET @order = NEXT VALUE FOR {s}.enqueue_order;

                        SET @writing_job = 1;
                        INSERT INTO {s}.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order,
                            max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, unique_key,
                            continuation_condition, concurrency_key, rate_limit_key, long_running, batch_id, tags, correlation_id,
                            parameters, namespace)
                        SELECT i.name, i.queue, i.priority, i.state, i.payload, @now, CASE WHEN i.state = {enqueued} THEN @now END,
                            @order, i.max_attempts, i.retry_delay_ticks, i.timeout_ticks, i.parent_id, i.trace_parent, i.trace_state,
                            i.unique_key, i.condition, i.concurrency_key, i.rate_limit_key, i.long_running, @batch_id, i.tags,
                            COALESCE((SELECT c.correlation_id FROM {s}.jobs AS c WHERE c.id = i.continues AND c.namespace = @namespace),
                                i.correlation_id),
                            i.parameters, @namespace
                        FROM @input AS i
                        WHERE i.ord = @ord;
                        SET @writing_job = 0;
                        SET @created = SCOPE_IDENTITY();

                        INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                        SELECT @created, NULL, i.state, @now, @node, i.reason FROM @input AS i WHERE i.ord = @ord;

                        {IndexCreated($"(SELECT j.id, j.tags, j.correlation_id FROM {s}.jobs AS j WHERE j.id = @created) AS c")}
                    END
                    ELSE IF (SELECT i.rejects_duplicate FROM @input AS i WHERE i.ord = @ord) = 1
                        SET @refused = 1;

                    INSERT INTO @decided (ord, created, holder) VALUES (@ord, @created, @holder);
                END
            END TRY
            BEGIN CATCH
                IF XACT_STATE() = 1 AND {_isLostKeyRace}
                BEGIN
                    ROLLBACK TRANSACTION bellhop_store_jobs;
                    SET @lost = 1;
                END;
                IF @lost = 0
                    THROW;
            END CATCH;
            IF @lost = 1
                SELECT CAST(NULL AS bigint), CAST(NULL AS bigint), @now;
            ELSE
                SELECT d.created, d.holder, @now FROM @decided AS d ORDER BY d.ord;
            """;

        // Stored open with no member yet: its members, written next in the same transaction, carry its id and are created
        // at its time, and SetBatchMembers records how many were created and the state that leaves.
        InsertBatch = $"""
            INSERT INTO {s}.batches (name, state, member_count, created_at, namespace)
            OUTPUT inserted.id, inserted.created_at
            VALUES (@name, {batchOpen}, 0, SYSUTCDATETIME(), @namespace)
            """;

        SetBatchMembers = $"UPDATE {s}.batches SET state = @state, member_count = @member_count WHERE id = @id AND namespace = @namespace";

        GetBatch = $"SELECT {BatchColumns("b")} FROM {s}.batches AS b WHERE b.id = @id AND b.namespace = @namespace";

        // Picks the batches removal takes next and locks them with their stored members, passing over any row another
        // session holds: removal locks a batch before its members, the reverse of every other write, so it never waits for
        // one. A batch qualifies when it is no longer open, is not one of @skipped (a JSON array of ids), and every stored
        // member has been finished for longer than its state's retention; RemoveBatches decides again once the rows are
        // locked. Of those, lowest id first, whole batches are taken while their members stay within @max_count, the
        // first however many it has, and only those are locked. One row per batch taken and member locked: the batch,
        // how many members it has, whether its row was locked, and the member, or null for none; a batch whose row or one
        // of whose members was passed over, or deleted since, cannot be removed now, and the caller picks again without it.
        // Members and batches are probed by FORCESEEK: left to itself the optimizer reads every batch member of the store
        // by a scan of jobs for the hash join it picks, on every run of the cleanup.
        LockRemovableBatches = $"""
            {retentionCutoffs}
            DECLARE @candidate TABLE (id bigint NOT NULL PRIMARY KEY, stored bigint NULL);
            DECLARE @taken TABLE (id bigint NOT NULL PRIMARY KEY, stored bigint NOT NULL);
            DECLARE @locked_batches TABLE (id bigint NOT NULL PRIMARY KEY);
            DECLARE @locked_members TABLE (id bigint NOT NULL PRIMARY KEY, batch_id bigint NOT NULL);
            BEGIN TRY
                INSERT INTO @candidate (id)
                SELECT TOP (@max_count) b.id
                FROM {s}.batches AS b
                WHERE b.state <> {batchOpen} AND b.namespace = @namespace
                    AND b.id NOT IN (SELECT CAST(x.value AS bigint) FROM OPENJSON(@skipped) AS x)
                    AND NOT EXISTS (
                        SELECT 1 FROM {s}.jobs AS m WITH (FORCESEEK)
                        WHERE m.batch_id = b.id AND m.batch_id IS NOT NULL AND m.continuation_condition IS NULL AND NOT ({Expired("m")}))
                ORDER BY b.id;

                UPDATE c
                SET stored = (
                    SELECT COUNT_BIG(*) FROM {s}.jobs AS m WITH (FORCESEEK)
                    WHERE m.batch_id = c.id AND m.batch_id IS NOT NULL AND m.continuation_condition IS NULL)
                FROM @candidate AS c;

                INSERT INTO @taken (id, stored)
                SELECT r.id, r.stored
                FROM (
                    SELECT c.id, c.stored, ROW_NUMBER() OVER (ORDER BY c.id) AS position,
                        SUM(c.stored) OVER (ORDER BY c.id ROWS UNBOUNDED PRECEDING) AS running
                    FROM @candidate AS c
                ) AS r
                WHERE r.position = 1 OR r.running <= @max_count;

                INSERT INTO @locked_batches (id)
                SELECT b.id
                FROM {s}.batches AS b WITH (UPDLOCK, READPAST, ROWLOCK, FORCESEEK)
                JOIN @taken AS t ON t.id = b.id
                WHERE b.namespace = @namespace AND b.state <> {batchOpen};

                INSERT INTO @locked_members (id, batch_id)
                SELECT m.id, m.batch_id
                FROM {s}.jobs AS m WITH (UPDLOCK, READPAST, ROWLOCK)
                JOIN @locked_batches AS l ON m.batch_id = l.id
                WHERE m.batch_id IS NOT NULL AND m.continuation_condition IS NULL;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT t.id, t.stored, CAST(CASE WHEN l.id IS NULL THEN 0 ELSE 1 END AS bit), m.id
            FROM @taken AS t
            LEFT JOIN @locked_batches AS l ON l.id = t.id
            LEFT JOIN @locked_members AS m ON m.batch_id = t.id
            ORDER BY t.id, m.id;
            """;

        // Locks the awaiting continuations of the batches @batch_ids names (a JSON array of ids), so an add below one of
        // them either has committed before the orphans are read, or waits for the removal; then removes those batches
        // that still qualify, decided once every row is locked, so a member requeued meanwhile keeps its batch; each with
        // its stored members, their history and log lines by their foreign keys, and their index entries. Every stored
        // member is locked: LockRemovableBatches locked all a batch had, and a batch gains none. Then the continuations of
        // the removed batches and of the removed members among @member_ids are cancelled. Two results: a row per batch
        // removed with each member removed with it, or nulls for none; then the continuations cancelled. Members and
        // batches are probed by FORCESEEK, and the members' history and log lines removed by LOOP JOIN: left to itself the
        // optimizer checks the members by a spool over a scan of jobs, and merges the batches, and the members' log lines,
        // from the table's first row, the rows of every batch and job kept below them too.
        RemoveBatches = $"""
            {retentionCutoffs}
            DECLARE @parent_ids TABLE (id bigint NOT NULL PRIMARY KEY);
            DECLARE @orphan_batches TABLE (id bigint NOT NULL PRIMARY KEY);
            DECLARE @removable TABLE (id bigint NOT NULL PRIMARY KEY);
            DECLARE @continuations_locked TABLE (id bigint NOT NULL PRIMARY KEY);
            BEGIN TRY
                INSERT INTO @orphan_batches (id) SELECT CAST(x.value AS bigint) FROM OPENJSON(@batch_ids) AS x;
                INSERT INTO @parent_ids (id) SELECT CAST(x.value AS bigint) FROM OPENJSON(@member_ids) AS x;

                INSERT INTO @continuations_locked (id)
                SELECT c.id
                FROM {s}.jobs AS c WITH (UPDLOCK, ROWLOCK, FORCESEEK)
                JOIN @orphan_batches AS r ON c.batch_id = r.id
                WHERE c.batch_id IS NOT NULL AND c.state = {awaiting} AND c.continuation_condition IN ({batchConditions})
                    AND c.namespace = @namespace;

                INSERT INTO @removable (id)
                SELECT b.id
                FROM {s}.batches AS b WITH (FORCESEEK)
                JOIN @orphan_batches AS r ON r.id = b.id
                WHERE b.namespace = @namespace AND b.state <> {batchOpen}
                    AND NOT EXISTS (
                        SELECT 1 FROM {s}.jobs AS m WITH (FORCESEEK)
                        WHERE m.batch_id = b.id AND m.batch_id IS NOT NULL AND m.continuation_condition IS NULL AND NOT ({Expired("m")}));

                SELECT {BatchColumns("b")}, {JobColumns("j")}
                FROM @removable AS r
                JOIN {s}.batches AS b WITH (FORCESEEK) ON b.id = r.id
                LEFT JOIN {s}.jobs AS j WITH (FORCESEEK) ON j.batch_id = r.id AND j.batch_id IS NOT NULL AND j.continuation_condition IS NULL
                ORDER BY r.id, j.id;

                DELETE x
                FROM {s}.job_index AS x WITH (FORCESEEK)
                JOIN {s}.jobs AS j WITH (FORCESEEK) ON x.job_id = {IdText("j.id")}
                JOIN @removable AS r ON j.batch_id = r.id
                WHERE j.batch_id IS NOT NULL AND j.continuation_condition IS NULL AND x.namespace = @namespace;

                DELETE j
                FROM {s}.jobs AS j WITH (FORCESEEK)
                JOIN @removable AS r ON j.batch_id = r.id
                WHERE j.batch_id IS NOT NULL AND j.continuation_condition IS NULL
                OPTION (LOOP JOIN);

                DELETE b
                FROM {s}.batches AS b WITH (FORCESEEK)
                JOIN @removable AS r ON r.id = b.id;

                {CancelOrphans()}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        // One transaction from the caller: the job's row is locked while the run holds it, which reads its latest
        // committed version, so appends to one job take turns and each numbers its lines after the last one committed.
        // Sizes are positive, so the lines whose running size fits are a prefix of the given ones. The lines are the JSON
        // array @lines, one object per line, its properties two arrays of keys and values at the same positions. No row
        // back when the run does not hold the job; otherwise whether the log is marked truncated.
        AppendJobLog = $"""
            DECLARE @held bit = 0, @log_size bigint, @log_truncated bit, @last_line int, @line_count int, @kept int,
                @kept_size bigint, @truncated_now bit;
            DECLARE @given TABLE (
                n int NOT NULL PRIMARY KEY,
                attempt int NOT NULL,
                logged_at_ticks bigint NOT NULL,
                level smallint NOT NULL,
                category nvarchar(max) NOT NULL,
                message nvarchar(max) NOT NULL,
                exception nvarchar(max) NULL,
                size bigint NOT NULL,
                property_keys nvarchar(max) NOT NULL,
                property_values nvarchar(max) NOT NULL,
                size_through bigint NOT NULL);
            BEGIN TRY
                SELECT @held = 1, @log_size = j.log_size, @log_truncated = j.log_truncated
                FROM {s}.jobs AS j WITH (UPDLOCK, ROWLOCK)
                WHERE j.id = @id AND j.namespace = @namespace AND j.state = {processing} AND {Exact("j.lease_token", "@lease_token")};

                IF @held = 1
                BEGIN
                    INSERT INTO @given (n, attempt, logged_at_ticks, level, category, message, exception, size, property_keys,
                        property_values, size_through)
                    SELECT CAST(a.[key] AS int) + 1, l.attempt, l.logged_at, l.level, l.category, l.message, l.exception, l.size,
                        l.property_keys, l.property_values,
                        SUM(l.size) OVER (ORDER BY CAST(a.[key] AS int) ROWS UNBOUNDED PRECEDING)
                    FROM OPENJSON(@lines) AS a
                    CROSS APPLY OPENJSON(a.value) WITH (
                        attempt int '$.attempt',
                        logged_at bigint '$.logged_at',
                        level smallint '$.level',
                        category nvarchar(max) '$.category',
                        message nvarchar(max) '$.message',
                        exception nvarchar(max) '$.exception',
                        size bigint '$.size',
                        property_keys nvarchar(max) '$.property_keys' AS JSON,
                        property_values nvarchar(max) '$.property_values' AS JSON) AS l;
                    SET @line_count = @@ROWCOUNT;

                    SELECT @last_line = COALESCE(MAX(l.line_no), 0) FROM {s}.job_log_lines AS l WHERE l.job_id = @id;

                    INSERT INTO {s}.job_log_lines (job_id, line_no, attempt, logged_at, level, category, message, property_keys,
                        property_values, exception, size)
                    SELECT @id, @last_line + g.n, g.attempt, {FromTicks("g.logged_at_ticks")}, g.level, g.category, g.message,
                        g.property_keys, g.property_values, g.exception, g.size
                    FROM @given AS g
                    WHERE @log_truncated = 0 AND @log_size + g.size_through <= @limit;
                    SET @kept = @@ROWCOUNT;

                    SELECT @kept_size = MAX(g.size_through) FROM @given AS g WHERE g.n <= @kept;
                    SET @truncated_now = CASE WHEN @log_truncated = 1 OR @truncated = 1 OR @kept < @line_count THEN 1 ELSE 0 END;
                    UPDATE {s}.jobs SET log_size = @log_size + COALESCE(@kept_size, 0), log_truncated = @truncated_now WHERE id = @id;
                END
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT @truncated_now WHERE @held = 1;
            """;

        // One row per line in line order, each with the log's mark and size; one row with no line for a job with none,
        // and none for no such job. Read as GetJob is.
        GetJobLog = IfCommitted($"""
            SELECT j.log_truncated, j.log_size, l.attempt, l.logged_at, l.level, l.category, l.message, l.property_keys,
                    l.property_values, l.exception
                FROM {s}.jobs AS j
                LEFT JOIN {s}.job_log_lines AS l ON l.job_id = j.id
                WHERE j.id = @id AND j.namespace = @namespace
                ORDER BY l.line_no
            """);

        SetJobProgress = $"""
            UPDATE {s}.jobs
            SET progress = @fraction, progress_message = @message, progress_attempt = attempt, progress_at = SYSUTCDATETIME()
            WHERE id = @id AND namespace = @namespace AND state = {processing} AND {Exact("lease_token", "@lease_token")}
            """;

        var unroutable = Number(JobState.Unroutable);

        // Run in a transaction the store opens, so no other write of the node's row comes between the update and the
        // insert; a heartbeat waits while a sweep holds the nodes table (MarkUnroutableJobs).
        RecordHeartbeat = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            BEGIN TRY
                UPDATE {s}.nodes WITH (HOLDLOCK)
                SET names = @names, recurring_jobs = @recurring_jobs, last_heartbeat_at = @now, namespace = @namespace, stopped_at = NULL
                WHERE node = @node;
                IF @@ROWCOUNT = 0
                    INSERT INTO {s}.nodes (node, names, recurring_jobs, last_heartbeat_at, namespace)
                    VALUES (@node, @names, @recurring_jobs, @now, @namespace);
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        RecordNodeStopped = $"UPDATE {s}.nodes SET stopped_at = SYSUTCDATETIME() WHERE node = @node";

        var activeKey = Number(ApiKeyState.Active);
        var apiKeyColumns = "name, scope, key_hash, created_by, created_at, expires_at, state, dashboard";

        // The two reads hold key-range update locks to the statement's end, so of creates racing for one name or one hash
        // the first stores its key and the others then find it. The unique constraints turn away anything still getting
        // past them with a duplicate-key error, which only a name or hash already held can raise here.
        CreateApiKey = $"""
            DECLARE @stored int = 0;
            BEGIN TRY
                INSERT INTO {s}.api_keys (namespace, name, scope, key_hash, created_by, dashboard, created_at, expires_at, state)
                SELECT @namespace, @name, @scope, @key_hash, @created_by, @dashboard, @created_at, @expires_at, {activeKey}
                WHERE NOT EXISTS (SELECT 1 FROM {s}.api_keys WITH (UPDLOCK, HOLDLOCK) WHERE namespace = @namespace AND name = @name)
                    AND NOT EXISTS (SELECT 1 FROM {s}.api_keys WITH (UPDLOCK, HOLDLOCK) WHERE namespace = @namespace AND key_hash = @key_hash);
                SET @stored = @@ROWCOUNT;
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (2601, 2627)
                    THROW;
            END CATCH;
            SELECT @stored;
            """;

        FindApiKey = $"SELECT {apiKeyColumns} FROM {s}.api_keys WHERE namespace = @namespace AND key_hash = @key_hash";

        // HOLDLOCK keeps every row read, and the range they are in, locked to the end, so the list is one state of the
        // keys even with READ_COMMITTED_SNAPSHOT off, when a plain read lets go of each row once past it.
        GetApiKeys = $"SELECT {apiKeyColumns} FROM {s}.api_keys WITH (HOLDLOCK) WHERE namespace = @namespace ORDER BY name";

        // Through api_keys_by_dashboard from the cursor, so no other dashboard's key is read; the statement repeats the
        // index's filter, and the index holds every column read, so the optimizer picks it unhinted. The dashboard column
        // has the database's collation, which may ignore case, and every collation
        // ignores trailing spaces, so the seek may also find a dashboard that equals this one only so: the binary
        // comparison and the byte length keep this dashboard's keys alone. Key names hold neither white space nor
        // anything below it, so the binary collation's padding with spaces changes no comparison of names, and every
        // name is greater than the empty text.
        GetApiKeyPage = $"""
            SELECT TOP (@max_count) {apiKeyColumns} FROM {s}.api_keys
            WHERE namespace = @namespace AND namespace <> N'' AND dashboard = @dashboard
                AND dashboard = @dashboard COLLATE Latin1_General_100_BIN2 AND DATALENGTH(dashboard) = DATALENGTH(@dashboard)
                AND name > COALESCE(@after, N'')
            ORDER BY name
            """;

        // One probe of the primary key.
        FindApiKeyByName = $"SELECT {apiKeyColumns} FROM {s}.api_keys WHERE namespace = @namespace AND name = @name";

        // Only the update decides: when it changed nothing, the key was not active or not there. No key becomes active
        // again and none is removed, so a key the read finds not active answers NotActive, and an active one can only
        // have been created after the update, when it was not there yet.
        RevokeApiKey = $"""
            UPDATE {s}.api_keys SET state = {Number(ApiKeyState.Revoked)}
            WHERE namespace = @namespace AND name = @name AND state = {activeKey};
            IF @@ROWCOUNT = 1
                SELECT {Number(ApiKeyRevocationOutcome.Revoked)};
            ELSE
                SELECT CASE
                    WHEN EXISTS (SELECT 1 FROM {s}.api_keys WHERE namespace = @namespace AND name = @name AND state <> {activeKey})
                        THEN {Number(ApiKeyRevocationOutcome.NotActive)}
                    ELSE {Number(ApiKeyRevocationOutcome.NotFound)}
                END;
            """;

        // The due keys' names come from api_keys_expiring, which repeats its filter, and each key is then updated by its
        // primary key, while it is still active. Written as one update with the filter on the table, the optimizer read
        // every key of the namespace through the primary key instead; LOOP JOIN keeps the names a probe each. On a schema
        // without the index, the names come from the primary key, as they did.
        ExpireApiKeys = $"""
            UPDATE k SET state = {Number(ApiKeyState.Expired)}
            FROM {s}.api_keys AS k
            WHERE k.namespace = @namespace AND k.state = {activeKey} AND k.name IN (
                SELECT e.name FROM {s}.api_keys AS e WHERE e.namespace = @namespace AND e.state = {activeKey} AND e.expires_at <= @now)
            OPTION (LOOP JOIN)
            """;

        var nodeSampleColumns = "node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency, worker_utilisation";

        // The read of the node and time holds a key-range update lock until the insert, so of writes racing with one node
        // and time the first stores its sample and the others then find it. The primary key turns away anything still
        // getting past it with a duplicate-key error, which only a sample already stored can raise here.
        WriteNodeSample = $"""
            BEGIN TRY
                INSERT INTO {s}.node_samples
                    (namespace, node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency, worker_utilisation)
                SELECT @namespace, @node, @taken_at, @cpu, @working_set, @gc_heap, @thread_pool_queue, @in_flight, @concurrency, @worker_utilisation
                WHERE NOT EXISTS (
                    SELECT 1 FROM {s}.node_samples WITH (UPDLOCK, HOLDLOCK)
                    WHERE namespace = @namespace AND node = @node AND taken_at = @taken_at);
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (2601, 2627)
                    THROW;
            END CATCH;
            """;

        GetNodeSamples = $"""
            SELECT {nodeSampleColumns} FROM {s}.node_samples
            WHERE namespace = @namespace AND taken_at >= @since
            ORDER BY node, taken_at
            """;

        // A range seek of the primary key per node of the JSON list @nodes.
        GetSamplesOfNodes = $"""
            SELECT {nodeSampleColumns} FROM {s}.node_samples
            WHERE namespace = @namespace AND node IN {JsonTexts("@nodes", JobTransition.MaxNodeLength)} AND taken_at >= @since
            ORDER BY node, taken_at
            """;

        // The oldest samples are locked as they are read, passing over the ones a concurrent removal holds, so of removals
        // at once each deletes its own and counts only those.
        RemoveNodeSamples = $"""
            WITH oldest AS (
                SELECT TOP (@max_count) taken_at FROM {s}.node_samples WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE namespace = @namespace AND taken_at < @before
                ORDER BY taken_at)
            DELETE FROM oldest
            """;

        // One round trip, its own transaction, under the namespace's launches lock @resource: the insert draws its id
        // under the lock, and the removal, a statement of its own, reads every record the lock made it wait for, with
        // READ_COMMITTED_SNAPSHOT on or off. The removal takes the launch @keep places from the newest, and every older
        // one: none when the namespace holds no more than @keep.
        RecordLaunch = $"""
            SET XACT_ABORT ON;
            {_lockVariables}
            DECLARE @id bigint;
            BEGIN TRY
                BEGIN TRANSACTION;
                {TakeLockOn("@resource", "Exclusive")}
                INSERT INTO {s}.launches (namespace, kind, job_name, job_id, recurring_job_name, launched_by, launched_at)
                VALUES (@namespace, @kind, @job_name, @job_id, @recurring_job_name, @launched_by, @launched_at);
                SET @id = CAST(SCOPE_IDENTITY() AS bigint);
                DELETE FROM {s}.launches
                WHERE namespace = @namespace
                    AND id <= (
                        SELECT id FROM {s}.launches WHERE namespace = @namespace
                        ORDER BY id DESC OFFSET @keep ROWS FETCH NEXT 1 ROWS ONLY);
                COMMIT TRANSACTION;
            END TRY
            BEGIN CATCH
                IF @@TRANCOUNT > 0
                    ROLLBACK TRANSACTION;
                SET XACT_ABORT OFF;
                THROW;
            END CATCH;
            SET XACT_ABORT OFF;
            SELECT @id;
            """;

        // HOLDLOCK keeps every row read, and the range they are in, locked to the end, so the list is one state of the
        // launches even with READ_COMMITTED_SNAPSHOT off, when a record could otherwise add and remove rows around it.
        GetLaunches = $"""
            SELECT TOP (@max_count) id, kind, job_name, job_id, recurring_job_name, launched_by, launched_at
            FROM {s}.launches WITH (HOLDLOCK)
            WHERE namespace = @namespace
            ORDER BY id DESC
            """;

        // The namespace's first tag past @tag, through job_index's key, which skips @tag's own entries. The key orders a
        // value by the binary collation, which compares text as if padded with spaces, and then by its length, so "vip"
        // and "vip " are tags of their own, the shorter first: a tag with more trailing spaces than @tag comes before any
        // greater value.
        var tagKey = $"x.index_name = {_tagIndex} AND x.index_name_bytes = DATALENGTH({_tagIndex}) AND x.namespace = @namespace";
        var nextTag = $"SELECT TOP (1) @next = x.value, @next_bytes = x.value_bytes FROM {s}.job_index AS x WITH (READPAST)";

        // The page's tags are found one at a time, each by a seek from the one before, so the page reads no entry of a tag
        // outside it; one more tells whether a tag follows, and is not counted. A recursive CTE cannot take the steps, as
        // SQL Server allows no TOP in its recursive part. The counts are one statement, so each tag's come from one state:
        // each page tag's entries are walked through the key and each entry's job probed by its key, the TOP keeping the
        // probe from becoming a join that could scan the jobs for a common tag. Entries are the namespace's by their own
        // column, as CountIndex counts them; an entry whose job is gone counts in jobs alone. Rows another session holds
        // are passed over, as QueryIndex passes them, in the search and in the counts.
        GetTagSummaries = $"""
            DECLARE @tag nvarchar({TagSummaryPage.MaxAfterLength}) = @after, @tag_bytes int = DATALENGTH(@after);
            DECLARE @next nvarchar({IJobIndex.MaxValueLength}), @next_bytes int, @position int = 0;
            DECLARE @page TABLE (position int NOT NULL PRIMARY KEY, tag nvarchar({IJobIndex.MaxValueLength}) COLLATE {Binary} NOT NULL);
            BEGIN TRY
                WHILE @position <= @size
                BEGIN
                    SET @next = NULL;
                    IF @tag IS NULL
                    BEGIN
                        {nextTag}
                        WHERE {tagKey}
                        ORDER BY x.value, x.value_bytes;
                    END
                    ELSE
                    BEGIN
                        {nextTag}
                        WHERE {tagKey} AND x.value = @tag AND x.value_bytes > @tag_bytes
                        ORDER BY x.value_bytes;
                        IF @next IS NULL
                        BEGIN
                            {nextTag}
                            WHERE {tagKey} AND x.value > @tag
                            ORDER BY x.value, x.value_bytes;
                        END
                    END

                    IF @next IS NULL
                        BREAK;
                    SET @position += 1;
                    INSERT INTO @page (position, tag) VALUES (@position, @next);
                    SELECT @tag = @next, @tag_bytes = @next_bytes;
                END
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT p.tag, c.jobs, c.succeeded, c.dead_lettered
            FROM @page AS p
            CROSS APPLY (
                SELECT COUNT_BIG(*) AS jobs,
                    COUNT_BIG(CASE WHEN j.state = {succeeded} THEN 1 END) AS succeeded,
                    COUNT_BIG(CASE WHEN j.state = {deadLettered} THEN 1 END) AS dead_lettered
                FROM {s}.job_index AS x WITH (READPAST)
                OUTER APPLY (
                    SELECT TOP (1) j.state FROM {s}.jobs AS j WITH (READPAST)
                    WHERE j.id = {StoreIdOf("x.job_id")} AND j.namespace = @namespace
                ) AS j
                WHERE {Entry("x.", _tagIndex, "p.tag")} AND x.namespace = @namespace AND p.position <= @size
            ) AS c
            ORDER BY p.position;
            """;

        // The keys are the settings' and those the processing jobs of every namespace hold. The binary collation orders
        // them ordinally: it compares text as if padded with spaces, which changes no comparison of two keys, as past the
        // shorter one the longer goes on with a character no smaller than the space (keys hold no control character, all
        // of which are below it, and do not end in white space); for the same reason every key is greater than the empty
        // text. Running counts every namespace's holders, as a claim judges the Max; holders and waiting are the
        // namespace's. The waiting jobs are found through jobs_enqueued_concurrency_key, which leads with the key: a key's
        // waiting jobs of every namespace are read. Jobs another session holds are passed over. Every read of jobs is a
        // FORCESEEK: the plan is cached, and one compiled for a store of few waiting jobs counts each key's by reading all
        // of them through jobs_enqueued_with_concurrency_key, once for every key listed.
        GetThrottleKeys = $"""
            WITH listed AS (
                SELECT TOP (@max_count) k.[key]
                FROM (
                    SELECT t.[key] FROM {s}.throttles AS t WHERE t.[key] > COALESCE(@after, N'')
                    UNION
                    SELECT j.concurrency_key FROM {s}.jobs AS j WITH (READPAST, FORCESEEK)
                    WHERE j.state = {processing} AND j.concurrency_key IS NOT NULL AND j.concurrency_key > COALESCE(@after, N'')
                ) AS k
                ORDER BY k.[key]
            )
            SELECT l.[key], t.concurrency_key_max, t.rate_limit, t.window_ticks, t.sliding,
                (SELECT COUNT_BIG(*) FROM {s}.jobs AS r WITH (READPAST, FORCESEEK)
                    WHERE r.state = {processing} AND r.concurrency_key IS NOT NULL AND r.concurrency_key = l.[key]) AS running,
                (SELECT STRING_AGG(CAST(h.id AS varchar(20)), ',') WITHIN GROUP (ORDER BY h.id)
                    FROM (
                        SELECT TOP ({ThrottleKeyState.MaxListedHolders}) p.id FROM {s}.jobs AS p WITH (READPAST, FORCESEEK)
                        WHERE p.state = {processing} AND p.concurrency_key IS NOT NULL AND p.concurrency_key = l.[key]
                            AND p.namespace = @namespace
                        ORDER BY p.id
                    ) AS h) AS holders,
                w.waiting, w.since
            FROM listed AS l
            LEFT JOIN {s}.throttles AS t ON t.[key] = l.[key]
            CROSS APPLY (
                SELECT COUNT_BIG(*) AS waiting, MIN(e.enqueued_at) AS since
                FROM {s}.jobs AS e WITH (READPAST, FORCESEEK)
                WHERE e.state = {enqueued} AND e.concurrency_key IS NOT NULL AND e.concurrency_key = l.[key] AND e.namespace = @namespace
            ) AS w
            ORDER BY l.[key]
            """;

        // The parked jobs are locked as they are read, skipping any another session holds, oldest first; their enqueue
        // orders are one range of the sequence, drawn in that order. The update seeks them by id, as PromoteDueJobs' does.
        ReturnUnroutableJobs = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @count int, @range_first sql_variant, @first_order bigint;
            DECLARE @parked TABLE (id bigint NOT NULL PRIMARY KEY, position bigint NOT NULL);
            BEGIN TRY
                INSERT INTO @parked (id, position)
                SELECT TOP (@max_count) j.id, ROW_NUMBER() OVER (ORDER BY j.id)
                FROM {s}.jobs AS j WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE j.state = {unroutable} AND j.name IN {JsonTexts("@names", NewJob.MaxNameLength)} AND j.namespace = @namespace
                ORDER BY j.id;
                SET @count = @@ROWCOUNT;
                {DrawEnqueueOrders("@count", "@range_first", "@first_order")}

                UPDATE j
                SET state = {enqueued}, enqueued_at = @now, enqueue_order = @first_order + p.position - 1
                FROM {s}.jobs AS j WITH (FORCESEEK)
                JOIN @parked AS p ON p.id = j.id;

                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT p.id, {unroutable}, {enqueued}, @now, @node, {Number(JobTransitionReason.HandlerRegistered)} FROM @parked AS p;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT p.id FROM @parked AS p ORDER BY p.id;
            """;

        // The sweep first holds the nodes table with a shared lock to the end of its transaction, as PostgreSQL's SHARE
        // mode does: it waits for heartbeats being written and holds new ones back, while the sweeps of other nodes still
        // run side by side, so the marking reads every heartbeat committed before it and no job is marked while a live
        // node lists its name. Only the namespace's live nodes route its jobs; a node that records no namespace counts as
        // the default's. The stale jobs are locked as they are read, skipping any another session holds. The cutoffs are
        // the earliest time when a duration reaches back past it. The marked jobs are sought by id, as PromoteDueJobs'
        // are. One result: the jobs marked, longest waiting first.
        MarkUnroutableJobs = $"""
            DECLARE @nodes int, @now datetime2(7), @now_ticks bigint, @lost_before datetime2(7), @stale_before datetime2(7);
            DECLARE @routable TABLE (name nvarchar(200) COLLATE {Binary} NOT NULL PRIMARY KEY);
            DECLARE @stale TABLE (id bigint NOT NULL PRIMARY KEY, enqueued_at datetime2(7) NOT NULL);
            BEGIN TRY
                SELECT @nodes = COUNT(*) FROM {s}.nodes WITH (TABLOCK, HOLDLOCK);

                SET @now = SYSUTCDATETIME();
                SET @now_ticks = {Ticks("@now")};
                SET @lost_before = CASE WHEN @node_lost_after < @now_ticks THEN {FromTicks("@now_ticks - @node_lost_after")} ELSE {TickZero} END;
                SET @stale_before = CASE WHEN @unroutable_after < @now_ticks THEN {FromTicks("@now_ticks - @unroutable_after")} ELSE {TickZero} END;

                INSERT INTO @routable (name)
                SELECT DISTINCT CAST(r.value AS nvarchar(200)) COLLATE {Binary}
                FROM {s}.nodes AS n
                CROSS APPLY OPENJSON(n.names) AS r
                WHERE n.last_heartbeat_at > @lost_before AND COALESCE(n.namespace, N'{StoreNamespace.Default}') = @namespace;

                INSERT INTO @stale (id, enqueued_at)
                SELECT TOP (@max_count) w.id, w.enqueued_at
                FROM {s}.jobs AS w WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE w.state = {enqueued} AND w.enqueued_at < @stale_before AND w.namespace = @namespace
                    AND NOT EXISTS (SELECT 1 FROM @routable AS r WHERE r.name = w.name)
                ORDER BY w.enqueued_at, w.id;

                UPDATE j
                SET state = {unroutable}
                FROM {s}.jobs AS j WITH (FORCESEEK)
                JOIN @stale AS st ON st.id = j.id;

                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT st.id, {enqueued}, {unroutable}, @now, @node, {Number(JobTransitionReason.Unroutable)} FROM @stale AS st;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT {JobColumns("j")}
            FROM @stale AS st
            JOIN {s}.jobs AS j WITH (FORCESEEK) ON j.id = st.id
            ORDER BY st.enqueued_at, st.id;
            """;

        // The namespace's nodes, and every node that records none, which counts as the default's.
        GetNodes = $"""
            SELECT node, names, recurring_jobs, last_heartbeat_at, namespace, stopped_at
            FROM {s}.nodes
            WHERE namespace = @namespace OR namespace IS NULL
            ORDER BY node
            """;

        // The overview's latest heartbeat: one backward seek of nodes_by_heartbeat for the namespace and, in the default
        // namespace, one for the nodes of a release before namespaces (@unnamed); MAX ignores a null.
        GetLatestHeartbeat = $"""
            SELECT MAX(v.at) FROM (VALUES
                ((SELECT MAX(n.last_heartbeat_at) FROM {s}.nodes AS n WHERE n.namespace = @namespace)),
                ((SELECT MAX(n.last_heartbeat_at) FROM {s}.nodes AS n WHERE @unnamed = 1 AND n.namespace IS NULL))) AS v (at)
            """;

        // The dashboard's page of the nodes seen since a time. The loop walks the samples' nodes by a skip scan of their
        // primary key, each step one TOP (1) seek to the next node past the one before, and keeps a node when one probe of
        // the key finds a sample at or after @sample_since, until it has @max_count of them, so it reads no sample; a
        // recursive CTE cannot take the steps, as SQL Server allows no TOP in its recursive part. The nodes with a recent
        // heartbeat come from a range seek of nodes_by_heartbeat, the namespace's and, in the default namespace, those of a
        // release before namespaces (@unnamed): every node past the cursor that has beaten since @heartbeat_since, which is
        // the nodes running in that window. Read in node order with the page's TOP, the optimizer walked the primary key
        // instead, filtering each node by its heartbeat, which reads every node that ever ran. Without read committed
        // snapshot, a heartbeat committed during the range read moves its node's entry ahead of the scan, which reads the
        // node again, so @recent ignores a duplicate key rather than failing the page. Node ids hold neither white
        // space at their end nor a control character, so the binary collation's padding with spaces changes no
        // comparison, and every id is greater than the empty text.
        GetSeenNodePage = $"""
            DECLARE @node nvarchar({JobTransition.MaxNodeLength}) = COALESCE(@after, N''), @next nvarchar({JobTransition.MaxNodeLength}), @found int = 0;
            DECLARE @page TABLE (node nvarchar({JobTransition.MaxNodeLength}) COLLATE {Binary} NOT NULL PRIMARY KEY);
            DECLARE @recent TABLE (node nvarchar({JobTransition.MaxNodeLength}) COLLATE {Binary} NOT NULL PRIMARY KEY WITH (IGNORE_DUP_KEY = ON));
            BEGIN TRY
                INSERT INTO @recent (node)
                SELECT n.node FROM {s}.nodes AS n
                WHERE n.namespace = @namespace AND n.last_heartbeat_at >= @heartbeat_since AND n.node > COALESCE(@after, N'');
                IF @unnamed = 1
                    INSERT INTO @recent (node)
                    SELECT n.node FROM {s}.nodes AS n
                    WHERE n.namespace IS NULL AND n.last_heartbeat_at >= @heartbeat_since AND n.node > COALESCE(@after, N'');
                IF @sample_since IS NOT NULL
                BEGIN
                    WHILE @found < @max_count
                    BEGIN
                        SET @next = NULL;
                        SELECT TOP (1) @next = t.node FROM {s}.node_samples AS t
                        WHERE t.namespace = @namespace AND t.node > @node
                        ORDER BY t.node;
                        IF @next IS NULL
                            BREAK;
                        IF EXISTS (SELECT 1 FROM {s}.node_samples AS u
                            WHERE u.namespace = @namespace AND u.node = @next AND u.taken_at >= @sample_since)
                        BEGIN
                            INSERT INTO @page (node) VALUES (@next);
                            SET @found += 1;
                        END
                        SET @node = @next;
                    END
                END
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT TOP (@max_count) p.node, r.names, r.recurring_jobs, r.last_heartbeat_at, r.namespace, r.stopped_at
            FROM (
                SELECT w.node FROM @page AS w
                UNION
                SELECT h.node FROM @recent AS h
            ) AS p
            LEFT JOIN {s}.nodes AS r ON r.node = p.node AND (r.namespace = @namespace OR (@unnamed = 1 AND r.namespace IS NULL))
            ORDER BY p.node;
            """;

        // The reads below that count or list jobs pass over rows another session holds rather than waiting for them: with
        // READ_COMMITTED_SNAPSHOT off, a scan would otherwise wait for every uncommitted write of a job, an
        // application's open create among them. A job being claimed, finished or changed at that moment is left out of
        // that one read.

        GetSchedulingLag = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            SELECT @now, MIN(j.enqueued_at)
            FROM {s}.jobs AS j WITH (READPAST)
            WHERE j.state = {enqueued} AND j.namespace = @namespace
                AND (SELECT maintenance_on FROM {s}.store_state) = 0
                AND NOT EXISTS (SELECT 1 FROM {s}.queues AS c WHERE c.name = j.queue AND c.is_paused = 1)
            """;

        GetQueueDepths = $"""
            SELECT j.queue, COUNT_BIG(*)
            FROM {s}.jobs AS j WITH (READPAST)
            WHERE j.state = {enqueued} AND j.namespace = @namespace
            GROUP BY j.queue
            """;

        // The dashboard's page of queues. The loop steps from queue to queue that holds an enqueued job of any namespace,
        // each step one TOP (1) seek of the filtered index jobs_enqueued_namespace, and keeps the namespace's, one probe
        // each, until it has @max_count of them, so it reads the queues up to the page's last and none of their backlogs; a
        // recursive CTE cannot take the steps, as SQL Server allows no TOP in its recursive part. The queues with a setting
        // come from the queues table's key. The page's depths are counted through the same index, each over that queue's
        // enqueued jobs of the namespace alone. Queue names hold neither white space at their end nor a control character,
        // so the binary collation's padding with spaces changes no comparison, and every name is greater than the empty
        // text. Jobs another session holds are passed over.
        GetQueuePage = $"""
            DECLARE @queue nvarchar({NewJob.MaxQueueLength}) = COALESCE(@after, N''), @next nvarchar({NewJob.MaxQueueLength}), @found int = 0;
            DECLARE @page TABLE (name nvarchar({NewJob.MaxQueueLength}) COLLATE {Binary} NOT NULL PRIMARY KEY);
            BEGIN TRY
                WHILE @found < @max_count
                BEGIN
                    SET @next = NULL;
                    SELECT TOP (1) @next = e.queue FROM {s}.jobs AS e WITH (READPAST)
                    WHERE e.state = {enqueued} AND e.queue > @queue
                    ORDER BY e.queue;
                    IF @next IS NULL
                        BREAK;
                    IF EXISTS (SELECT 1 FROM {s}.jobs AS m WITH (READPAST)
                        WHERE m.state = {enqueued} AND m.queue = @next AND m.namespace = @namespace)
                    BEGIN
                        INSERT INTO @page (name) VALUES (@next);
                        SET @found += 1;
                    END
                    SET @queue = @next;
                END
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT TOP (@max_count) p.name,
                (SELECT COUNT_BIG(*) FROM {s}.jobs AS d WITH (READPAST)
                    WHERE d.state = {enqueued} AND d.queue = p.name AND d.namespace = @namespace),
                COALESCE(c.is_paused, CAST(0 AS bit)), c.concurrency_limit
            FROM (
                SELECT w.name FROM @page AS w
                UNION
                SELECT q.name FROM (
                    SELECT TOP (@max_count) t.name FROM {s}.queues AS t WHERE t.name > COALESCE(@after, N'') ORDER BY t.name) AS q
            ) AS p
            LEFT JOIN {s}.queues AS c ON c.name = p.name
            ORDER BY p.name;
            """;

        // A row per state that has jobs, each carrying the window's counts and the batch's time; a single row with no
        // state when no job is stored. The window starts at the earliest time when it reaches back past it. The counts
        // read indexes, never a table: the window's successes and failed attempts are range seeks of
        // job_transitions_finished and job_transitions_failed_at, each repeating its index's filter, with a probe of its
        // job's namespace, as transitions carry none; the counts by state read jobs_by_state alone, one entry per stored
        // job of the namespace. The counts run in sp_executesql with @since and @now as its parameters, so the optimizer
        // plans the seeks for their values, where for a local variable it would guess a third of the table matches and
        // read it all; the overview polls the counts every second, so the plan is compiled once and cached rather than
        // recompiled per call. LOOP JOIN keeps the namespace a probe of each transition's job, so that a window of many
        // transitions is not joined to every job of the table.
        var failedAttemptReasons = string.Join(", ", JobCounts.FailedAttemptReasons.Order().Select(static reason => Number(reason)));
        var jobCounts = $"""
            SELECT @now, recent.succeeded, recent.failed_attempts, states.state, states.job_count
            FROM (
                SELECT
                    (SELECT COUNT_BIG(*) FROM {s}.job_transitions AS t WITH (READPAST)
                        JOIN {s}.jobs AS j WITH (READPAST) ON j.id = t.job_id AND j.namespace = @namespace
                        WHERE t.to_state IN ({finished}) AND t.to_state = {succeeded} AND t.at > @since AND t.at <= @now) AS succeeded,
                    (SELECT COUNT_BIG(*) FROM {s}.job_transitions AS t WITH (READPAST)
                        JOIN {s}.jobs AS j WITH (READPAST) ON j.id = t.job_id AND j.namespace = @namespace
                        WHERE t.reason IN ({failedAttemptReasons}) AND t.at > @since AND t.at <= @now) AS failed_attempts
            ) AS recent
            LEFT JOIN (
                SELECT j.state, COUNT_BIG(*) AS job_count FROM {s}.jobs AS j WITH (READPAST)
                WHERE j.namespace = @namespace AND j.{_dashboardFilter} GROUP BY j.state
            ) AS states ON 1 = 1
            OPTION (LOOP JOIN)
            """;
        GetJobCounts = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @now_ticks bigint = {Ticks("@now")};
            DECLARE @since datetime2(7) = CASE WHEN @window < @now_ticks THEN {FromTicks("@now_ticks - @window")} ELSE {TickZero} END;
            EXEC sp_executesql N'{jobCounts.Replace("'", "''", StringComparison.Ordinal)}',
                N'@namespace nvarchar({StoreNamespace.MaxLength}), @since datetime2(7), @now datetime2(7)',
                @namespace = @namespace, @since = @since, @now = @now;
            """;

        var queryFilters = $"""
            AND (@state IS NULL OR j.state = @state)
                AND (@names IS NULL OR j.name IN {JsonTexts("@names", NewJob.MaxNameLength)})
                AND (@queue IS NULL OR j.queue = @queue)
                AND (@parent_id IS NULL OR j.parent_id = @parent_id)
                AND (@from IS NULL OR j.created_at >= @from)
                AND (@before IS NULL OR j.created_at < @before)
            """;

        // QueryJobs filtered by a tag or a correlation id, walked from that value's index entries in descending id
        // order, so a rare value costs a few pages and a common one stops at the page's end: matching the entries to jobs
        // by the text of their ids could not use the jobs' key. @index_name and @value are the walked entries; @also_index
        // and @also_value, when given, a second value the job must be filed under, one key probe per entry walked. Values
        // are compared exactly, trailing spaces included. The namespace is judged on the job, as in
        // QueryDeadLetteredJobsByTag.
        QueryJobsByIndex = $"""
            SELECT TOP (@size) {SummaryColumns("j")}
            FROM {s}.job_index AS x WITH (READPAST)
            JOIN {s}.jobs AS j WITH (READPAST) ON j.id = {StoreIdOf("x.job_id")}
            WHERE {Entry("x.", "@index_name", "@value")} AND (@after IS NULL OR x.job_id < @after)
                AND (@also_value IS NULL OR EXISTS (
                    SELECT 1 FROM {s}.job_index AS y WITH (READPAST)
                    WHERE {Entry("y.", "@also_index", "@also_value")} AND y.job_id = x.job_id))
                AND j.namespace = @namespace
                {queryFilters}
            ORDER BY x.job_id DESC
            """;

        const string RecurringColumns =
            "name, origin, state, state_before_orphan, job_name, schedule, time_mode, time_zone, misfire_policy, " +
            "overlap_policy, orphan_policy, allow_runtime_override, payload, definition_hash, next_run_at, " +
            "max_queued_occurrences, max_run_all_occurrences, active_from, active_until, version";
        const string RecurringValues =
            "@name, @origin, @state, @state_before_orphan, @job_name, @schedule, @time_mode, @time_zone, @misfire_policy, " +
            "@overlap_policy, @orphan_policy, @allow_runtime_override, @payload, @definition_hash, @next_run_at, " +
            "@max_queued_occurrences, @max_run_all_occurrences, @active_from, @active_until";
        var waiting = Number(RecurringOccurrenceState.Waiting);
        var skipped = Number(RecurringOccurrenceState.Skipped);

        GetRecurringJobs = $"SELECT {RecurringColumns} FROM {s}.recurring_jobs WHERE namespace = @namespace ORDER BY name";

        // Names are unique across the store, so a name another namespace holds is not added either; the caller tells
        // the two apart with RecurringJobNamespace. The name's row, or the gap where it would be, is locked as it is
        // read, so two adds of one name take turns. One row: how many were added, 0 or 1.
        AddRecurringJob = $"""
            DECLARE @added int = 0;
            BEGIN TRY
                IF NOT EXISTS (SELECT 1 FROM {s}.recurring_jobs WITH (UPDLOCK, HOLDLOCK) WHERE name = @name)
                BEGIN
                    INSERT INTO {s}.recurring_jobs ({RecurringColumns}, namespace)
                    VALUES ({RecurringValues}, NEXT VALUE FOR {s}.recurring_versions, @namespace);
                    SET @added = @@ROWCOUNT;
                END
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT @added;
            """;

        RecurringJobNamespace = $"SELECT namespace FROM {s}.recurring_jobs WHERE name = @name";

        // A trigger lands only while maintenance is off and the NextRunAt it read has come by the database's clock. Time
        // is the statement's, not the transaction's: the write runs after the locks it waited for. The new version is
        // drawn whether or not the write lands; a gap in the versions changes no comparison. One row with the version
        // written, or none when the write lost.
        ReplaceRecurringJob = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @version bigint = NEXT VALUE FOR {s}.recurring_versions;
            DECLARE @written int;
            BEGIN TRY
                UPDATE {s}.recurring_jobs
                SET origin = @origin, state = @state, state_before_orphan = @state_before_orphan, job_name = @job_name,
                    schedule = @schedule, time_mode = @time_mode, time_zone = @time_zone, misfire_policy = @misfire_policy,
                    overlap_policy = @overlap_policy, orphan_policy = @orphan_policy, allow_runtime_override = @allow_runtime_override,
                    payload = @payload, definition_hash = @definition_hash, next_run_at = @next_run_at,
                    max_queued_occurrences = @max_queued_occurrences, max_run_all_occurrences = @max_run_all_occurrences,
                    active_from = @active_from, active_until = @active_until, version = @version
                WHERE name = @name AND namespace = @namespace AND version = @read_version
                    AND (@lands_before IS NULL OR @now < @lands_before)
                    AND (@is_trigger = 0 OR ((SELECT maintenance_on FROM {s}.store_state) = 0 AND @read_next_run_at <= @now));
                SET @written = @@ROWCOUNT;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT @version WHERE @written = 1;
            """;

        RemoveRecurringJob = $"""
            DELETE FROM {s}.recurring_jobs
            WHERE name = @name AND namespace = @namespace AND version = @read_version
                AND (@lands_before IS NULL OR SYSUTCDATETIME() < @lands_before)
            """;

        // One range seek of the filtered index recurring_jobs_next_run (next_run_at, name) WHERE state = 0, in its order,
        // stopping after @max_count rows: the literal state is what lets the optimizer use the filtered index.
        GetDueRecurringJobs = $"""
            SELECT TOP (@max_count) {RecurringColumns}
            FROM {s}.recurring_jobs
            WHERE state = {Number(RecurringJobState.Active)} AND next_run_at <= SYSUTCDATETIME() AND namespace = @namespace
            ORDER BY next_run_at, name
            """;

        // One probe of the primary key.
        GetRecurringJob = $"SELECT {RecurringColumns} FROM {s}.recurring_jobs WHERE name = @name AND namespace = @namespace";

        // The dashboard's page of recurring jobs: a walk of the primary key from the cursor, which leads with the name and
        // so passes over other namespaces' jobs; recurring jobs are defined in code, so they are few. An index led by the
        // namespace would have to hold every column the page reads for the optimizer to read it rather than the key.
        // Recurring job names hold neither white space at their end nor a control character, so the binary collation's
        // padding changes no comparison.
        GetRecurringJobPage = $"""
            SELECT TOP (@max_count) {RecurringColumns}
            FROM {s}.recurring_jobs
            WHERE namespace = @namespace AND name > COALESCE(@after, N'')
            ORDER BY name
            """;

        // Takes the occurrences lock of the name @resource names, then reads the time, which the caller's transaction
        // judges by from then on, as PostgreSQL's now() is fixed for its transaction.
        TakeOccurrencesLock = $"""
            {_lockVariables}
            {TakeLockOn("@resource", "Exclusive")}
            SELECT SYSUTCDATETIME();
            """;

        // The occurrences of a name that a new one can find in the way or supersede: the waiting ones, and the started
        // ones whose job is stored and active (Unroutable included). Every other occurrence holds nothing back. The active
        // jobs are found first, then locked by their keys, which reads their latest committed state, before the caller
        // writes anything, so no other node moves one between this read and the decision; a job that finished while its
        // lock was waited for drops out. Locking them through the join itself could lock every row the plan reads. A job
        // only becomes an occurrence's active job under the name's occurrences lock, which the caller holds. The finding
        // reads the index of open occurrences alone, its filter the predicate, and leaves the namespace to the locking:
        // a lookup of the job's row would hold the index's key while it waited for a write finishing that job, which
        // needs the key to move the job out of the index, and SQL Server would end one of the two as a deadlock's victim.
        // Every read is sought, so a plan made on small tables touches no other name's rows, which a stalled write may hold.
        GetOpenOccurrences = $"""
            DECLARE @candidates TABLE (id bigint NOT NULL PRIMARY KEY);
            DECLARE @started TABLE (job_id bigint NOT NULL PRIMARY KEY, id bigint NOT NULL, state int NOT NULL, job_state int NOT NULL);
            INSERT INTO @candidates (id)
            SELECT j.id
            FROM {s}.recurring_occurrences AS o WITH (FORCESEEK)
            JOIN {s}.jobs AS j WITH (INDEX(jobs_open_occurrence), FORCESEEK) ON j.occurrence_id = o.id
            WHERE o.name = @name AND o.namespace = @namespace
                AND j.occurrence_id IS NOT NULL AND j.state IN ({active});

            INSERT INTO @started (job_id, id, state, job_state)
            SELECT j.id, o.id, o.state, j.state
            FROM @candidates AS c
            JOIN {s}.jobs AS j WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON j.id = c.id
            JOIN {s}.recurring_occurrences AS o WITH (FORCESEEK) ON o.id = j.occurrence_id
            WHERE j.state IN ({active}) AND j.namespace = @namespace;

            SELECT st.id, st.state, st.job_id, st.job_state FROM @started AS st
            UNION ALL
            SELECT o.id, o.state, NULL, NULL
            FROM {s}.recurring_occurrences AS o WITH (FORCESEEK)
            WHERE o.name = @name AND o.namespace = @namespace AND o.state = {waiting}
            ORDER BY 1;
            """;

        // Records the occurrence @id, skipped at @scheduled_for for @skip_reason, as the name's outcome, replacing the last
        // one, as RecordOutcomes records a finished job's: not while another namespace holds the name. The row is locked
        // as it is read, so two writes of one name take turns between the update and the insert.
        string RecordSkipped(string id, string scheduledFor) => $"""
            UPDATE r
                    SET kind = {Number(RecurringJobOutcomeKind.Skipped)}, occurrence_id = {id}, scheduled_for = {scheduledFor},
                        job_id = NULL, skip_reason = @skip_reason, at = @now, namespace = @namespace
                    FROM {s}.recurring_outcomes AS r WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
                    WHERE r.name = @name AND NOT EXISTS (
                        SELECT 1 FROM {s}.recurring_jobs AS holder WITH (FORCESEEK) WHERE holder.name = @name AND holder.namespace <> @namespace);

                    INSERT INTO {s}.recurring_outcomes (name, kind, occurrence_id, scheduled_for, job_id, skip_reason, at, namespace)
                    SELECT @name, {Number(RecurringJobOutcomeKind.Skipped)}, {id}, {scheduledFor}, NULL, @skip_reason, @now, @namespace
                    WHERE NOT EXISTS (SELECT 1 FROM {s}.recurring_outcomes AS r WITH (UPDLOCK, HOLDLOCK, FORCESEEK) WHERE r.name = @name);
            """;

        // A waiting occurrence keeps its job; a skipped one records the name's outcome in the same batch. Times are the
        // transaction's, @at. One row: the occurrence's id and the time it is scheduled for.
        InsertOccurrence = $"""
            DECLARE @now datetime2(7) = COALESCE(@at, SYSUTCDATETIME());
            DECLARE @id bigint, @scheduled datetime2(7) = COALESCE(@scheduled_for, @now);
            BEGIN TRY
                INSERT INTO {s}.recurring_occurrences (name, state, skip_reason, scheduled_for, job_name, payload, queue,
                    priority, max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state,
                    concurrency_key, rate_limit_key, long_running, tags, correlation_id, parameters, namespace)
                VALUES (@name, @state, @skip_reason, @scheduled, @job_name, @payload, @queue,
                    @priority, @max_attempts, @retry_delay_ticks, @timeout_ticks, @parent_id, @trace_parent, @trace_state,
                    @concurrency_key, @rate_limit_key, @long_running, @tags, @correlation_id, @parameters, @namespace);
                SET @id = SCOPE_IDENTITY();

                IF @state = {skipped}
                BEGIN
                    {RecordSkipped("@id", "@scheduled")}
                END
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT @id, @scheduled;
            """;

        GetWaitingOccurrenceJob = $"""
            SELECT scheduled_for, job_name, payload, queue, priority, max_attempts, retry_delay_ticks, timeout_ticks,
                parent_id, trace_parent, trace_state, concurrency_key, rate_limit_key, COALESCE(long_running, CAST(0 AS bit)),
                COALESCE(tags, N'{StoreJson.EmptyArray}'), correlation_id, COALESCE(parameters, N'{StoreJson.EmptyObject}')
            FROM {s}.recurring_occurrences
            WHERE id = @occurrence_id AND namespace = @namespace AND state = {waiting}
            """;

        // Enqueues the occurrence's job, as CreateJob enqueues one without a time, at the transaction's time @at, and
        // records the occurrence started with it. The occurrence's row was written by an earlier statement of the caller's
        // transaction. The start's position among the alert events, start_xact, is @@DBTS taken after the job's insert,
        // so it is at or above the rowversion this transaction used for the job (see the migration). One row: the job.
        StartOccurrence = $"""
            DECLARE @now datetime2(7) = COALESCE(@at, SYSUTCDATETIME());
            DECLARE @created bigint, @order bigint;
            BEGIN TRY
                SET @order = NEXT VALUE FOR {s}.enqueue_order;
                INSERT INTO {s}.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order,
                    max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, occurrence_id,
                    concurrency_key, rate_limit_key, long_running, tags, correlation_id, parameters, namespace)
                VALUES (@name, @queue, @priority, {enqueued}, @payload, @now, @now, @order,
                    @max_attempts, @retry_delay_ticks, @timeout_ticks, @parent_id, @trace_parent, @trace_state, @occurrence_id,
                    @concurrency_key, @rate_limit_key, @long_running, @tags, @correlation_id, @parameters, @namespace);
                SET @created = SCOPE_IDENTITY();

                UPDATE {s}.recurring_occurrences
                SET state = {Number(RecurringOccurrenceState.Started)}, job_id = @created, start_xact = CAST(@@DBTS AS bigint), job_name = NULL, payload = NULL,
                    queue = NULL, priority = NULL, max_attempts = NULL, retry_delay_ticks = NULL, timeout_ticks = NULL,
                    parent_id = NULL, trace_parent = NULL, trace_state = NULL, concurrency_key = NULL, rate_limit_key = NULL,
                    long_running = NULL, tags = NULL, correlation_id = NULL, parameters = NULL
                WHERE id = @occurrence_id AND namespace = @namespace;

                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                VALUES (@created, NULL, {enqueued}, @now, @node, {Number(JobTransitionReason.Created)});

                {IndexCreated("(SELECT @created AS id, @tags AS tags, @correlation_id AS correlation_id) AS c")}
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT {JobColumns("j")} FROM {s}.jobs AS j WHERE j.id = @created;
            """;

        // Skips the name's waiting occurrences, oldest first, and records the last one skipped as the name's outcome, at
        // the transaction's time @at. One result: the occurrences skipped, oldest first.
        SkipWaitingOccurrences = $"""
            DECLARE @now datetime2(7) = COALESCE(@at, SYSUTCDATETIME());
            DECLARE @last bigint, @last_for datetime2(7);
            DECLARE @skipped TABLE (id bigint NOT NULL PRIMARY KEY, scheduled_for datetime2(7) NOT NULL);
            BEGIN TRY
                UPDATE o
                SET state = {skipped}, skip_reason = @skip_reason, job_name = NULL, payload = NULL, queue = NULL, priority = NULL,
                    max_attempts = NULL, retry_delay_ticks = NULL, timeout_ticks = NULL, parent_id = NULL, trace_parent = NULL,
                    trace_state = NULL, concurrency_key = NULL, rate_limit_key = NULL, long_running = NULL, tags = NULL,
                    correlation_id = NULL, parameters = NULL
                OUTPUT inserted.id, inserted.scheduled_for INTO @skipped (id, scheduled_for)
                FROM {s}.recurring_occurrences AS o
                JOIN (
                    SELECT TOP (@max_count) w.id
                    FROM {s}.recurring_occurrences AS w
                    WHERE w.name = @name AND w.namespace = @namespace AND w.state = {waiting}
                    ORDER BY w.id
                ) AS w ON w.id = o.id;

                SELECT TOP (1) @last = k.id, @last_for = k.scheduled_for FROM @skipped AS k ORDER BY k.id DESC;
                IF @last IS NOT NULL
                BEGIN
                    {RecordSkipped("@last", "@last_for")}
                END
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT k.id, k.scheduled_for FROM @skipped AS k ORDER BY k.id;
            """;

        GetNamesWithWaitingOccurrences = $"""
            SELECT DISTINCT name FROM {s}.recurring_occurrences
            WHERE state = {waiting} AND namespace = @namespace
            ORDER BY name
            """;

        RecurringJobExists = $"""
            SELECT CASE WHEN EXISTS (SELECT 1 FROM {s}.recurring_jobs WHERE name = @name AND namespace = @namespace)
                THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
            """;

        GetOccurrences = $"""
            SELECT id, state, scheduled_for, job_id, skip_reason
            FROM {s}.recurring_occurrences
            WHERE name = @name AND namespace = @namespace
            ORDER BY id
            """;

        // The newest occurrences first, by the (name, id) index, then each one's job and its latest attempt by
        // job_transitions (job_id, id): the latest transition into Processing and the first out of it after that. The
        // index is a FORCESEEK: for a job holding most occurrences the optimizer walks the primary key from the newest
        // instead, a plan that, cached, reads every other job's occurrences for a job with few.
        GetLatestOccurrences = $"""
            SELECT o.id, o.state, o.scheduled_for, o.job_id, o.skip_reason, j.state, attempt.started_at, attempt.ended_at
            FROM (
                SELECT TOP (@max_count) id, state, scheduled_for, job_id, skip_reason
                FROM {s}.recurring_occurrences WITH (FORCESEEK)
                WHERE name = @name AND namespace = @namespace
                ORDER BY id DESC
            ) AS o
            LEFT JOIN {s}.jobs AS j ON j.id = o.job_id AND j.namespace = @namespace
            OUTER APPLY (
                SELECT TOP (1) started.at AS started_at, (
                    SELECT TOP (1) ended.at FROM {s}.job_transitions AS ended
                    WHERE ended.job_id = j.id AND ended.id > started.id AND ended.from_state = {processing}
                    ORDER BY ended.id) AS ended_at
                FROM {s}.job_transitions AS started
                WHERE started.job_id = j.id AND started.to_state = {processing}
                ORDER BY started.id DESC
            ) AS attempt
            ORDER BY o.id DESC
            """;

        GetLastOutcome = $"""
            SELECT kind, occurrence_id, scheduled_for, job_id, skip_reason, at
            FROM {s}.recurring_outcomes
            WHERE name = @name AND namespace = @namespace
            """;

        // A seek of the primary key per name of the JSON list @names.
        GetLastOutcomes = $"""
            SELECT kind, occurrence_id, scheduled_for, job_id, skip_reason, at, name
            FROM {s}.recurring_outcomes
            WHERE name IN {JsonTexts("@names", NewJob.MaxNameLength)} AND namespace = @namespace
            """;

        // The occurrences are JSON arrays, one element per occurrence in each: ids, states, skip reasons (null for none),
        // the times they were scheduled for in .NET ticks, and job ids (null for none). The record's position among the
        // alert events, event_xact, is the rowversion its insert used, copied by the next statement of the caller's
        // transaction, which reads the value before its own update moves it (see the migration). One row: the record's
        // id and when it was recorded, the transaction's time @at.
        InsertMiss = $"""
            DECLARE @miss TABLE (id bigint NOT NULL, recorded_at datetime2(7) NOT NULL);
            BEGIN TRY
                INSERT INTO {s}.recurring_misses (name, first_missed, last_missed, missed_count, dropped_count, dropped_by,
                    recorded_at, occurrence_ids, occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids,
                    namespace)
                OUTPUT inserted.id, inserted.recorded_at INTO @miss (id, recorded_at)
                VALUES (@name, @first_missed, @last_missed, @missed_count, @dropped_count, @dropped_by, COALESCE(@at, SYSUTCDATETIME()),
                    @occurrence_ids, @occurrence_states, @occurrence_skip_reasons, @occurrence_scheduled_for, @occurrence_job_ids,
                    @namespace);

                UPDATE m SET event_xact = CAST(m.xact AS bigint)
                FROM {s}.recurring_misses AS m
                JOIN @miss AS i ON i.id = m.id;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT id, recorded_at FROM @miss;
            """;

        GetMisses = $"""
            SELECT TOP (@max_count) id, name, first_missed, last_missed, missed_count, dropped_count, dropped_by, recorded_at,
                occurrence_ids, occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids
            FROM {s}.recurring_misses
            WHERE id > @after AND namespace = @namespace
            ORDER BY id
            """;

        // Each record is locked as it is read, skipping any another caller holds, so callers on several nodes at once
        // remove each one once. One row: how many were removed. The walk seeks recurring_misses_recorded by FORCESEEK: the
        // cutoff is a variable, so the optimizer guesses it covers a third of the records and scans them all on each run.
        RemoveExpiredMisses = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @now_ticks bigint = {Ticks("@now")};
            DECLARE @before datetime2(7) = CASE WHEN @retention < @now_ticks THEN {FromTicks("@now_ticks - @retention")} ELSE {TickZero} END;
            WITH expired AS (
                SELECT TOP (@max_count) m.id
                FROM {s}.recurring_misses AS m WITH (UPDLOCK, READPAST, ROWLOCK, FORCESEEK)
                WHERE m.recorded_at < @before AND m.namespace = @namespace
                ORDER BY m.recorded_at, m.id)
            DELETE FROM expired;
            SELECT @@ROWCOUNT;
            """;
    }

    /// <summary>The table that holds the schema version, for a check that it exists.</summary>
    public string StoreStateTable { get; }

    /// <summary>The recurring jobs' table, for a check that it exists.</summary>
    public string RecurringJobsTable { get; }

    public string StoredVersion { get; }

    /// <summary>Creates a job, or finds the active holder of its key, in a transaction the store opens.</summary>
    public string CreateJob { get; }

    /// <summary>Creates a job, or finds the active holder of its key, in the application's transaction.</summary>
    public string CreateJobInTransaction { get; }

    public string CreateJobs { get; }

    public string GetJob { get; }

    public string PromoteDueJobs { get; }

    /// <summary>Takes the controls lock exclusively, for the rest of the caller's transaction.</summary>
    public string TakeControlsExclusive { get; }

    public string HasClaimableJob { get; }

    public string ClaimJob { get; }

    public string ClaimJobById { get; }

    public string RenewLease { get; }

    public string GetJobHistory { get; }

    public string GetQueue { get; }

    public string UpsertQueue { get; }

    public string DeleteQueue { get; }

    public string SetMaintenance { get; }

    public string GetProcessingControls { get; }

    public string AddIndexEntry { get; }

    /// <summary>Adds a tag to a job its attempt holds, and files it in the secondary index.</summary>
    public string AddJobTag { get; }

    public string RemoveIndexEntry { get; }

    public string QueryIndex { get; }

    public string CountIndex { get; }

    public string GetThrottle { get; }

    public string UpsertThrottle { get; }

    public string DeleteThrottle { get; }

    /// <summary>Forgets a key's recorded starts, once its rate limit is removed.</summary>
    public string DeleteThrottleStarts { get; }

    public string GetThrottles { get; }

    public string MarkJobSucceeded { get; }

    public string MarkJobSucceededWithResult { get; }

    public string GetJobResult { get; }

    public string MarkJobFailed { get; }

    public string RecoverExpiredLeases { get; }

    public string ReleaseJob { get; }

    public string CancelJob { get; }

    public string GetCancellationRequests { get; }

    public string MarkJobCancelled { get; }

    public string RecordDetachment { get; }

    public string RequeueJob { get; }

    /// <summary><see cref="QueryDeadLetteredJobs"/> for one tag, driven by the tag's index entries.</summary>
    public string QueryDeadLetteredJobsByTag { get; }

    public string DeleteJob { get; }

    public string RemoveExpiredJobs { get; }

    /// <summary>Locks a continuation's parent and its awaiting ancestors before the continuation is stored.</summary>
    public string LockContinuationParent { get; }

    /// <summary>Stores continuations, chain steps or a batch's jobs, each in the state its caller decided.</summary>
    public string StoreJobs { get; }

    /// <summary>Stores a new batch, open and with no member counted yet, in the caller's transaction.</summary>
    public string InsertBatch { get; }

    /// <summary>Records how many members a new batch was created with and the state that leaves it in.</summary>
    public string SetBatchMembers { get; }

    public string GetBatch { get; }

    /// <summary>Locks the batches retention removes next, with their stored members, for <see cref="RemoveBatches"/>.</summary>
    public string LockRemovableBatches { get; }

    /// <summary>Removes the locked batches that still qualify, with their stored members.</summary>
    public string RemoveBatches { get; }

    public string AppendJobLog { get; }

    public string GetJobLog { get; }

    public string SetJobProgress { get; }

    public string RecordHeartbeat { get; }

    public string RecordNodeStopped { get; }

    /// <summary>Stores a new active API key unless its namespace holds its name or its hash; one row, 1 when stored, else 0.</summary>
    public string CreateApiKey { get; }

    public string FindApiKey { get; }

    /// <summary>The namespace's API keys by name, read under locks held to the end, so from one state.</summary>
    public string GetApiKeys { get; }

    /// <summary>The namespace's API keys after <c>@after</c> (null for the first), by name, at most <c>@max_count</c>.</summary>
    public string GetApiKeyPage { get; }

    /// <summary>The namespace's API key named <c>@name</c>; no row for none.</summary>
    public string FindApiKeyByName { get; }

    /// <summary>Revokes an active API key; one row, the <see cref="ApiKeyRevocationOutcome"/>.</summary>
    public string RevokeApiKey { get; }

    /// <summary>Marks the namespace's active API keys whose expiry is at or before <c>@now</c> expired, in one statement.</summary>
    public string ExpireApiKeys { get; }

    /// <summary>Stores a node sample unless the namespace holds one of its node and time; nothing else changes.</summary>
    public string WriteNodeSample { get; }

    /// <summary>The namespace's samples taken at or after <c>@since</c>, by node in the binary collation and then time.</summary>
    public string GetNodeSamples { get; }

    /// <summary><see cref="GetNodeSamples"/> of the nodes of the JSON list <c>@nodes</c> only.</summary>
    public string GetSamplesOfNodes { get; }

    /// <summary>Removes up to <c>@max_count</c> of the namespace's samples taken before <c>@before</c>; the rows affected count them.</summary>
    public string RemoveNodeSamples { get; }

    /// <summary>Stores a launch and removes the namespace's launches past the newest <c>@keep</c>, in one step; one row, the launch's id.</summary>
    public string RecordLaunch { get; }

    /// <summary>The namespace's newest <c>@max_count</c> launches, newest first, read under locks held to the end, so from one state.</summary>
    public string GetLaunches { get; }

    /// <summary>
    /// The namespace's tags after <c>@after</c> (null for the first), in job_index's key order: up to <c>@size</c> rows of
    /// tag, entries, succeeded and dead-lettered jobs, then one more tag, whose counts are not read, when another follows.
    /// </summary>
    public string GetTagSummaries { get; }

    /// <summary>
    /// The throttle keys after <c>@after</c> (null for the first), ordinally, at most <c>@max_count</c>: each key, its
    /// settings, how many processing jobs of every namespace hold it, the namespace's first holders' ids as a
    /// comma-separated list (null for none), and how many of the namespace's enqueued jobs wait for it and since when.
    /// </summary>
    public string GetThrottleKeys { get; }

    public string ReturnUnroutableJobs { get; }

    /// <summary>Marks the stale jobs no live node of the namespace routes, holding the nodes table against heartbeats.</summary>
    public string MarkUnroutableJobs { get; }

    public string GetNodes { get; }

    /// <summary>
    /// The namespace's nodes after <c>@after</c> (null for the first) with a heartbeat at or after <c>@heartbeat_since</c>
    /// or a sample at or after <c>@sample_since</c> (null for none), by node in binary order, at most <c>@max_count</c>: each
    /// node, then its record in <see cref="GetNodes"/>'s other columns, null for a node without one.
    /// </summary>
    public string GetSeenNodePage { get; }

    /// <summary>The latest heartbeat of the namespace's nodes, and of those of a release before namespaces when <c>@unnamed</c>; null for none.</summary>
    public string GetLatestHeartbeat { get; }

    public string GetSchedulingLag { get; }

    public string GetQueueDepths { get; }

    /// <summary>
    /// The queues after <c>@after</c> (null for the first), at most <c>@max_count</c>, that hold an enqueued job of the
    /// namespace or have a setting: each queue, its enqueued jobs of the namespace, whether it is paused and its limit.
    /// </summary>
    public string GetQueuePage { get; }

    public string GetJobCounts { get; }

    /// <summary><see cref="QueryJobs"/> for a tag or a correlation id, driven by that value's index entries.</summary>
    public string QueryJobsByIndex { get; }

    public string GetRecurringJobs { get; }

    public string AddRecurringJob { get; }

    /// <summary>The namespace that holds a recurring job name, whichever it is.</summary>
    public string RecurringJobNamespace { get; }

    public string ReplaceRecurringJob { get; }

    public string RemoveRecurringJob { get; }

    public string GetDueRecurringJobs { get; }

    /// <summary>The namespace's recurring jobs after <c>@after</c> (null for the first), by name, at most <c>@max_count</c>.</summary>
    public string GetRecurringJobPage { get; }

    /// <summary>The namespace's recurring job named <c>@name</c>; no row for none.</summary>
    public string GetRecurringJob { get; }

    /// <summary>Takes the controls lock shared, for the rest of the caller's transaction.</summary>
    public string TakeControlsShared { get; }

    public string TakeOccurrencesLock { get; }

    public string GetOpenOccurrences { get; }

    public string InsertOccurrence { get; }

    public string GetWaitingOccurrenceJob { get; }

    public string StartOccurrence { get; }

    public string SkipWaitingOccurrences { get; }

    public string GetNamesWithWaitingOccurrences { get; }

    public string RecurringJobExists { get; }

    public string GetOccurrences { get; }

    public string GetLatestOccurrences { get; }

    public string GetLastOutcome { get; }

    /// <summary>The outcomes of the names of the JSON list <c>@names</c> held by the namespace, in <see cref="GetLastOutcome"/>'s columns and then the name.</summary>
    public string GetLastOutcomes { get; }

    public string InsertMiss { get; }

    public string GetMisses { get; }

    public string RemoveExpiredMisses { get; }

    /// <summary>
    /// The variables <see cref="TakeLock"/> writes to, declared once at the start of a batch that takes a lock. A batch's
    /// variables are its own, so every batch declares them again.
    /// </summary>
    private const string _lockVariables = "DECLARE @lock_result int, @lock_message nvarchar(400);";

    // The variables ClaimPicked writes to.
    private const string _claimVariables =
        "DECLARE @token_value bigint, @lease_token nvarchar(64), @rate_key nvarchar(200), @rate_limit int;";

    /// <summary>
    /// Whether the error a CATCH block handles is a lost race on the unique index over the active jobs' keys: only that
    /// one is worth running again. A batch sets <c>@writing_job</c> to 1 just before each statement that writes a jobs row
    /// with its key, and to 0 just after. The jobs' identity never repeats, so the only unique index such a statement can
    /// violate is jobs_unique_key; the error's text is not read, as SQL Server writes it in the session's language.
    /// </summary>
    private const string _isLostKeyRace = "ERROR_NUMBER() IN (2601, 2627) AND @writing_job = 1";

    /// <summary>
    /// Fails a batch with <see cref="LostKeyRaceError"/>, for a lost race the batch itself cannot run again; the caller
    /// runs it again.
    /// </summary>
    private static string ThrowLostKeyRace => string.Create(
        CultureInfo.InvariantCulture,
        $"THROW {LostKeyRaceError}, N'A create or requeue lost the unique key of the active jobs to a job it could not see yet.', 1;");

    /// <summary>
    /// Takes a transaction-owned application lock on <paramref name="resource"/>, waiting for it without a limit, and
    /// fails the batch with sp_getapplock's result when it is refused: with <see cref="AppLockDeadlockError"/> for a
    /// deadlock's victim, with <see cref="AppLockRefusedError"/> when cancelled or for an error. The batch declares
    /// <see cref="_lockVariables"/>.
    /// </summary>
    private static string TakeLock(string resource, string mode) => TakeLockOn($"N'{resource}'", mode);

    /// <summary>
    /// <see cref="TakeLock"/> on the resource an expression names, such as a parameter, for a resource that is not fixed
    /// for the schema.
    /// </summary>
    private static string TakeLockOn(string resource, string mode) => $"""
        EXEC @lock_result = sp_getapplock @Resource = {resource}, @LockMode = '{mode}', @LockOwner = 'Transaction', @LockTimeout = -1;
                IF @lock_result < 0
                BEGIN
                    SET @lock_message = CONCAT(N'SQL Server refused the application lock "', {resource}, N'" with sp_getapplock''s result ', @lock_result, N'.');
                    IF @lock_result = -3
                        THROW {AppLockDeadlockError}, @lock_message, 1;
                    THROW {AppLockRefusedError}, @lock_message, 1;
                END
        """;

    /// <summary>
    /// Claims the job a pick put in <c>@id</c>, if any: the lease from the sequence, the Claimed transition, and, for a
    /// job whose rate-limit key has a rate limit, a recorded start, keeping the key's latest rate_limit starts. The batch
    /// declares <see cref="_claimVariables"/> and has <c>@now</c>, <c>@now_ticks</c> and <c>@lease</c>.
    /// </summary>
    private static string ClaimPicked(string s) => $"""
        IF @id IS NOT NULL
                BEGIN
                    SET @token_value = NEXT VALUE FOR {s}.lease_tokens;
                    SET @lease_token = {IdText("@token_value")};
                    UPDATE {s}.jobs
                    SET state = {Number(JobState.Processing)}, attempt = attempt + 1, lease_owner = @node, lease_token = @lease_token,
                        lease_expires_at = {FromTicks("@now_ticks + @lease")}
                    WHERE id = @id;

                    INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason, lease_token)
                    VALUES (@id, {Number(JobState.Enqueued)}, {Number(JobState.Processing)}, @now, @node, {Number(JobTransitionReason.Claimed)}, @lease_token);

                    SELECT @rate_key = t.[key], @rate_limit = t.rate_limit
                    FROM {s}.jobs AS j
                    JOIN {s}.throttles AS t ON t.[key] = j.rate_limit_key AND t.rate_limit IS NOT NULL
                    WHERE j.id = @id;

                    IF @rate_key IS NOT NULL
                    BEGIN
                        INSERT INTO {s}.throttle_starts ([key], started_at) VALUES (@rate_key, @now);
                        WITH kept AS (
                            SELECT ROW_NUMBER() OVER (ORDER BY st.started_at DESC, st.id DESC) AS position
                            FROM {s}.throttle_starts AS st
                            WHERE st.[key] = @rate_key)
                        DELETE FROM kept WHERE position > @rate_limit;
                    END
                END
        """;

    /// <summary>
    /// The claim's one row: whether the lease fits, then the claimed job or nulls, then how long it waited in Enqueued in
    /// ticks, then <paramref name="trailing"/>.
    /// </summary>
    private static string ClaimResult(string s, string trailing) => $"""
        SELECT @fits AS fits, {JobColumns("j")},
                CASE WHEN j.enqueued_at IS NULL OR j.enqueued_at >= @now THEN CAST(0 AS bigint) ELSE @now_ticks - {Ticks("j.enqueued_at")} END AS waited_ticks{trailing}
            FROM (SELECT 1 AS one) AS o
            LEFT JOIN {s}.jobs AS j ON j.id = @id;
        """;

    /// <summary>
    /// A rate-limit key's throttle row is exhausted while as many starts as its limit lie in its window, by
    /// <c>@now</c>: a sliding window is the window up to now, a start exactly one window ago no longer in it; a fixed one
    /// starts at the last multiple of the window since the Unix epoch.
    /// </summary>
    public static string RateExhausted(string s, string throttle) => $"""
        {throttle}.rate_limit IS NOT NULL
                    AND (SELECT COUNT(*) FROM {s}.throttle_starts AS st
                        WHERE st.[key] = {throttle}.[key] AND st.started_at >= CASE WHEN {throttle}.sliding = 1
                            THEN {FromTicks($"@now_ticks - {throttle}.window_ticks + 1")}
                            ELSE {FromTicks($"@now_ticks - (@now_ticks - {_unixEpochTicks}) % {throttle}.window_ticks")} END
                    ) >= {throttle}.rate_limit
        """;

    /// <summary>
    /// The jobs list for the criteria of <paramref name="query"/> other than a tag and a correlation id, newest first: up
    /// to <c>@size</c> jobs of the namespace below <c>@after_id</c> when <paramref name="afterId"/>, of the state
    /// <c>@state</c>, the name <c>@name</c> (one name) or one of <c>@names</c> (several), the queue <c>@queue</c>, the
    /// parent <c>@parent_id</c> and created from <c>@from</c> and before <c>@before</c>, each only where the query gives
    /// it. Jobs whose rows another session holds are passed over.
    /// </summary>
    /// <remarks>
    /// One criterion leads, the first given of the parent, the names, the queue, the state and the creation time: its
    /// index is walked newest first (j) and each job probed by id (r) for the rest, until the page is full. FORCE ORDER
    /// and LOOP JOIN keep that shape: left to choose, the optimizer walked the primary key or crossed two indexes, and a
    /// filter whose jobs were few, old or of another namespace read the whole table. Neither names an index, so the
    /// statement also runs on a schema without the dashboard's indexes. The parent's index holds no namespace, so the
    /// probe judges it. A creation time range is read in creation order and its ids below the cursor sorted, as ids rise
    /// with creation time, which the optimizer does not know; the derived table's TOP and order keep the cursor out of
    /// that read, making it a seek of jobs_by_created; a broad range reads every job in it. NO_PERFORMANCE_SPOOL: a spool
    /// under the probe read every job below the cursor for each job walked. RECOMPILE plans each request for its values,
    /// as a dashboard read runs once per request. A job another session holds when it is probed is passed over.
    /// </remarks>
    public string QueryJobs(JobQuery query, int nameCount, bool afterId)
    {
        ArgumentNullException.ThrowIfNull(query);
        var created = query.CreatedFrom is not null || query.CreatedBefore is not null;
        var lead = query.ParentId is not null ? Lead.Parent
            : nameCount > 0 ? Lead.Names
            : query.Queue is not null ? Lead.Queue
            : query.State is not null ? Lead.State
            : created ? Lead.Created
            : Lead.None;
        string On(Lead criterion) => criterion == lead ? "j" : "r";

        var walk = new List<string> { $"j.{_dashboardFilter}" };
        var probe = new List<string> { "r.id = j.id" };
        if (lead == Lead.Parent)
        {
            probe.Add("r.namespace = @namespace");
        }
        else
        {
            walk.Add("j.namespace = @namespace");
        }

        var cursor = lead == Lead.Created ? new List<string>() : walk;
        if (afterId)
        {
            cursor.Add("j.id < @after_id");
        }

        if (query.ParentId is not null)
        {
            // The parent's index holds only jobs that have one, which the optimizer matches by this filter.
            walk.Add("j.parent_id = @parent_id AND j.parent_id IS NOT NULL");
        }

        if (nameCount == 1)
        {
            (lead == Lead.Names ? walk : probe).Add($"{On(Lead.Names)}.name = @name");
        }
        else if (nameCount > 1 && lead != Lead.Names)
        {
            probe.Add($"r.name IN {JsonTexts("@names", NewJob.MaxNameLength)}");
        }

        if (query.Queue is not null)
        {
            (lead == Lead.Queue ? walk : probe).Add($"{On(Lead.Queue)}.queue = @queue");
        }

        if (query.State is not null)
        {
            (lead == Lead.State ? walk : probe).Add($"{On(Lead.State)}.state = @state");
        }

        AddRange(lead == Lead.Created ? walk : probe, $"{On(Lead.Created)}.created_at", query.CreatedFrom is not null, query.CreatedBefore is not null);

        // With the namespace alone the walk is the primary key's, which holds the page's columns itself.
        var probed = lead == Lead.None ? string.Empty : $"JOIN {_schema}.jobs AS r WITH (READPAST) ON {string.Join("\n    AND ", probe)}";
        var walked = lead == Lead.Created
            ? $"""
                (
                    SELECT TOP (9223372036854775807) j.id
                    FROM {_schema}.jobs AS j WITH (READPAST)
                    WHERE {string.Join("\n    AND ", walk)}
                    ORDER BY j.created_at
                ) AS j
                """
            : Walked(nameCount > 1 && lead == Lead.Names);
        var filters = lead == Lead.Created ? cursor : walk;
        return $"""
            SELECT TOP (@size) {SummaryColumns(lead == Lead.None ? "j" : "r")}
            FROM {walked}
            {probed}
            {(filters.Count == 0 ? string.Empty : $"WHERE {string.Join("\n    AND ", filters)}")}
            ORDER BY j.id DESC
            OPTION (RECOMPILE, LOOP JOIN, FORCE ORDER, NO_PERFORMANCE_SPOOL)
            """;
    }

    /// <summary>
    /// The dead-lettered jobs of the namespace <paramref name="query"/> matches, for a query without a tag, oldest id
    /// first: up to <c>@size</c> above <c>@after_id</c> when <paramref name="afterId"/>, of the name <c>@name</c> (one
    /// name) or one of <c>@names</c> (several), the queue <c>@queue</c>, and dead-lettered from <c>@from</c> and before
    /// <c>@before</c>, each only where the query gives it.
    /// </summary>
    /// <remarks>
    /// Composed and recompiled as <see cref="QueryJobs"/> is, and for the same reason. The page reads only ids, so the
    /// optimizer walks jobs_by_state's dead letters from the cursor, or crosses them with a name's or a queue's entries,
    /// reading indexes alone. Several names are read first, then each name's dead letters by a seek, as the optimizer
    /// otherwise scanned the table for them. A dead-lettered job's latest transition is the one into DeadLettered: with
    /// a start of the time range the page reads that range's transitions into DeadLettered from job_transitions_finished,
    /// which a recent window keeps few, keeping each that is its job's latest, rather than walk every dead letter that
    /// came before the range; with only an end each dead letter walked probes its latest transition. FORCE ORDER keeps
    /// the names or the transitions first, and LOOP JOIN each name's dead letters a seek; neither names an index, so the
    /// statement runs on a schema without the dashboard's indexes too. Rows another session holds are passed over, as in
    /// <see cref="QueryDeadLetteredJobsByTag"/>.
    /// </remarks>
    public string QueryDeadLetteredJobs(DeadLetterQuery query, int nameCount, bool afterId)
    {
        ArgumentNullException.ThrowIfNull(query);
        var deadLettered = Number(JobState.DeadLettered);
        var filters = new List<string> { $"j.namespace = @namespace AND j.state = {deadLettered} AND j.{_dashboardFilter}" };
        if (afterId)
        {
            filters.Add("j.id > @after_id");
        }

        var byTransitions = query.DeadLetteredFrom is not null;
        if (nameCount == 1)
        {
            filters.Add("j.name = @name");
        }
        else if (nameCount > 1 && byTransitions)
        {
            filters.Add($"j.name IN {JsonTexts("@names", NewJob.MaxNameLength)}");
        }

        if (query.Queue is not null)
        {
            filters.Add("j.queue = @queue");
        }

        string jobs;
        if (byTransitions || query.DeadLetteredBefore is not null)
        {
            var range = new List<string>();
            AddRange(range, "t.at", query.DeadLetteredFrom is not null, query.DeadLetteredBefore is not null);
            var transition = $"""
                t.to_state IN ({FinishedStates}) AND t.to_state = {deadLettered} AND {string.Join(" AND ", range)}
                    AND t.id = (SELECT TOP (1) l.id FROM {_schema}.job_transitions AS l WHERE l.job_id = j.id ORDER BY l.id DESC)
                """;
            filters.Add(byTransitions ? transition : $"EXISTS (SELECT 1 FROM {_schema}.job_transitions AS t WHERE t.job_id = j.id AND {transition})");
        }

        if (byTransitions)
        {
            jobs = $"""
                {_schema}.job_transitions AS t WITH (READPAST)
                JOIN {_schema}.jobs AS j WITH (READPAST) ON j.id = t.job_id
                """;
        }
        else
        {
            jobs = Walked(nameCount > 1);
        }

        return $"""
            SELECT TOP (@size) j.id
            FROM {jobs}
            WHERE {string.Join("\n    AND ", filters)}
            ORDER BY j.id
            OPTION (RECOMPILE{(byTransitions ? ", FORCE ORDER" : nameCount > 1 ? ", LOOP JOIN, FORCE ORDER" : string.Empty)})
            """;
    }

    /// <summary>The criterion of the jobs list whose index the page walks.</summary>
    private enum Lead
    {
        None = 0,
        Parent = 1,
        Names = 2,
        Queue = 3,
        State = 4,
        Created = 5,
    }

    /// <summary>
    /// The jobs a page walks (j): the table, or, for several names, the names first and each name's jobs by a seek.
    /// </summary>
    private string Walked(bool names) => names
        ? $"""
            (SELECT DISTINCT CAST(x.value AS nvarchar({NewJob.MaxNameLength})) COLLATE {Binary} AS name FROM OPENJSON(@names) AS x) AS n
            JOIN {_schema}.jobs AS j WITH (READPAST) ON j.name = n.name
            """
        : $"{_schema}.jobs AS j WITH (READPAST)";

    /// <summary>The finished states, as job_transitions_finished's filter names them.</summary>
    private static string FinishedStates =>
        string.Join(", ", Number(JobState.Succeeded), Number(JobState.DeadLettered), Number(JobState.Cancelled));

    private static void AddRange(List<string> filters, string column, bool from, bool before)
    {
        if (from)
        {
            filters.Add($"{column} >= @from");
        }

        if (before)
        {
            filters.Add($"{column} < @before");
        }
    }

    /// <summary>
    /// The job columns in the order <see cref="SqlServerJobStore"/> reads them, <see cref="JobColumnCount"/> of them;
    /// retry delays, parameters and tags as JSON text. The occurrence id is there for the statements that record an
    /// occurrence's outcome.
    /// </summary>
    private static string JobColumns(string alias) =>
        $"{alias}.id, {alias}.name, {alias}.queue, {alias}.priority, {alias}.state, {alias}.payload, {alias}.created_at, " +
        $"{alias}.scheduled_at, {alias}.retry_at, {alias}.attempt, {alias}.max_attempts, {alias}.retry_delay_ticks, " +
        $"{alias}.timeout_ticks, {alias}.lease_owner, {alias}.lease_expires_at, {alias}.parent_id, {alias}.trace_parent, " +
        $"{alias}.trace_state, {alias}.parameters, {alias}.cancel_requested, {alias}.lease_token, " +
        $"{alias}.unique_key, {alias}.occurrence_id, {alias}.continuation_condition, {alias}.concurrency_key, " +
        $"{alias}.rate_limit_key, {alias}.long_running, {alias}.batch_id, {alias}.tags, {alias}.correlation_id, " +
        $"{alias}.progress, {alias}.progress_message, {alias}.progress_attempt, {alias}.progress_at";

    /// <summary>The batch columns in the order <see cref="SqlServerJobStore"/> reads them, <see cref="BatchColumnCount"/> of them.</summary>
    private static string BatchColumns(string alias) =>
        $"{alias}.id, {alias}.name, {alias}.state, {alias}.member_count, {alias}.created_at";

    /// <summary>
    /// The columns of a job's summary in the order <see cref="SqlServerJobStore"/> reads them: no payload or parameters,
    /// whose size has no bound. The progress columns close the list, in <see cref="JobColumns"/>'s order.
    /// </summary>
    private static string SummaryColumns(string alias) =>
        $"{alias}.id, {alias}.name, {alias}.queue, {alias}.priority, {alias}.state, {alias}.created_at, " +
        $"{alias}.scheduled_at, {alias}.retry_at, {alias}.attempt, {alias}.max_attempts, {alias}.parent_id, " +
        $"{alias}.progress, {alias}.progress_message, {alias}.progress_attempt, {alias}.progress_at";

    /// <summary>
    /// The store id an index entry's job id text names, or null when it names none: the entries take any id, and a cast
    /// of one that is not 19 digits within bigint's range would fail the statement.
    /// </summary>
    private static string StoreIdOf(string jobId) =>
        $"CASE WHEN DATALENGTH({jobId}) = 38 AND {jobId} NOT LIKE N'%[^0-9]%' AND {jobId} <= N'9223372036854775807' THEN CAST({jobId} AS bigint) END";

    /// <summary>
    /// The texts of a JSON array parameter as a subquery for IN, each cast to the binary collation and the length of the
    /// column it is compared with.
    /// </summary>
    private static string JsonTexts(string parameter, int length) =>
        $"(SELECT CAST(x.value AS nvarchar({length})) COLLATE {Binary} FROM OPENJSON({parameter}) AS x)";

    /// <summary>
    /// An exact comparison of two texts. SQL Server ignores trailing spaces when it compares text, whatever the
    /// collation, so the lengths are compared too.
    /// </summary>
    public static string Exact(string left, string right) => $"{left} = {right} AND DATALENGTH({left}) = DATALENGTH({right})";

    /// <summary>
    /// An exact match of a secondary index entry's index name and value, by the byte lengths job_index keeps beside them
    /// (see <see cref="Exact"/>), which also keeps a seek of its primary key within the one value. The columns are
    /// prefixed with <paramref name="alias"/>, empty or ending in a dot.
    /// </summary>
    private static string Entry(string alias, string indexName, string value) =>
        $"{alias}index_name = {indexName} AND {alias}index_name_bytes = DATALENGTH({indexName}) " +
        $"AND {alias}value = {value} AND {alias}value_bytes = DATALENGTH({value})";

    /// <summary>A store id as the 19 digits job ids and lease tokens are written as.</summary>
    public static string IdText(string id) => $"RIGHT(CONCAT(N'0000000000000000000', {id}), 19)";

    /// <summary>
    /// The .NET ticks of a datetime2(7): the whole microseconds since the earliest time, and the tick within the
    /// microsecond, which DATEDIFF_BIG cannot count in a finer unit without overflowing.
    /// </summary>
    public static string Ticks(string time) =>
        $"(DATEDIFF_BIG(microsecond, {TickZero}, {time}) * 10 + DATEPART(nanosecond, {time}) / 100 % 10)";

    /// <summary>
    /// The datetime2(7) of a count of .NET ticks within its range. DATEADD takes an int, so the ticks are added as days,
    /// then seconds, then nanoseconds.
    /// </summary>
    public static string FromTicks(string ticks) =>
        $"DATEADD(nanosecond, ({ticks}) % 10000000 * 100, DATEADD(second, ({ticks}) / 10000000 % 86400, DATEADD(day, ({ticks}) / 864000000000, {TickZero})))";

    /// <summary>An enum value as the number a statement's text names it by.</summary>
    public static string Number<T>(T value)
        where T : struct, Enum => Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
}
