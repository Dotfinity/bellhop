using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The plans of the jobs list and the dead-letter query filtered by a tag or a correlation id, at volume: many jobs, each
/// with one of four common tags and a correlation id it shares with three others, a few with a rare tag. Each statement
/// runs as the store sends it, with the store's parameters, and must walk the value's entries through the secondary
/// index's key and reach each job through the jobs' key, scanning no table, so the pages it reads stay the same when the
/// table doubles. Seeding the rows loads the server, so the class runs with the measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class TagQueryPlanTests(PostgresServer server)
{
    private const int _jobs = 200_000;
    private const int _pageSize = 50;
    private const string _rareTag = "rare:audit";
    private const string _commonTag = "team:1";
    private const string _rareCorrelationId = "flow-12345";
    private const string _indexKey = "job_index_pkey";
    private const string _jobsKey = "jobs_pkey";

    // A dead letter is probed by its id in the index of the namespace's jobs by state, which ends with the id: a key probe
    // too, and one that reads no table row.
    private const string _jobsByState = "jobs_by_state";

    private static readonly StoreSql _sql = new("bellhop");

    /// <summary>The statements and filters whose reads must not grow with the table, by name: see <see cref="Case"/>.</summary>
    public static TheoryData<string> BoundedCases => new(
        "jobs by a rare tag",
        "jobs by a common tag",
        "jobs by a rare correlation id",
        "jobs by a common tag and a correlation id",
        "dead letters by a rare tag",
        "dead letters by a common tag");

    /// <summary>A later page of each statement, of a tag whose entries thin out past the cursor: see <see cref="SkewedPage"/>.</summary>
    public static TheoryData<string> SkewedPageCases => new("jobs, newest first", "dead letters, oldest first");

    [Theory]
    [MemberData(nameof(BoundedCases))]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "TECH-32")]
    public async Task AFilteredQuery_WalksTheValuesIndexEntriesAndTheJobsKey_ScansNoTable_AndReadsAsManyPagesWhenTheTableDoubles(string name)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db, 1, _jobs, withRareTag: true);
        var query = Case(name);

        var before = await ExplainAsync(db, query);
        Report($"{name} at {_jobs} jobs", before);
        await SeedAsync(db, _jobs + 1, 2 * _jobs, withRareTag: false);
        var after = await ExplainAsync(db, query);
        Report($"{name} at {2 * _jobs} jobs", after);

        foreach (var plan in new[] { before, after })
        {
            ShouldWalkIndexEntriesAndTheJobsKey(plan);
            plan.ActualRows.Should().Be(query.Rows, "the case returns {0} jobs: {1}", query.Rows, plan.Describe());
        }

        before.Buffers.Should().BeLessThanOrEqualTo(query.MaxBuffers, "the statement reads a few pages per entry it walks, not the table: {0}", before.Describe());
        // One more level in an index adds a page to each probe of it; anything near a scan of the added rows adds thousands.
        after.Buffers.Should().BeLessThanOrEqualTo(
            (before.Buffers * 3 / 2) + 10,
            "the pages read follow the entries walked, not the {0} jobs added: {1} then {2}\n{3}",
            _jobs,
            before.Buffers,
            after.Buffers,
            after.Describe());
    }

    /// <summary>
    /// The next page of a tag most of whose jobs are newer than the cursor (for the dead letters, older), on entries
    /// written since the last vacuum, as a busy store's newest entries are. A walk of the index by job id from the cursor,
    /// filtering on the tag, reads every entry on the far side of it, of every value; the tag's own entries there are few.
    /// </summary>
    [Theory]
    [MemberData(nameof(SkewedPageCases))]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "TECH-32")]
    public async Task ALaterPageOfATagThatThinsOutPastTheCursor_WalksTheTagsEntries_NotEveryEntryPastTheCursor(string name)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db, 1, _jobs, withRareTag: false, skewed: true);
        await SeedAsync(db, _jobs + 1, 2 * _jobs, withRareTag: false, skewed: true);
        var query = await SkewedPage(db, name);

        var plan = await ExplainAsync(db, query);

        Report(name, plan);
        plan.ActualRows.Should().Be(query.Rows);
        ShouldWalkIndexEntriesAndTheJobsKey(plan);
        plan.Buffers.Should().BeLessThanOrEqualTo(query.MaxBuffers, "the page has {0} jobs, and {1} entries of other values lie past the cursor: {2}", query.Rows, 2 * _jobs, plan.Describe());
    }

    /// <summary>
    /// The weaker case, documented rather than bounded: a common tag with a filter none of its jobs pass, which the
    /// planner expects many to pass, walks every entry of the tag and probes each job, so its cost follows the tag's
    /// entries; it still reads no entry of another value and scans no table.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public async Task ACommonTagWithAFilterNoneOfItsJobsPass_WalksOnlyThatTagsEntries_AndScansNoTable()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db, 1, _jobs, withRareTag: true);
        var entries = await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.job_index WHERE index_name = '{IJobIndex.TagIndex}' AND value = '{_commonTag}'");
        // A tenth of the jobs are enqueued, but none of the common tag's: those have odd numbers, enqueued ones even.
        var query = JobsByIndex(IJobIndex.TagIndex, _commonTag, rows: 0, maxBuffers: long.MaxValue, state: JobState.Enqueued);

        var plan = await ExplainAsync(db, query);

        Report("jobs by a common tag and a state none of its jobs are in", plan);
        ShouldWalkIndexEntriesAndTheJobsKey(plan);
        plan.ActualRows.Should().Be(0);
        var walk = plan.ScansOf("job_index").Should().ContainSingle("only the tag's entries are walked: {0}", plan.Describe()).Subject;
        (walk.GetProperty("Actual Rows").GetDouble() * walk.GetProperty("Actual Loops").GetDouble())
            .Should().Be(entries, "every entry of the tag is read once, and no other: {0}", plan.Describe());
        entries.Should().Be(_jobs / 4, "the tag is on a quarter of the jobs, so walking it is not reading the table");
    }

    private static void ShouldWalkIndexEntriesAndTheJobsKey(QueryPlan plan)
    {
        plan.Nodes.Select(n => QueryPlan.Text(n, "Node Type")).Should().NotContain(
            ["Seq Scan", "Bitmap Heap Scan"], "a filtered query scans no table: {0}", plan.Describe());
        plan.ScansOf("job_index").Should().NotBeEmpty().And.OnlyContain(
            n => QueryPlan.Text(n, "Index Name") == _indexKey, "the entries are read through the index's key: {0}", plan.Describe());
        var jobs = plan.ScansOf("jobs").Should().ContainSingle("each job is read once: {0}", plan.Describe()).Subject;
        QueryPlan.Text(jobs, "Index Name").Should().BeOneOf([_jobsKey, _jobsByState], "jobs are reached by their key: {0}", plan.Describe());
        QueryPlan.Text(jobs, "Index Cond").Should().Contain("(id = ", "each job is probed by its id: {0}", plan.Describe());
    }

    /// <summary>
    /// The statement and parameters of a bounded case, the rows it returns at the seeded size, and the most buffers it may
    /// read there: about twice what it was measured to read.
    /// </summary>
    private static PlanCase Case(string name) => name switch
    {
        // 40 jobs carry the rare tag, so one page holds them all and nothing is walked past them.
        "jobs by a rare tag" => JobsByIndex(IJobIndex.TagIndex, _rareTag, rows: 40, maxBuffers: 400),
        "jobs by a common tag" => JobsByIndex(IJobIndex.TagIndex, _commonTag, rows: _pageSize, maxBuffers: 450),
        // The four jobs of one flow.
        "jobs by a rare correlation id" => JobsByIndex(IJobIndex.CorrelationIdIndex, _rareCorrelationId, rows: 4, maxBuffers: 60),
        // The store walks the correlation id's entries and probes the tag's for each, as QueryJobsAsync passes them.
        "jobs by a common tag and a correlation id" => JobsByIndex(
            IJobIndex.CorrelationIdIndex, _rareCorrelationId, rows: 1, maxBuffers: 60, alsoValue: _commonTag),
        // Half the rare tag's jobs are dead-lettered.
        "dead letters by a rare tag" => DeadLettersByTag(_rareTag, rows: 20, maxBuffers: 600),
        // A fifth of the common tag's jobs are dead-lettered, so a page walks about 250 entries.
        "dead letters by a common tag" => DeadLettersByTag(_commonTag, rows: _pageSize, maxBuffers: 2_400),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    /// <summary>
    /// The page past the newest half of <c>skew</c>, which tags every job of the newest half and 20 of the oldest, or the
    /// dead letters past the oldest half of <c>oldskew</c>, which tags every job of the oldest half and 20 of the newest.
    /// </summary>
    private static async Task<PlanCase> SkewedPage(TestDatabase db, string name)
    {
        var (tag, newestFirst) = name == "jobs, newest first" ? ("skew", true) : ("oldskew", false);
        var after = await db.ScalarAsync<string>(FormattableString.Invariant(
            $"""
            SELECT {(newestFirst ? "min" : "max")}(job_id) FROM bellhop.job_index
            WHERE index_name = '{IJobIndex.TagIndex}' AND value = '{tag}' AND job_id {(newestFirst ? ">" : "<=")} '{_jobs.ToString("D19", CultureInfo.InvariantCulture)}'
            """));
        // The 20 jobs on the far side of the cursor, of which 2 are dead-lettered.
        return newestFirst
            ? JobsByIndex(IJobIndex.TagIndex, tag, rows: 20, maxBuffers: 200, after: after)
            : DeadLettersByTag(tag, rows: 2, maxBuffers: 200, after: after);
    }

    /// <summary><see cref="StoreSql.QueryJobsByIndex"/> with the parameters <c>QueryJobsAsync</c> gives it.</summary>
    private static PlanCase JobsByIndex(
        string index, string value, int rows, long maxBuffers, string? after = null, string? alsoValue = null, JobState? state = null) =>
        new(_sql.QueryJobsByIndex, rows, maxBuffers, p =>
        {
            Add(p, "index_name", NpgsqlDbType.Text, index);
            Add(p, "value", NpgsqlDbType.Text, value);
            Add(p, "also_index", NpgsqlDbType.Text, index == IJobIndex.TagIndex ? IJobIndex.CorrelationIdIndex : IJobIndex.TagIndex);
            Add(p, "also_value", NpgsqlDbType.Text, alsoValue);
            Add(p, "after", NpgsqlDbType.Text, after);
            Add(p, "state", NpgsqlDbType.Integer, (int?)state);
            Add(p, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, null);
            Add(p, "queue", NpgsqlDbType.Text, null);
            Add(p, "parent_id", NpgsqlDbType.Text, null);
            Add(p, "from", NpgsqlDbType.TimestampTz, null);
            Add(p, "before", NpgsqlDbType.TimestampTz, null);
            Add(p, "size", NpgsqlDbType.Integer, _pageSize);
        });

    /// <summary><see cref="StoreSql.QueryDeadLetteredJobsByTag"/> with the parameters <c>QueryDeadLetteredJobsAsync</c> gives it.</summary>
    private static PlanCase DeadLettersByTag(string tag, int rows, long maxBuffers, string? after = null) =>
        new(_sql.QueryDeadLetteredJobsByTag, rows, maxBuffers, p =>
        {
            Add(p, "after", NpgsqlDbType.Text, after);
            Add(p, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, null);
            Add(p, "queue", NpgsqlDbType.Text, null);
            Add(p, "tag", NpgsqlDbType.Text, tag);
            Add(p, "from", NpgsqlDbType.TimestampTz, null);
            Add(p, "before", NpgsqlDbType.TimestampTz, null);
            Add(p, "size", NpgsqlDbType.Integer, _pageSize);
        });

    private static void Add(NpgsqlParameterCollection parameters, string name, NpgsqlDbType type, object? value) =>
        parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });

    private static async Task<QueryPlan> ExplainAsync(TestDatabase db, PlanCase query)
    {
        await using var connection = await db.OpenAsync();
        return await QueryPlan.ExplainAsync(connection, query.Sql, "ANALYZE, BUFFERS", query.Parameters);
    }

    /// <summary>
    /// Seeds jobs <paramref name="from"/> to <paramref name="to"/> of the default schema in every finished state and some
    /// enqueued (g % 10 of 0 enqueued, 1 dead-lettered, 2 cancelled, else succeeded), each with a transition at its
    /// creation, the tag <c>team:(g % 4)</c> and the correlation id <c>flow-(g / 4)</c>, filed under both as the store
    /// files them, then analyzes, as autovacuum would, without a vacuum. With <paramref name="withRareTag"/>, the jobs with
    /// g % 10000 of 1 (dead-lettered) or 7 (succeeded) also carry <see cref="_rareTag"/>; with <paramref name="skewed"/>,
    /// the jobs past <see cref="_jobs"/> and the first 20 carry <c>skew</c>, the jobs up to <see cref="_jobs"/> and the last
    /// 20 of twice as many carry <c>oldskew</c>.
    /// </summary>
    private static async Task SeedAsync(TestDatabase db, int from, int to, bool withRareTag, bool skewed = false)
    {
        var (enqueued, succeeded, deadLettered, cancelled) =
            ((int)JobState.Enqueued, (int)JobState.Succeeded, (int)JobState.DeadLettered, (int)JobState.Cancelled);
        var rare = withRareTag ? "g % 10000 IN (1, 7)" : "false";
        var (skew, oldSkew) = skewed
            ? (FormattableString.Invariant($"g > {_jobs} OR g <= 20"), FormattableString.Invariant($"g <= {_jobs} OR g > {(2 * _jobs) - 20}"))
            : ("false", "false");
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            CREATE TEMPORARY TABLE seeded AS SELECT coalesce(max(id), 0) AS last FROM bellhop.jobs;

            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts,
                retry_delay_ticks, timeout_ticks, tags, correlation_id)
            SELECT 'PlainJob', 'default', 0, s.state, '{"{}"}', now() - (g % 20) * interval '1 day',
                CASE WHEN s.state = {enqueued} THEN now() END, CASE WHEN s.state = {enqueued} THEN nextval('bellhop.enqueue_order') END,
                5, ARRAY[]::bigint[], 0,
                ARRAY['team:' || (g % 4)]
                    || CASE WHEN {rare} THEN ARRAY['{_rareTag}'] ELSE ARRAY[]::text[] END
                    || CASE WHEN {skew} THEN ARRAY['skew'] ELSE ARRAY[]::text[] END
                    || CASE WHEN {oldSkew} THEN ARRAY['oldskew'] ELSE ARRAY[]::text[] END,
                'flow-' || (g / 4)
            FROM generate_series({from}, {to}) AS g
            CROSS JOIN LATERAL (SELECT CASE g % 10 WHEN 0 THEN {enqueued} WHEN 1 THEN {deadLettered} WHEN 2 THEN {cancelled} ELSE {succeeded} END AS state) AS s
            ORDER BY g;

            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, NULL, state, created_at, 'seed', 0 FROM bellhop.jobs WHERE id > (SELECT last FROM seeded);

            INSERT INTO bellhop.job_index (index_name, value, job_id)
            SELECT '{IJobIndex.TagIndex}', t.tag, lpad(j.id::text, 19, '0')
            FROM bellhop.jobs AS j CROSS JOIN LATERAL unnest(j.tags) AS t(tag) WHERE j.id > (SELECT last FROM seeded)
            UNION ALL
            SELECT '{IJobIndex.CorrelationIdIndex}', j.correlation_id, lpad(j.id::text, 19, '0')
            FROM bellhop.jobs AS j WHERE j.id > (SELECT last FROM seeded);

            DROP TABLE seeded;
            ANALYZE bellhop.jobs;
            ANALYZE bellhop.job_transitions;
            ANALYZE bellhop.job_index;
            """));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"seeded {await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")} jobs and {await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_index")} index entries");
    }

    private static void Report(string name, QueryPlan plan) =>
        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"{name}: {plan.ExecutionMilliseconds:F1} ms, {plan.Buffers} buffers, {plan.ActualRows} rows\n{plan.Describe()}"));

    private sealed record PlanCase(string Sql, int Rows, long MaxBuffers, Action<NpgsqlParameterCollection> Parameters);
}
