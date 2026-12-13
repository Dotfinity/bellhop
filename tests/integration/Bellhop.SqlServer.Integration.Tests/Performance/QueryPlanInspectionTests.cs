using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.SqlServer.Storage;
using Bellhop.SqlServer.Tests.TestSupport;
using Bellhop.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.SqlServer.Tests.Performance;

/// <summary>
/// The actual plans of every retention cleanup command and every command behind the dashboard, on a
/// store of a million jobs and everything else a busy month leaves (<see cref="InventorySeed"/>), each run as the store
/// sends it, with the store's parameters, under <c>SET STATISTICS XML ON</c>: none scans a table or an index (a Table
/// Scan, a Clustered Index Scan, an Index Scan, that is a read without a seek predicate), none reads many more rows than
/// it uses, and none reads more rows or pages than half as much again when the store holds twice as many jobs, unless the
/// case says why its reads follow its data. The one scan allowed is a walk of a key from one end under a TOP, which reads
/// about a page: the unfiltered first page of the jobs list and the latest deliveries. Commands that write run in
/// transactions that are rolled back. The jobs list and the dead letters are checked for every combination of their
/// filters, and every list of the JSON API is read through the dashboard on the same store. Seeding loads the server, so
/// the class runs with the measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class QueryPlanInspectionTests(InventoryDatabase inventory) : IClassFixture<InventoryDatabase>
{
    // A command's reads are counted in rows and in pages. A few more rows of an index's edge or a probe that finds nothing
    // are noise, and a B-tree that gains a level with twice the rows costs a page more per descent; a command that reads
    // the added rows reads thousands more of each.
    private const double _slack = 50;
    private const double _pageSlack = 100;
    private const long _edgeReads = 60;
    private const int _pageSize = 51;

    // The reads a series of the jobs list runs at a time: each only reads, and its counts are its own.
    private const int _concurrentReads = 6;
    private const string _customerTag = "customer:42";
    private const string _flow = "flow-62500";

    // What FewestMatchesAsync answers for no filter: more than any count.
    private const long _noFilter = long.MaxValue / 8;

    private static StoreSql Sql => InventoryCases.Sql;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static IEnumerable<TheoryDataRow<string>> CleanupCases => Rows(InventoryCases.Cleanup);

    public static IEnumerable<TheoryDataRow<string>> DashboardCases => Rows(InventoryCases.Dashboard);

    [Theory]
    [MemberData(nameof(CleanupCases))]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-40")]
    public Task ACleanupCommand_ScansNoTable_AndReadsNoMoreWhenTheStoreHoldsTwiceAsManyJobs(string name) =>
        CheckAsync(InventoryCases.Cleanup.Single(c => c.Name == name));

    [Theory]
    [MemberData(nameof(DashboardCases))]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "TECH-40")]
    public Task ADashboardCommand_ScansNoTable_AndReadsNoMoreWhenTheStoreHoldsTwiceAsManyJobs(string name) =>
        CheckAsync(InventoryCases.Dashboard.Single(c => c.Name == name));

    /// <summary>
    /// The expired jobs' removal takes at most the count asked for, 500 by default, and with nothing expired reads only
    /// the edge of the index of finished transitions, through seeks.
    /// </summary>
    [Theory]
    [InlineData("expired jobs, none expired", 0)]
    [InlineData("expired jobs, a backlog", 500)]
    [InlineData("expired jobs, a backlog, a batch of 100", 100)]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "TECH-40")]
    public async Task TheExpiredJobsRemoval_TakesAtMostTheCountAsked_AndWithNoneExpiredReadsTheEdgeOfTheIndex(string name, int rows)
    {
        var plan = await InventoryCases.Cleanup.Single(c => c.Name == name).MeasureAsync(inventory.Db, inventory.Anchor);

        TestContext.Current.TestOutputHelper?.WriteLine($"{name}:{Environment.NewLine}{plan.Describe()}");
        plan.Rows.Should().Be(rows, "a batch holds at most the count asked for, and the backlog fills it: {0}", plan.Describe());
        if (rows == 0)
        {
            var finished = plan.ReadsOf("job_transitions").Where(static o => o.Index == "job_transitions_finished").ToList();
            finished.Should().NotBeEmpty("the finished transitions are walked through their index: {0}", plan.Describe());
            finished.Should().OnlyContain(static o => o.Seek != null, "each finished state's walk seeks its state: {0}", plan.Describe());
            plan.LogicalReads.Should().BeLessThanOrEqualTo(_edgeReads, "with nothing expired the walks stop at the index's edge: {0}", plan.Describe());
        }
    }

    /// <summary>
    /// The removal's walk on a timer, whose plan the server caches: compiled when nothing had expired, as a quiet night
    /// leaves it, it reads no more for a backlog than a plan compiled for the backlog does, and the reverse.
    /// </summary>
    [Theory]
    [InlineData("expired jobs, none expired", "expired jobs, a backlog")]
    [InlineData("expired jobs, a backlog", "expired jobs, none expired")]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "TECH-40")]
    public async Task TheExpiredJobsRemoval_WithThePlanAnotherBacklogCompiled_ReadsAsLittleAsWithItsOwn(string compiledFor, string run)
    {
        var own = await InventoryCases.Cleanup.Single(c => c.Name == run).MeasureAsync(inventory.Db, inventory.Anchor);
        var cached = await InventoryCases.Cleanup.Single(c => c.Name == run).MeasureAsync(
            inventory.Db, inventory.Anchor, InventoryCases.Cleanup.Single(c => c.Name == compiledFor));

        TestContext.Current.TestOutputHelper?.WriteLine($"Its own plan:{Environment.NewLine}{own.Describe()}The plan of {compiledFor}:{Environment.NewLine}{cached.Describe()}");
        cached.Rows.Should().Be(own.Rows);
        cached.TableScans.Should().BeEmpty("a cached plan seeks as a fresh one does: {0}", cached.Describe());
        ((double)cached.LogicalReads).Should().BeLessThanOrEqualTo(
            (own.LogicalReads * 3.0 / 2) + _pageSlack,
            "the cached plan reads about the pages its own does, {0}: {1}",
            own.LogicalReads,
            cached.Describe());
    }

    /// <summary>
    /// The overview's counts by state read jobs_by_state alone, one entry per stored job of the namespace: from the index,
    /// never the table. The jobs the last minute's transitions name are probed by id.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-40")]
    public async Task TheOverviewsCountsByState_ReadJobsByStateAlone()
    {
        var plan = await InventoryCases.Dashboard.Single(c => c.Name == "overview counts").MeasureAsync(inventory.Db, inventory.Anchor);

        TestContext.Current.TestOutputHelper?.WriteLine(plan.Describe());
        var jobs = plan.ReadsOf("jobs").ToList();
        jobs.Should().Contain(static o => o.Index == "jobs_by_state" && o.Seek != null, "the counts seek the namespace in the index: {0}", plan.Describe());
        jobs.Where(static o => o.Index != "jobs_by_state").Should().OnlyContain(
            static o => o.Index == "jobs_pkey" && o.Seek != null && o.Seek.StartsWith("id EQ", StringComparison.Ordinal),
            "the counts read no row of the table but the recent transitions' jobs, each by its id: {0}",
            plan.Describe());
    }

    /// <summary>
    /// The overview's counts on a timer, whose plan the server caches for the window of the first call: compiled for a
    /// window reaching back past the whole seed, the overview's one-minute window reads its counts through the same
    /// indexes and no more pages than with a plan of its own, and the reverse.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-40")]
    public async Task TheOverviewsCounts_WithThePlanAnotherWindowCompiled_ReadAsLittleAsWithTheirOwn(bool wholeSeedFirst)
    {
        var minute = JobCounts(TimeSpan.FromMinutes(1));
        var wholeSeed = JobCounts(TimeSpan.FromDays(90));
        var (run, compiledFor) = wholeSeedFirst ? (minute, wholeSeed) : (wholeSeed, minute);

        var own = await MeasureAsync(run);
        var cached = await MeasureAsync(run, compiledFor);

        TestContext.Current.TestOutputHelper?.WriteLine($"Its own plan:{Environment.NewLine}{own.Describe()}The plan the other window compiled:{Environment.NewLine}{cached.Describe()}");
        cached.Rows.Should().Be(own.Rows);
        Scanned(cached, []).Should().BeEmpty("a cached plan seeks as a fresh one does: {0}", cached.Describe());
        cached.ReadsOf("jobs").Where(static o => o.Index != "jobs_by_state").Should().OnlyContain(
            static o => o.Index == "jobs_pkey" && o.Seek != null && o.Seek.StartsWith("id EQ", StringComparison.Ordinal),
            "the cached plan reads no row of the table but the window's transitions' jobs, each by its id: {0}",
            cached.Describe());
        ((double)cached.AllRowsRead).Should().BeLessThanOrEqualTo(
            (own.AllRowsRead * 3.0 / 2) + _slack,
            "the cached plan reads about the rows its own does, {0}: {1}",
            own.AllRowsRead,
            cached.Describe());
        ((double)cached.LogicalReads).Should().BeLessThanOrEqualTo(
            (own.LogicalReads * 3.0 / 2) + _pageSlack,
            "the cached plan reads about the pages its own does, {0}: {1}",
            own.LogicalReads,
            cached.Describe());
    }

    /// <summary>
    /// The API keys page reads its dashboard's keys from api_keys_by_dashboard alone, which holds every column it reads,
    /// and the expiry finds the due keys in api_keys_expiring and probes each by its key: neither statement can name the
    /// index, as the store also runs on a schema without it, so the optimizer must pick each unhinted.
    /// </summary>
    [Theory]
    [InlineData("keys page", "api_keys_by_dashboard")]
    [InlineData("keys page, later", "api_keys_by_dashboard")]
    [InlineData("key expiry", "api_keys_expiring")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "TECH-40")]
    public async Task TheKeysPageAndTheKeysExpiry_ReadTheirKeysThroughTheirOwnIndex(string name, string index)
    {
        var plan = await InventoryCases.Dashboard.Single(c => c.Name == name).MeasureAsync(inventory.Db, inventory.Anchor);

        TestContext.Current.TestOutputHelper?.WriteLine(plan.Describe());
        var keys = plan.ReadsOf("api_keys").ToList();
        keys.Should().Contain(o => o.Index == index && o.Seek != null, "the keys are sought in {0}: {1}", index, plan.Describe());
        keys.Where(o => o.Index != index).Should().OnlyContain(
            static o => o.Index == "api_keys_pkey" && o.Seek != null && o.Seek.StartsWith("namespace, name EQ", StringComparison.Ordinal),
            "no other read walks the keys; the expiry probes each due key by its key: {0}",
            plan.Describe());
    }

    /// <summary>
    /// The jobs list for every combination of the filters a viewer can set (state, one name or several, queue, parent,
    /// created from and before, a cursor), as the store composes it: no plan scans a table. A combination without a
    /// created range reads at most four times the page or four times what its fewest-matching filter matches on its own,
    /// and a thousand more, so it is driven by the index of a filter it gives; the unfiltered first page walks the jobs'
    /// key from the newest under the page's TOP, the one scan allowed, and reads about a page. A created range is
    /// <see cref="AJobsListPageOfACreatedRange_ReadsAboutTheJobsInItsRange_NotEveryJobOutsideIt"/>.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-40")]
    public async Task TheJobsList_ForEveryCombinationOfItsFilters_ScansNoTable_AndWithoutACreatedRangeIsDrivenByAFilterItGives()
    {
        var failures = new List<string>();
        var report = new StringBuilder();
        var combinations = Combinations(Filters()).ToList();
        foreach (var combination in combinations)
        {
            var timed = combination.From is not null || combination.Before is not null;
            var (plan, read, fewest) = await MeasureJobsListAsync(combination);
            report.AppendLine(Line(combination.ToString(), plan, read, fewest));
            var scanned = Scanned(plan, combination.IsUnfiltered ? ["jobs"] : []);
            if (scanned.Count > 0 || (!timed && read > Bound(fewest)))
            {
                failures.Add(Failure(combination.ToString(), plan, read, fewest, scanned));
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        combinations.Should().HaveCount(2 * 3 * 2 * 2 * 2 * 2 * 2, "every combination of seven filters, the name given as one or as several");
        string.Join(Environment.NewLine, failures).Should().BeEmpty("each page is read through the index of a filter it gives");
    }

    /// <summary>
    /// The jobs list filtered by a tag or a correlation id, or both, with every combination of the other filters: each
    /// walks the value's index entries and probes each one's job by key, or the index of another filter it gives, so it
    /// reads at most four times the page, or four times the value's entries or the fewest jobs another filter it gives
    /// matches, whichever is more, and a thousand more. Its text is one for every combination, so its plan is compiled
    /// once, for the combination that came first, and cached: each combination is run twice, with the plan of the
    /// combination of no other filter, cached, and with its own. The combinations of a series run several at a time, as
    /// they only read: those of the cached plan once it is cached, and those of their own plans each with a text of its
    /// own, a comment apart, so no run's plan is cleared or reused by another's.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-40")]
    public async Task TheJobsListByATagOrACorrelationId_ForEveryCombinationOfTheOtherFilters_ScansNoTable_AndIsDrivenByAFilterItGives()
    {
        var failures = new List<string>();
        var report = new StringBuilder();
        var cases = 0;
        var combinations = Combinations(Filters()).ToList();
        var others = new List<long>();
        foreach (var combination in combinations)
        {
            others.Add(await FewestMatchesAsync(combination));
        }

        foreach (var (tag, correlationId) in new (string?, string?)[] { (_customerTag, null), (null, _flow), (_customerTag, _flow) })
        {
            var walked = await CountAsync(correlationId is not null
                ? $"SELECT COUNT_BIG(*) FROM bellhop.job_index WHERE index_name = N'{IJobIndex.CorrelationIdIndex}' AND value = N'{correlationId}'"
                : $"SELECT COUNT_BIG(*) FROM bellhop.job_index WHERE index_name = N'{IJobIndex.TagIndex}' AND value = N'{tag}'");
            // The plan the first combination compiles, cached, then each combination's own, compiled for its values.
            await MeasureAsync(JobsByIndex(combinations[0], tag, correlationId));
            foreach (var cached in new[] { true, false })
            {
                var plans = await MeasureEachAsync(combinations.Select((combination, i) =>
                {
                    var statement = JobsByIndex(combination, tag, correlationId);
                    return cached ? statement : statement with { Sql = $"-- own plan: {tag} {correlationId} {i}\n{statement.Sql}" };
                }));
                for (var i = 0; i < combinations.Count; i++)
                {
                    cases++;
                    var fewest = others[i] == _noFilter ? walked : Math.Max(walked, others[i]);
                    var plan = plans[i];
                    var read = plan.RowsRead("jobs");
                    var label = $"tag {tag}, correlation id {correlationId}, {combinations[i]}, {(cached ? "the cached plan" : "its own plan")}";
                    report.AppendLine(Line(label, plan, read, fewest));
                    var scanned = Scanned(plan, []);
                    if (scanned.Count > 0 || read > Bound(fewest))
                    {
                        failures.Add(Failure(label, plan, read, fewest, scanned));
                    }
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        cases.Should().Be(3 * 2 * 192);
        string.Join(Environment.NewLine, failures).Should().BeEmpty("a value's page reads that value's jobs, or as few through another filter");
    }

    /// <summary>
    /// The dead letters for every combination of their filters (one name or several, queue, dead-lettered from and before,
    /// a cursor), without a tag and with one: no plan scans a table, and none reads more than four times the page or four
    /// times what its fewest-matching filter matches on its own (the dead letters, a name, a queue, a tag's entries), and a
    /// thousand more, or the dead letters: a time bound is judged on each dead letter walked, as the store says, so a page
    /// with one may walk them all, and a name or a queue may be crossed with the dead letters, both read from their indexes
    /// alone, which reads them all and that filter's entries, then the jobs in both, no more than the filter matches. The
    /// text with a tag is one for every combination, so it is also run with the plan of the combination of no other filter.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "TECH-40")]
    public async Task TheDeadLetters_ForEveryCombinationOfTheirFilters_ScanNoTable_AndAreDrivenByAFilterTheyGive()
    {
        var anchor = inventory.Anchor;
        var deadLetters = await CountJobsAsync($"state = {(int)JobState.DeadLettered}");
        var failures = new List<string>();
        var report = new StringBuilder();
        var cases = 0;
        foreach (var tag in new[] { null, _customerTag })
        {
            foreach (var names in new string[]?[] { null, ["task-7"], ["task-7", "task-8"] })
            {
                foreach (var queue in new[] { null, InventorySeed.SmallQueue })
                {
                    foreach (var from in new DateTimeOffset?[] { null, anchor - TimeSpan.FromDays(2) })
                    {
                        foreach (var before in new DateTimeOffset?[] { null, anchor - TimeSpan.FromDays(1) })
                        {
                            foreach (var after in new long?[] { null, 100_000 })
                            {
                                cases++;
                                var query = new DeadLetterQuery(names, queue, tag, from, before);
                                var fewest = await FewestDeadLettersAsync(query);
                                var plans = new List<(string, QueryPlan)> { ("its own plan", await MeasureAsync(DeadLetters(query, after))) };
                                if (tag is not null)
                                {
                                    plans.Add(("the cached plan", await MeasureAsync(DeadLetters(query, after), DeadLetters(new DeadLetterQuery(tag: tag), null))));
                                }

                                foreach (var (compiled, plan) in plans)
                                {
                                    var label = FormattableString.Invariant($"tag {tag}, names {Text(names)}, queue {queue}, from {from:O}, before {before:O}, after {after}, {compiled}");
                                    var read = plan.RowsRead("jobs");
                                    report.AppendLine(Line(label, plan, read, fewest));
                                    var scanned = Scanned(plan, []);
                                    if (scanned.Count > 0 || read > Math.Max(Bound(fewest), deadLetters + (2 * fewest) + _pageSize + 100))
                                    {
                                        failures.Add(Failure(label, plan, read, fewest, scanned));
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        cases.Should().Be(2 * 3 * 2 * 2 * 2 * 2);
        string.Join(Environment.NewLine, failures).Should().BeEmpty("each page of dead letters is read through the index of a filter it gives");
    }

    /// <summary>
    /// A page of the jobs list with a created range: every combination above that gives one, a day's range a month back
    /// and 20 days back, and the jobs created before a time a month back. Each reads at most four times the page or four
    /// times what its fewest-matching filter matches on its own, and a thousand more. Ids rise with creation time, so a
    /// walk of the jobs' key down from the newest, or from the cursor, filtering on the creation time, would read every
    /// job created after the range, and every job below the cursor when the cursor is past the range's oldest job, as on
    /// its last page.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-40")]
    public async Task AJobsListPageOfACreatedRange_ReadsAboutTheJobsInItsRange_NotEveryJobOutsideIt()
    {
        var anchor = inventory.Anchor;
        var failures = new List<string>();
        var combinations = Combinations(Filters()).Where(static c => c.From is not null || c.Before is not null).Concat(
        [
            new JobFilterCombination(null, null, null, null, anchor - TimeSpan.FromDays(29), anchor - TimeSpan.FromDays(28), null),
            new JobFilterCombination(null, null, null, null, anchor - TimeSpan.FromDays(20), anchor - TimeSpan.FromDays(19), null),
            new JobFilterCombination(null, null, null, null, null, anchor - TimeSpan.FromDays(29), null),
        ]);
        foreach (var combination in combinations)
        {
            var (plan, read, fewest) = await MeasureJobsListAsync(combination);
            TestContext.Current.TestOutputHelper?.WriteLine(Line(combination.ToString(), plan, read, fewest));
            if (read > Bound(fewest))
            {
                failures.Add(Failure(combination.ToString(), plan, read, fewest, []));
            }
        }

        string.Join(Environment.NewLine, failures).Should().BeEmpty("a page of a range reads about the range's jobs, not every job outside it");
    }

    /// <summary>
    /// The seen-nodes page, with 10,000 node records, almost all stopped, and a few with a recent heartbeat spread over
    /// the names: the heartbeat part reads the recent records through nodes_by_heartbeat, not every stale record between
    /// the page's nodes, as a walk of the nodes in name order from the cursor would.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "TECH-40")]
    public async Task TheSeenNodesPage_ReadsTheRecentRecordsThroughTheirIndex_NotTheStaleRecordsPastTheCursor()
    {
        var since = (inventory.Anchor - TimeSpan.FromDays(1)).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        var recent = await CountAsync($"SELECT COUNT_BIG(*) FROM bellhop.nodes WHERE last_heartbeat_at >= '{since}'");
        var failures = new List<string>();
        foreach (var name in new[] { "overview worker nodes", "nodes page", "nodes page, later" })
        {
            var plan = await InventoryCases.Dashboard.Single(c => c.Name == name).MeasureAsync(inventory.Db, inventory.Anchor);
            var read = plan.RowsRead("nodes");
            TestContext.Current.TestOutputHelper?.WriteLine($"{name}: {read} node records read, {recent} with a recent heartbeat, {plan.LogicalReads} logical reads{Environment.NewLine}{plan.Describe()}");
            if (read > (2 * recent) + _pageSize || !plan.ReadsOf("nodes").Any(static o => o.Index == "nodes_by_heartbeat" && o.Seek != null))
            {
                failures.Add($"{name} read {read} node records, {recent} of them recent:{Environment.NewLine}{plan.Describe()}");
            }
        }

        string.Join(Environment.NewLine, failures).Should().BeEmpty("a page of the nodes seen reads the recent records, not every stopped node's");
    }

    /// <summary>
    /// Every list of the dashboard's JSON API, on the store of a million jobs, answers one page of at most its documented
    /// size (docs/dashboard.md, "The dashboard's lists"), full here as the store holds more, and names the next page where
    /// more follow; the next page is another page of at most that size. The job page lists its first 50 children and says
    /// more follow.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "TECH-40")]
    public async Task EveryListOfTheJsonApi_AnswersOnePageOfAtMostItsSize_AndNamesTheNextWhereMoreFollow()
    {
        await using var app = await StartDashboardAsync();
        using var client = app.GetTestServer().CreateClient();
        var lists = new (string Path, string Items, int Size, bool Paged)[]
        {
            ("/api/jobs", "jobs", 50, true),
            ("/api/jobs?limit=100", "jobs", 100, true),
            ("/api/jobs?state=deadLettered", "jobs", 50, true),
            ("/api/jobs?name=send-email&queue=default&state=succeeded", "jobs", 50, true),
            ("/api/jobs?tag=team:1", "jobs", 50, true),
            ($"/api/jobs?parent={InventoryCases.Id(InventorySeed.FanOutParent).Value}", "jobs", 50, true),
            ("/api/queues", "queues", 100, true),
            ("/api/nodes", "nodes", 25, true),
            ("/api/recurring", "jobs", 100, true),
            ("/api/keys", "keys", 100, true),
            ("/api/tags", "tags", 100, true),
            ("/api/throttles", "keys", 100, true),
            ("/api/launches", "launches", 100, false),
            ("/api/notifications", "deliveries", 50, false),
            ("/api/notifications", "failed", 50, false),
            ($"/api/recurring/history?name={InventorySeed.BusyRecurringJob}", "occurrences", 50, false),
            ("/api/overview", "nodes", 25, false),
        };

        foreach (var (path, items, size, paged) in lists)
        {
            var first = await GetAsync(client, path);
            first.GetProperty(items).GetArrayLength().Should().Be(size, "{0} answers one full page, as the store holds more", path);
            if (!paged)
            {
                continue;
            }

            var next = first.GetProperty("next").GetString();
            next.Should().NotBeNull("{0} names the next page, as more follow", path);
            var second = await GetAsync(client, path + (path.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "after=" + Uri.EscapeDataString(next!));
            second.GetProperty(items).GetArrayLength().Should().BeInRange(1, size, "the next page of {0} is one page too", path);
        }

        (await GetAsync(client, "/api/overview")).GetProperty("moreNodes").GetBoolean().Should().BeTrue("more than 25 worker nodes have a recent heartbeat");
        var job = await GetAsync(client, $"/api/jobs/{InventoryCases.Id(InventorySeed.FanOutParent).Value}");
        job.GetProperty("children").GetArrayLength().Should().Be(50, "the job page lists the first 50 of about a thousand children");
        job.GetProperty("moreChildren").GetBoolean().Should().BeTrue();
    }

    private async Task CheckAsync(InventoryCase inventoryCase)
    {
        (inventoryCase.MaxRows is not null || inventoryCase.Grows is not null).Should().BeTrue("a case bounds its rows or says why they grow");
        var half = inventory.AtHalf[inventoryCase.Name];
        var full = await inventoryCase.MeasureAsync(inventory.Db, inventory.Anchor);

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {inventoryCase.Name} | {full.Shape()} | {half.AllRowsRead} / {full.AllRowsRead} | {half.LogicalReads} / {full.LogicalReads} |"));
        TestContext.Current.TestOutputHelper?.WriteLine($"At half the jobs:{Environment.NewLine}{half.Describe()}At every job:{Environment.NewLine}{full.Describe()}");
        inventoryCase.Returns.Should().NotBeNull("a case says how many rows it finds at least, or that it finds none");
        foreach (var (size, plan) in new[] { ("half the jobs", half), ("every job", full) })
        {
            // A write's first result may be a count it answers, so a write is judged by what it wrote.
            var found = plan.Writes ? plan.RowsWritten : plan.Rows;
            if (inventoryCase.Returns == 0)
            {
                found.Should().Be(0, "the case finds nothing by design with {0} stored: {1}", size, plan.Describe());
            }
            else
            {
                found.Should().BeGreaterThanOrEqualTo(inventoryCase.Returns!.Value, "the command finds what the seed holds with {0} stored: {1}", size, plan.Describe());
            }

            Scanned(plan, [.. inventoryCase.WholeTables, .. inventoryCase.Ordered]).Should().BeEmpty(
                "the command reads through seeks with {0} stored: {1}", size, plan.Describe());
        }

        if (inventoryCase.MaxRows is { } most)
        {
            foreach (var (size, plan) in new[] { ("half the jobs", half), ("every job", full) })
            {
                ((double)plan.AllRowsRead).Should().BeLessThanOrEqualTo(
                    most, "the command reads about what it uses with {0} stored, not rows past it: {1}", size, plan.Describe());
            }
        }

        if (inventoryCase.Grows is null)
        {
            ((double)full.AllRowsRead).Should().BeLessThanOrEqualTo(
                (half.AllRowsRead * 3.0 / 2) + _slack,
                "the command reads about as many rows with twice the jobs: {0}, then {1}{2}{3}",
                half.AllRowsRead,
                full.AllRowsRead,
                Environment.NewLine,
                full.Describe());
            ((double)full.LogicalReads).Should().BeLessThanOrEqualTo(
                (half.LogicalReads * 3.0 / 2) + _pageSlack,
                "the command reads about as many pages with twice the jobs: {0}, then {1}{2}{3}",
                half.LogicalReads,
                full.LogicalReads,
                Environment.NewLine,
                full.Describe());
        }
        else
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"Its reads follow its data: {inventoryCase.Grows}.");
        }
    }

    private static IEnumerable<TheoryDataRow<string>> Rows(IEnumerable<InventoryCase> cases) =>
        cases.Select(static c => new TheoryDataRow<string>(c.Name));

    /// <summary>
    /// Four times the page or four times the fewest jobs a filter matches, and a thousand more: about one filter's jobs, far
    /// below a table; for no filter, a walk from the newest job or the cursor that keeps every job, twice the page.
    /// </summary>
    private static double Bound(long fewest) => fewest == _noFilter ? (2 * _pageSize) + 100 : (4.0 * Math.Max(_pageSize, fewest)) + 1000;

    /// <summary>The value each filter takes when a combination gives it: rare names, a small queue, a parent of a thousand, a day's range a day back, a cursor below it.</summary>
    private JobFilterValues Filters() => new(
        JobState.DeadLettered,
        ["task-7"],
        ["task-7", "task-8"],
        InventorySeed.SmallQueue,
        InventoryCases.Id(InventorySeed.FanOutParent),
        inventory.Anchor - TimeSpan.FromDays(2),
        inventory.Anchor - TimeSpan.FromDays(1),
        After: 900_000);

    private async Task<(QueryPlan Plan, long Read, long Fewest)> MeasureJobsListAsync(JobFilterCombination combination)
    {
        var fewest = await FewestMatchesAsync(combination);
        var plan = await MeasureAsync(JobsList(combination));
        return (plan, plan.RowsRead("jobs"), fewest);
    }

    private static string Line(string label, QueryPlan plan, long read, long fewest) =>
        string.Create(CultureInfo.InvariantCulture, $"{label}: {read} jobs read, fewest {(fewest == _noFilter ? "-" : fewest)}, {plan.LogicalReads} logical reads, {plan.Shape()}");

    private static string Failure(string label, QueryPlan plan, long read, long fewest, List<string> scanned) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{label} read {read} jobs, bound {Bound(fewest)}, or scanned [{string.Join(", ", scanned)}]:{Environment.NewLine}{plan.Describe()}");

    /// <summary>
    /// The store tables the plan scans other than <paramref name="allowed"/>: an allowed table is one read whole by design,
    /// or a key walked from one end under a TOP, which the case bounds by its rows.
    /// </summary>
    private static List<string> Scanned(QueryPlan plan, IReadOnlyList<string> allowed) =>
        [.. plan.TableScans.Select(static o => $"{o.PhysicalOp} {o.Index ?? "(heap)"} on {o.Table}")
            .Where(scan => !allowed.Any(table => scan.EndsWith($" on {table}", StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal)];

    private static IEnumerable<JobFilterCombination> Combinations(JobFilterValues values)
    {
        foreach (var state in new[] { (JobState?)null, values.State })
        {
            foreach (var names in new[] { null, values.Name, values.Names })
            {
                foreach (var queue in new[] { null, values.Queue })
                {
                    foreach (var parent in new[] { null, values.Parent })
                    {
                        foreach (var from in new[] { (DateTimeOffset?)null, values.From })
                        {
                            foreach (var before in new[] { (DateTimeOffset?)null, values.Before })
                            {
                                foreach (var after in new[] { (long?)null, values.After })
                                {
                                    yield return new JobFilterCombination(state, names, queue, parent, from, before, after);
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary><see cref="StoreSql.QueryJobs"/> for the combination, with the parameters <c>QueryJobsAsync</c> gives it.</summary>
    private static InventoryStatement JobsList(JobFilterCombination c)
    {
        var query = new JobQuery(c.State, c.Names, c.Queue, null, null, c.Parent, c.From, c.Before);
        return new InventoryStatement(
            Sql.QueryJobs(query, c.Names?.Length ?? 0, c.After is not null),
            p => InventoryCases.JobsList(p, c.After, c.State, c.Names, c.Queue, c.Parent?.Value, c.From, c.Before, _pageSize));
    }

    /// <summary><see cref="StoreSql.QueryJobsByIndex"/> for the combination, with the parameters <c>QueryJobsAsync</c> gives it.</summary>
    private static InventoryStatement JobsByIndex(JobFilterCombination c, string? tag, string? correlationId)
    {
        var (index, value, alsoIndex, alsoValue) = correlationId is not null
            ? (IJobIndex.CorrelationIdIndex, correlationId, IJobIndex.TagIndex, tag)
            : (IJobIndex.TagIndex, tag!, IJobIndex.CorrelationIdIndex, null);
        return new InventoryStatement(Sql.QueryJobsByIndex, p =>
        {
            InventoryCases.Add(p, "index_name", SqlDbType.NVarChar, index, IJobIndex.MaxIndexLength);
            InventoryCases.Add(p, "value", SqlDbType.NVarChar, value, IJobIndex.MaxValueLength);
            InventoryCases.Add(p, "also_index", SqlDbType.NVarChar, alsoIndex, IJobIndex.MaxIndexLength);
            InventoryCases.Add(p, "also_value", SqlDbType.NVarChar, alsoValue, IJobIndex.MaxValueLength);
            InventoryCases.Add(p, "after", SqlDbType.NVarChar, c.After is { } after ? InventoryCases.Id(after).Value : null, JobId.MaxLength);
            InventoryCases.Add(p, "state", SqlDbType.Int, (int?)c.State);
            InventoryCases.Add(p, "names", SqlDbType.NVarChar, c.Names is null ? null : SqlServerJobStore.Json.Strings(c.Names), InventoryCases.MaxText);
            InventoryCases.Add(p, "queue", SqlDbType.NVarChar, c.Queue, NewJob.MaxQueueLength);
            InventoryCases.Add(p, "parent_id", SqlDbType.NVarChar, c.Parent?.Value, JobId.MaxLength);
            SqlServerJobStore.AddTime(p, "from", c.From);
            SqlServerJobStore.AddTime(p, "before", c.Before);
            InventoryCases.Add(p, "size", SqlDbType.Int, _pageSize);
        });
    }

    /// <summary>The dead letters' command for the query, with the parameters <c>QueryDeadLetteredJobsAsync</c> gives it.</summary>
    private static InventoryStatement DeadLetters(DeadLetterQuery query, long? after) =>
        new(query.Tag is null ? Sql.QueryDeadLetteredJobs(query, query.Names?.Count ?? 0, after is not null) : Sql.QueryDeadLetteredJobsByTag, p =>
        {
            InventoryCases.Add(p, "after_id", SqlDbType.BigInt, query.Tag is null ? after : null);
            InventoryCases.Add(p, "after", SqlDbType.NVarChar, after is { } id ? InventoryCases.Id(id).Value : null, JobId.MaxLength);
            InventoryCases.Add(p, "name", SqlDbType.NVarChar, query.Names?[0], NewJob.MaxNameLength);
            InventoryCases.Add(p, "names", SqlDbType.NVarChar, query.Names is { } names ? SqlServerJobStore.Json.Strings(names) : null, InventoryCases.MaxText);
            InventoryCases.Add(p, "queue", SqlDbType.NVarChar, query.Queue, NewJob.MaxQueueLength);
            if (query.Tag is not null)
            {
                InventoryCases.Add(p, "tag", SqlDbType.NVarChar, query.Tag, IJobIndex.MaxValueLength);
            }

            SqlServerJobStore.AddTime(p, "from", query.DeadLetteredFrom);
            SqlServerJobStore.AddTime(p, "before", query.DeadLetteredBefore);
            InventoryCases.Add(p, "size", SqlDbType.Int, _pageSize);
        });

    /// <summary>
    /// The fewest jobs of the default namespace any one filter of the combination matches on its own; <see cref="_noFilter"/>
    /// for none. The cursor is where the page starts, not a filter: a walk from it stops at the page's end.
    /// </summary>
    private async Task<long> FewestMatchesAsync(JobFilterCombination c)
    {
        var counts = new List<long>();
        if (c.State is { } state)
        {
            counts.Add(await CountJobsAsync($"state = {(int)state}"));
        }

        if (c.Names is { } names)
        {
            counts.Add(await CountJobsAsync($"name IN ({string.Join(", ", names.Select(static n => $"N'{n}'"))})"));
        }

        if (c.Queue is { } queue)
        {
            counts.Add(await CountJobsAsync($"queue = N'{queue}'"));
        }

        if (c.Parent is { } parent)
        {
            counts.Add(await CountJobsAsync($"parent_id = N'{parent.Value}'"));
        }

        if (c.From is not null || c.Before is not null)
        {
            counts.Add(await CountJobsAsync($"created_at >= '{Literal(c.From ?? DateTimeOffset.MinValue)}' AND created_at < '{Literal(c.Before ?? DateTimeOffset.MaxValue)}'"));
        }

        return counts.Count == 0 ? _noFilter : counts.Min();
    }

    /// <summary>
    /// The fewest jobs of the default namespace any one filter of the dead letters' query matches on its own: the dead
    /// letters, which jobs_by_state serves; the jobs of a name or a queue, whose index holds every state; a tag's entries.
    /// </summary>
    private async Task<long> FewestDeadLettersAsync(DeadLetterQuery query)
    {
        var counts = new List<long> { await CountJobsAsync($"state = {(int)JobState.DeadLettered}") };
        if (query.Names is { } names)
        {
            counts.Add(await CountJobsAsync($"name IN ({string.Join(", ", names.Select(static n => $"N'{n}'"))})"));
        }

        if (query.Queue is { } queue)
        {
            counts.Add(await CountJobsAsync($"queue = N'{queue}'"));
        }

        if (query.Tag is { } tag)
        {
            counts.Add(await CountAsync($"SELECT COUNT_BIG(*) FROM bellhop.job_index WHERE index_name = N'{IJobIndex.TagIndex}' AND value = N'{tag}'"));
        }

        return counts.Min();
    }

    private static string Literal(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);

    private Task<long> CountJobsAsync(string condition) =>
        CountAsync($"SELECT COUNT_BIG(*) FROM bellhop.jobs WHERE namespace = N'default' AND {condition}");

    private Task<long> CountAsync(string sql) => inventory.CountAsync(sql);

    private static InventoryStatement JobCounts(TimeSpan window) =>
        new(Sql.GetJobCounts, p => InventoryCases.Add(p, "window", SqlDbType.BigInt, window.Ticks));

    /// <summary>
    /// Measures each of <paramref name="statements"/> with whatever plan the server holds for its text, several at a time,
    /// in their order.
    /// </summary>
    private async Task<IReadOnlyList<QueryPlan>> MeasureEachAsync(IEnumerable<InventoryStatement> statements)
    {
        using var slots = new SemaphoreSlim(_concurrentReads);
        return await Task.WhenAll(statements.Select(async statement =>
        {
            await slots.WaitAsync(Ct);
            try
            {
                return await MeasureAsync(statement, cached: true);
            }
            finally
            {
                slots.Release();
            }
        }));
    }

    /// <summary>
    /// Measures <paramref name="statement"/> with a plan compiled for it; or, given <paramref name="compiledFor"/>, with
    /// the plan that command compiled and the server cached, as a store whose first call was that one runs it; or, when
    /// <paramref name="cached"/>, with whatever plan the server holds for its text.
    /// </summary>
    private Task<QueryPlan> MeasureAsync(InventoryStatement statement, InventoryStatement? compiledFor = null, bool cached = false) =>
        new InventoryCase("one read", _ => Task.FromResult(statement)).MeasureAsync(
            inventory.Db,
            inventory.Anchor,
            compiledFor is null ? null : new InventoryCase("first read", _ => Task.FromResult(compiledFor)),
            clearCache: !cached);

    private async Task<WebApplication> StartDashboardAsync()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(inventory.Anchor));
        builder.Services.AddBellhop(b => b.UseSqlServer(inventory.Db.ConnectionString).AddClient());
        var app = builder.Build();
        app.UseRouting();
        app.MapBellhopDashboard("/jobs");
        await app.StartAsync(Ct);
        return app;
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync("/jobs" + path, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "GET {0} answers: {1}", path, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static string Text(string[]? names) => names is null ? "" : string.Join("+", names);

    /// <summary>The value each filter of the jobs list takes when a combination gives it.</summary>
    private sealed record JobFilterValues(
        JobState State, string[] Name, string[] Names, string Queue, JobId Parent, DateTimeOffset From, DateTimeOffset Before, long After);

    /// <summary>One combination of the jobs list's filters, each null where it is not given.</summary>
    private sealed record JobFilterCombination(
        JobState? State, string[]? Names, string? Queue, JobId? Parent, DateTimeOffset? From, DateTimeOffset? Before, long? After)
    {
        /// <summary>No filter is given: the page is the newest jobs, or those below the cursor.</summary>
        public bool IsUnfiltered => State is null && Names is null && Queue is null && Parent is null && From is null && Before is null;

        public override string ToString() =>
            $"state {State}, names {Text(Names)}, queue {Queue}, parent {Parent?.Value}, from {From:O}, before {Before:O}, after {After}";
    }
}
