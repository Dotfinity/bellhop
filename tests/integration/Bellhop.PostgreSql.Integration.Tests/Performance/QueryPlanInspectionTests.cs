using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The plans of every retention cleanup statement and every statement behind the dashboard, on a store of
/// a million jobs and everything else a busy month leaves (<see cref="InventorySeed"/>), each run as the store sends it,
/// with the store's parameters: none scans a table, none reads many more rows than it uses, and none reads more than half
/// as much again when the store holds twice as many jobs, unless the case says why its reads follow its data. Statements
/// that write run in transactions that are rolled back. The jobs list and the dead letters are checked for every combination of their filters, and
/// every list of the JSON API is read through the dashboard on the same store. Seeding loads the server, so the class
/// runs with the measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class QueryPlanInspectionTests(InventoryDatabase inventory) : IClassFixture<InventoryDatabase>
{
    // A statement's reads are counted in rows, which do not depend on where the rows lie; a few more rows of an index's
    // edge or a probe that finds nothing are noise, a statement that reads the added rows reads thousands more.
    private const double _slack = 50;
    private const long _edgeBuffers = 30;
    private const int _pageSize = 51;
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
    [Trait("Req", "TECH-37")]
    public Task ACleanupStatement_ScansNoTable_AndReadsNoMoreWhenTheStoreHoldsTwiceAsManyJobs(string name) =>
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
    [Trait("Req", "TECH-37")]
    public Task ADashboardStatement_ScansNoTable_AndReadsNoMoreWhenTheStoreHoldsTwiceAsManyJobs(string name) =>
        CheckAsync(InventoryCases.Dashboard.Single(c => c.Name == name));

    /// <summary>
    /// The expired jobs' walk takes at most the count asked for, 500 by default, and with nothing expired reads only the
    /// edge of the index of finished transitions, once per state.
    /// </summary>
    [Theory]
    [InlineData("expired jobs, none expired", 0)]
    [InlineData("expired jobs, a backlog", 500)]
    [InlineData("expired jobs, a backlog, a batch of 100", 100)]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "TECH-37")]
    public async Task TheExpiredJobsWalk_TakesAtMostTheCountAsked_AndWithNoneExpiredReadsTheEdgeOfTheIndex(string name, int rows)
    {
        var measured = await InventoryCases.Cleanup.Single(c => c.Name == name).MeasureAsync(inventory.Db, inventory.Anchor);

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{name}: {measured.Plan.AllRowsRead:F0} rows read, {measured.Plan.AllBuffers} buffers, {measured.Plan.ExecutionMilliseconds:F0} ms{Environment.NewLine}{measured.Plan.Describe()}"));
        measured.Plan.ActualRows.Should().Be(rows, "a batch holds at most the count asked for, and the backlog fills it: {0}", measured.Plan.Describe());
        if (rows == 0)
        {
            measured.Plan.ScansOf("job_transitions").Where(n => QueryPlan.Text(n, "Index Name") == "job_transitions_finished")
                .Should().HaveCount(3, "each finished state's transitions are walked through the index: {0}", measured.Plan.Describe());
            measured.Plan.AllBuffers.Should().BeLessThanOrEqualTo(_edgeBuffers, "with nothing expired the walks stop at the index's edge: {0}", measured.Plan.Describe());
        }
    }

    /// <summary>
    /// The overview's counts by state read jobs_by_state alone, one entry per stored job of the namespace: an index-only
    /// scan for each state, never the table.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-37")]
    public async Task TheOverviewsCountsByState_ReadJobsByStateAlone_IndexOnly()
    {
        var measured = await InventoryCases.Dashboard.Single(c => c.Name == "overview counts").MeasureAsync(inventory.Db, inventory.Anchor);

        var jobs = measured.Plan.ScansOf("jobs").Where(n => QueryPlan.Text(n, "Index Name") == "jobs_by_state").ToList();
        jobs.Should().NotBeEmpty(measured.Plan.Describe());
        jobs.Should().OnlyContain(n => QueryPlan.Text(n, "Node Type") == "Index Only Scan", "the counts read no row of the table: {0}", measured.Plan.Describe());
        // The rolled-back writes of the other cases leave a few pages not all-visible, whose entries are checked in the table.
        jobs.Sum(n => n.GetProperty("Heap Fetches").GetDouble()).Should().BeLessThan(
            measured.Plan.RowsRead("jobs") / 10, "a vacuumed table's entries are almost all visible from the index: {0}", measured.Plan.Describe());
    }

    /// <summary>
    /// The jobs list for every combination of the filters a viewer can set (state, one name or several, queue, parent,
    /// created from and before, a cursor), as the store composes it: no plan scans a table. A combination without a
    /// created range reads at most four times the page or four times what its fewest-matching filter matches on its own,
    /// and a thousand more, so it is driven by the index of a filter it gives; the unfiltered first page walks the jobs'
    /// key from the newest under the page's limit and reads about a page. A created range is
    /// <see cref="AJobsListPageOfACreatedRange_ReadsAboutTheJobsInItsRange_NotEveryJobOutsideIt"/>.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-37")]
    public async Task TheJobsList_ForEveryCombinationOfItsFilters_ScansNoTable_AndWithoutACreatedRangeIsDrivenByAFilterItGives()
    {
        var failures = new List<string>();
        var report = new StringBuilder();
        var combinations = Combinations(Filters()).ToList();
        foreach (var combination in combinations)
        {
            var timed = combination.From is not null || combination.Before is not null;
            var (measured, read, fewest) = await MeasureJobsListAsync(combination);
            report.AppendLine(Line(combination, measured, read, fewest));
            var scanned = Scanned(measured, []);
            if (scanned.Count > 0 || (!timed && read > Bound(fewest)))
            {
                failures.Add(Failure(combination, measured, read, fewest, scanned));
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
    /// matches, whichever is more, and a thousand more.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-37")]
    public async Task TheJobsListByATagOrACorrelationId_ForEveryCombinationOfTheOtherFilters_ScansNoTable_AndIsDrivenByAFilterItGives()
    {
        var failures = new List<string>();
        var report = new StringBuilder();
        var cases = 0;
        foreach (var (tag, correlationId) in new (string?, string?)[] { (_customerTag, null), (null, _flow), (_customerTag, _flow) })
        {
            var walked = await CountAsync(correlationId is not null
                ? $"SELECT count(*) FROM bellhop.job_index WHERE index_name = '{IJobIndex.CorrelationIdIndex}' AND value = '{correlationId}'"
                : $"SELECT count(*) FROM bellhop.job_index WHERE index_name = '{IJobIndex.TagIndex}' AND value = '{tag}'");
            foreach (var combination in Combinations(Filters()))
            {
                cases++;
                var other = await FewestMatchesAsync(combination);
                var fewest = other == _noFilter ? walked : Math.Max(walked, other);
                var measured = await MeasureAsync(JobsByIndex(combination, tag, correlationId));
                var read = measured.Plan.RowsRead("jobs");
                var label = $"tag {tag}, correlation id {correlationId}, {combination}";
                report.AppendLine(CultureInfo.InvariantCulture, $"{label}: {read} jobs read, fewest {fewest}, {measured.Plan.AllBuffers} buffers, {Shape(measured.Plan)}");
                var scanned = Scanned(measured, []);
                if (scanned.Count > 0 || read > Bound(fewest))
                {
                    failures.Add(string.Create(CultureInfo.InvariantCulture, $"{label} read {read} jobs, fewest {fewest}, scanned [{string.Join(", ", scanned)}]:{Environment.NewLine}{measured.Plan.Describe()}"));
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        cases.Should().Be(3 * 192);
        string.Join(Environment.NewLine, failures).Should().BeEmpty("a value's page reads that value's jobs, or as few through another filter");
    }

    /// <summary>
    /// The dead letters for every combination of their filters (one name or several, queue, dead-lettered from and before,
    /// a cursor), without a tag and with one: no plan scans a table, and none reads more than four times the page or four
    /// times what its fewest-matching filter matches on its own (the dead letters, a name, a queue, a tag's entries), and a
    /// thousand more, or the dead letters: a time bound is judged on each dead letter
    /// walked, as the store says, so a page with one may walk them all.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "TECH-37")]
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
                                var label = FormattableString.Invariant($"tag {tag}, names {Text(names)}, queue {queue}, from {from:O}, before {before:O}, after {after}");
                                var measured = await MeasureAsync(DeadLetters(query, after));
                                var read = measured.Plan.RowsRead("jobs");
                                var fewest = await FewestDeadLettersAsync(query);
                                report.AppendLine(CultureInfo.InvariantCulture, $"{label}: {read} jobs read, fewest {fewest}, {measured.Plan.AllBuffers} buffers, {Shape(measured.Plan)}");
                                var scanned = Scanned(measured, []);
                                if (scanned.Count > 0 || read > Math.Max(Bound(fewest), deadLetters + _pageSize + 100))
                                {
                                    failures.Add(string.Create(CultureInfo.InvariantCulture, $"{label} read {read} jobs, fewest {fewest}, scanned [{string.Join(", ", scanned)}]:{Environment.NewLine}{measured.Plan.Describe()}"));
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
    [Trait("Req", "TECH-37")]
    public async Task AJobsListPageOfACreatedRange_ReadsAboutTheJobsInItsRange_NotEveryJobOutsideIt()
    {
        var anchor = inventory.Anchor;
        var failures = new List<string>();
        var combinations = Combinations(Filters()).Where(c => c.From is not null || c.Before is not null).Concat(
        [
            new JobFilterCombination(null, null, null, null, anchor - TimeSpan.FromDays(29), anchor - TimeSpan.FromDays(28), null),
            new JobFilterCombination(null, null, null, null, anchor - TimeSpan.FromDays(20), anchor - TimeSpan.FromDays(19), null),
            new JobFilterCombination(null, null, null, null, null, anchor - TimeSpan.FromDays(29), null),
        ]);
        foreach (var combination in combinations)
        {
            var (measured, read, fewest) = await MeasureJobsListAsync(combination);
            TestContext.Current.TestOutputHelper?.WriteLine(Line(combination, measured, read, fewest));
            if (read > Bound(fewest))
            {
                failures.Add(Failure(combination, measured, read, fewest, []));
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
    [Trait("Req", "TECH-37")]
    public async Task TheSeenNodesPage_ReadsTheRecentRecordsThroughTheirIndex_NotTheStaleRecordsPastTheCursor()
    {
        var failures = new List<string>();
        foreach (var name in new[] { "overview worker nodes", "nodes page", "nodes page, later" })
        {
            var measured = await InventoryCases.Dashboard.Single(c => c.Name == name).MeasureAsync(inventory.Db, inventory.Anchor);
            var read = measured.Plan.RowsRead("nodes");
            var recent = await CountAsync($"SELECT count(*) FROM bellhop.nodes WHERE last_heartbeat_at >= '{inventory.Anchor - TimeSpan.FromDays(1):O}'::timestamptz");
            TestContext.Current.TestOutputHelper?.WriteLine($"{name}: {read} node records read, {recent} with a recent heartbeat, {measured.Plan.AllBuffers} buffers{Environment.NewLine}{measured.Plan.Describe()}");
            if (read > (2 * recent) + _pageSize)
            {
                failures.Add($"{name} read {read} node records, {recent} of them recent:{Environment.NewLine}{measured.Plan.Describe()}");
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
    public async Task EveryListOfTheJsonApi_AnswersOnePageOfAtMostItsSize_AndNamesTheNextWhereMoreFollow()
    {
        await using var host = await DashboardHost.StartAsync(inventory.Db.ConnectionString, bellhop: b => b.AddClient());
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
            var first = await GetAsync(host, path);
            first.GetProperty(items).GetArrayLength().Should().Be(size, "{0} answers one full page, as the store holds more", path);
            if (!paged)
            {
                continue;
            }

            var next = first.GetProperty("next").GetString();
            next.Should().NotBeNull("{0} names the next page, as more follow", path);
            var second = await GetAsync(host, path + (path.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "after=" + Uri.EscapeDataString(next!));
            second.GetProperty(items).GetArrayLength().Should().BeInRange(1, size, "the next page of {0} is one page too", path);
        }

        (await GetAsync(host, "/api/overview")).GetProperty("moreNodes").GetBoolean().Should().BeTrue("more than 25 worker nodes have a recent heartbeat");
        var job = await GetAsync(host, $"/api/jobs/{InventoryCases.Id(InventorySeed.FanOutParent).Value}");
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
            $"| {inventoryCase.Name} | {Shape(full.Plan)} | {half.Plan.AllRowsRead:F0} / {full.Plan.AllRowsRead:F0} | {half.Plan.AllBuffers} / {full.Plan.AllBuffers} | {full.Plan.ExecutionMilliseconds:F1} |"));
        TestContext.Current.TestOutputHelper?.WriteLine($"At half the jobs:{Environment.NewLine}{half.Plan.Describe()}At every job:{Environment.NewLine}{full.Plan.Describe()}");
        inventoryCase.Returns.Should().NotBeNull("a case says how many rows it finds at least, or that it finds none");
        foreach (var (size, measured) in new[] { ("half the jobs", half), ("every job", full) })
        {
            var found = Math.Max(measured.Plan.ActualRows, measured.Plan.RowsWritten);
            if (inventoryCase.Returns == 0)
            {
                found.Should().Be(0, "the case finds nothing by design with {0} stored: {1}", size, measured.Plan.Describe());
            }
            else
            {
                found.Should().BeGreaterThanOrEqualTo(inventoryCase.Returns!.Value, "the statement finds what the seed holds with {0} stored: {1}", size, measured.Plan.Describe());
                measured.Plan.AllRowsRead.Should().BePositive("the statement reads the rows it finds with {0} stored: {1}", size, measured.Plan.Describe());
            }

            Scanned(measured, inventoryCase.WholeTables).Should().BeEmpty(
                "the statement reads through indexes with {0} stored, sequential scans counted {1}: {2}",
                size,
                string.Join(", ", measured.SequentialScans.Select(s => $"{s.Key} {s.Value}")),
                measured.Plan.Describe());
        }

        if (inventoryCase.MaxRows is { } most)
        {
            foreach (var (size, measured) in new[] { ("half the jobs", half), ("every job", full) })
            {
                measured.Plan.AllRowsRead.Should().BeLessThanOrEqualTo(
                    most, "the statement reads about what it uses with {0} stored, not rows past it: {1}", size, measured.Plan.Describe());
            }
        }

        if (inventoryCase.Grows is null)
        {
            full.Plan.AllRowsRead.Should().BeLessThanOrEqualTo(
                (half.Plan.AllRowsRead * 3 / 2) + _slack,
                "the statement reads about as many rows with twice the jobs: {0}, then {1}{2}{3}",
                half.Plan.AllRowsRead,
                full.Plan.AllRowsRead,
                Environment.NewLine,
                full.Plan.Describe());
        }
        else
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"Its reads follow its data: {inventoryCase.Grows}.");
        }
    }

    private static IEnumerable<TheoryDataRow<string>> Rows(IEnumerable<InventoryCase> cases) =>
        cases.Select(c => new TheoryDataRow<string>(c.Name));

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

    private async Task<(MeasuredPlan Measured, double Read, long Fewest)> MeasureJobsListAsync(JobFilterCombination combination)
    {
        var fewest = await FewestMatchesAsync(combination);
        var measured = await MeasureAsync(JobsList(combination));
        return (measured, measured.Plan.RowsRead("jobs"), fewest);
    }

    private static string Line(JobFilterCombination combination, MeasuredPlan measured, double read, long fewest) =>
        string.Create(CultureInfo.InvariantCulture, $"{combination}: {read} jobs read, fewest {fewest}, {measured.Plan.AllBuffers} buffers, {Shape(measured.Plan)}");

    private static string Failure(JobFilterCombination combination, MeasuredPlan measured, double read, long fewest, List<string> scanned) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{combination} read {read} jobs, more than {Bound(fewest)}, or scanned [{string.Join(", ", scanned)}]:{Environment.NewLine}{measured.Plan.Describe()}");

    /// <summary>The tables the plan scans, or the server counted a sequential scan of in the statement's transaction, other than <paramref name="allowed"/>.</summary>
    private static List<string> Scanned(MeasuredPlan measured, IReadOnlyList<string> allowed) =>
        [.. measured.Plan.Nodes
            .Where(n => QueryPlan.Text(n, "Node Type") == "Seq Scan")
            .Select(n => QueryPlan.Text(n, "Relation Name") ?? "?")
            .Concat(measured.SequentialScans.Keys)
            .Where(table => !allowed.Contains(table))
            .Distinct(StringComparer.Ordinal)];

    /// <summary>The plan's scans, each as its type, index and table, in tree order, once each.</summary>
    private static string Shape(QueryPlan plan) => string.Join(
        ", ",
        plan.Nodes
            .Where(n => QueryPlan.Text(n, "Relation Name") is not null)
            .Select(n => $"{QueryPlan.Text(n, "Node Type")} {QueryPlan.Text(n, "Index Name") ?? ""} on {QueryPlan.Text(n, "Relation Name")}".Replace("  ", " ", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal));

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
        return new InventoryStatement(Sql.QueryJobs(query, c.Names?.Length ?? 0, c.After is not null), p =>
        {
            InventoryCases.Add(p, "after_id", NpgsqlDbType.Bigint, c.After);
            InventoryCases.Add(p, "name", NpgsqlDbType.Text, c.Names?[0]);
            InventoryCases.Add(p, "state", NpgsqlDbType.Integer, (int?)c.State);
            InventoryCases.Add(p, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, c.Names);
            InventoryCases.Add(p, "queue", NpgsqlDbType.Text, c.Queue);
            InventoryCases.Add(p, "parent_id", NpgsqlDbType.Text, c.Parent?.Value);
            InventoryCases.Add(p, "from", NpgsqlDbType.TimestampTz, c.From);
            InventoryCases.Add(p, "before", NpgsqlDbType.TimestampTz, c.Before);
            InventoryCases.Add(p, "size", NpgsqlDbType.Integer, _pageSize);
        });
    }

    /// <summary><see cref="StoreSql.QueryJobsByIndex"/> for the combination, with the parameters <c>QueryJobsAsync</c> gives it.</summary>
    private static InventoryStatement JobsByIndex(JobFilterCombination c, string? tag, string? correlationId)
    {
        var (index, value, alsoIndex, alsoValue) = correlationId is not null
            ? (IJobIndex.CorrelationIdIndex, correlationId, IJobIndex.TagIndex, tag)
            : (IJobIndex.TagIndex, tag!, IJobIndex.CorrelationIdIndex, null);
        return new InventoryStatement(Sql.QueryJobsByIndex, p =>
        {
            InventoryCases.Add(p, "index_name", NpgsqlDbType.Text, index);
            InventoryCases.Add(p, "value", NpgsqlDbType.Text, value);
            InventoryCases.Add(p, "also_index", NpgsqlDbType.Text, alsoIndex);
            InventoryCases.Add(p, "also_value", NpgsqlDbType.Text, alsoValue);
            InventoryCases.Add(p, "after", NpgsqlDbType.Text, c.After is { } after ? InventoryCases.Id(after).Value : null);
            InventoryCases.Add(p, "state", NpgsqlDbType.Integer, (int?)c.State);
            InventoryCases.Add(p, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, c.Names);
            InventoryCases.Add(p, "queue", NpgsqlDbType.Text, c.Queue);
            InventoryCases.Add(p, "parent_id", NpgsqlDbType.Text, c.Parent?.Value);
            InventoryCases.Add(p, "from", NpgsqlDbType.TimestampTz, c.From);
            InventoryCases.Add(p, "before", NpgsqlDbType.TimestampTz, c.Before);
            InventoryCases.Add(p, "size", NpgsqlDbType.Integer, _pageSize);
        });
    }

    /// <summary>The dead letters' statement for the query, with the parameters <c>QueryDeadLetteredJobsAsync</c> gives it.</summary>
    private static InventoryStatement DeadLetters(DeadLetterQuery query, long? after) =>
        new(query.Tag is null ? Sql.QueryDeadLetteredJobs(query, query.Names?.Count ?? 0, after is not null) : Sql.QueryDeadLetteredJobsByTag, p =>
        {
            InventoryCases.Add(p, "after_id", NpgsqlDbType.Bigint, after);
            InventoryCases.Add(p, "after", NpgsqlDbType.Text, after is { } id ? InventoryCases.Id(id).Value : null);
            InventoryCases.Add(p, "tag", NpgsqlDbType.Text, query.Tag);
            InventoryCases.Add(p, "name", NpgsqlDbType.Text, query.Names?[0]);
            InventoryCases.Add(p, "names", NpgsqlDbType.Array | NpgsqlDbType.Text, query.Names?.ToArray());
            InventoryCases.Add(p, "queue", NpgsqlDbType.Text, query.Queue);
            InventoryCases.Add(p, "from", NpgsqlDbType.TimestampTz, query.DeadLetteredFrom);
            InventoryCases.Add(p, "before", NpgsqlDbType.TimestampTz, query.DeadLetteredBefore);
            InventoryCases.Add(p, "size", NpgsqlDbType.Integer, _pageSize);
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
            counts.Add(await CountJobsAsync($"name IN ({string.Join(", ", names.Select(n => $"'{n}'"))})"));
        }

        if (c.Queue is { } queue)
        {
            counts.Add(await CountJobsAsync($"queue = '{queue}'"));
        }

        if (c.Parent is { } parent)
        {
            counts.Add(await CountJobsAsync($"parent_id = '{parent.Value}'"));
        }

        if (c.From is not null || c.Before is not null)
        {
            counts.Add(await CountJobsAsync($"created_at >= '{c.From ?? DateTimeOffset.MinValue:O}'::timestamptz AND created_at < '{c.Before ?? DateTimeOffset.MaxValue:O}'::timestamptz"));
        }

        return counts.Count == 0 ? _noFilter : counts.Min();
    }

    /// <summary>
    /// The fewest jobs of the default namespace any one filter of the dead letters' query matches on its own: the dead
    /// letters, which jobs_by_state serves; the jobs of a name or a queue, whose index holds every state; a tag's entries.
    /// </summary>
    private async Task<long> FewestDeadLettersAsync(DeadLetterQuery query)
    {
        var deadLettered = $"state = {(int)JobState.DeadLettered}";
        var counts = new List<long> { await CountJobsAsync(deadLettered) };
        if (query.Names is { } names)
        {
            counts.Add(await CountJobsAsync($"name IN ({string.Join(", ", names.Select(n => $"'{n}'"))})"));
        }

        if (query.Queue is { } queue)
        {
            counts.Add(await CountJobsAsync($"queue = '{queue}'"));
        }

        if (query.Tag is { } tag)
        {
            counts.Add(await CountAsync($"SELECT count(*) FROM bellhop.job_index WHERE index_name = '{IJobIndex.TagIndex}' AND value = '{tag}'"));
        }

        return counts.Min();
    }

    private Task<long> CountJobsAsync(string condition) =>
        CountAsync($"SELECT count(*) FROM bellhop.jobs WHERE namespace = 'default' AND {condition}");

    private Task<long> CountAsync(string sql) => inventory.CountAsync(sql);

    private Task<MeasuredPlan> MeasureAsync(InventoryStatement statement) =>
        new InventoryCase("one read", _ => Task.FromResult(statement)).MeasureAsync(inventory.Db, inventory.Anchor);

    private static async Task<JsonElement> GetAsync(DashboardHost host, string path)
    {
        using var response = await host.Client.GetAsync(DashboardHost.Path + path, Ct);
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
        public override string ToString() =>
            $"state {State}, names {Text(Names)}, queue {Queue}, parent {Parent?.Value}, from {From:O}, before {Before:O}, after {After}";
    }
}
