using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Sqlite.Storage;
using Bellhop.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests.Performance;

/// <summary>
/// The plans of every retention cleanup statement and every statement behind the dashboard, on a store of
/// a million jobs and everything else a busy month leaves (<see cref="InventorySeed"/>), each run as the store sends it,
/// with the store's values bound: none scans a table, none runs many more steps than it uses, and none runs more than
/// half as many steps again when the store holds twice as many jobs, unless the case says why its reads follow its data.
/// SQLite plans without statistics, and the store gathers none, so the plans are its planner's own rules. Statements that
/// write run in transactions that are rolled back. The jobs list and the dead letters are checked for every combination
/// of their filters, and every list of the JSON API is read through the dashboard on the same store. Seeding loads the
/// machine, so the class runs with the measurements.
/// </summary>
/// <remarks>
/// Work is counted in steps of SQLite's virtual machine (<c>sqlite3_stmt_status</c>), which count every row and index
/// entry a statement visits whatever the B-trees' depth, so they are comparable at the two sizes; pages fetched are
/// reported beside them. A table scan is a <c>SCAN</c> of a store table in <c>EXPLAIN QUERY PLAN</c> without an index,
/// or a transient index SQLite builds over one.
/// </remarks>
[Collection(Measurements.Name)]
public sealed class QueryPlanInspectionTests(InventoryDatabase inventory) : IClassFixture<InventoryDatabase>
{
    // A few more steps at an index's edge, or a probe that finds nothing, are noise; a statement that reads the added rows
    // runs tens of thousands more.
    private const double _slack = 200;
    private const int _pageSize = 51;
    private const string _customerTag = "customer:42";
    private const string _flow = "flow-62500";

    // The primary key of job_index, (index_name, value, job_id), which SQLite names for the table.
    private const string _jobIndexKey = "sqlite_autoindex_bellhop_job_index_1";

    // The most VM steps a statement of the jobs list or the dead letters runs per job its walk reads, an index entry and
    // a row with its summary columns, filters and sort included; calibrated on the seed's walks.
    private const double _stepsPerJob = 25;

    // The index the list without a filter walks, from the namespace's newest job or the cursor.
    private const string _byNamespace = "bellhop_jobs_by_namespace";

    private static SqliteStoreSql Sql => InventoryCases.Sql;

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
    [Trait("Req", "TECH-42")]
    public Task ACleanupStatement_ScansNoTable_AndRunsNoMoreStepsWhenTheStoreHoldsTwiceAsManyJobs(string name) =>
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
    [Trait("Req", "TECH-42")]
    public Task ADashboardStatement_ScansNoTable_AndRunsNoMoreStepsWhenTheStoreHoldsTwiceAsManyJobs(string name) =>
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
    [Trait("Req", "TECH-42")]
    public async Task TheExpiredJobsWalk_TakesAtMostTheCountAsked_AndWithNoneExpiredReadsTheEdgeOfTheIndex(string name, int rows)
    {
        var measured = await InventoryCases.Cleanup.Single(c => c.Name == name).MeasureAsync(inventory.Db, inventory.Anchor);

        TestContext.Current.TestOutputHelper?.WriteLine($"{inventory.Timings}{Environment.NewLine}{name}:{Environment.NewLine}{measured.Describe()}");
        measured.Rows.Should().Be(rows, "a batch holds at most the count asked for, and the backlog fills it: {0}", measured.Describe());
        measured.Plan.Count(s => s.Detail.Contains("INDEX bellhop_job_transitions_finished", StringComparison.Ordinal)).Should().Be(
            3, "each finished state's transitions are walked through the index: {0}", measured.Describe());
        if (rows == 0)
        {
            measured.Steps.Should().BeLessThanOrEqualTo(400, "with nothing expired the walks stop at the index's edge: {0}", measured.Describe());
        }
    }

    /// <summary>
    /// The overview's counts by state read jobs_by_state alone, one entry per stored job of the namespace: a walk of the
    /// covering index, never the table.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-42")]
    public async Task TheOverviewsCountsByState_ReadJobsByStateAlone_FromTheIndex()
    {
        var measured = await InventoryCases.Dashboard.Single(c => c.Name == "overview counts by state").MeasureAsync(inventory.Db, inventory.Anchor);

        TestContext.Current.TestOutputHelper?.WriteLine(measured.Describe());
        measured.Plan.Where(s => s.Detail.Contains(" j ", StringComparison.Ordinal) || s.Detail.EndsWith(" j", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Detail.Should().Contain("USING COVERING INDEX bellhop_jobs_by_state", "the counts read no row of the table: {0}", measured.Describe());
    }

    /// <summary>
    /// The seen-nodes page, with 10,000 node records, almost all stopped, and a few with a recent heartbeat spread over
    /// the names: the heartbeat part reads the recent records through nodes_by_heartbeat, not every stale record between
    /// the page's nodes, as a walk of the nodes in name order from the cursor would.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "TECH-42")]
    public async Task TheSeenNodesPage_ReadsTheRecentRecordsThroughTheirIndex_NotTheStaleRecordsPastTheCursor()
    {
        var failures = new List<string>();
        foreach (var name in new[] { "overview worker nodes", "nodes page", "nodes page, later" })
        {
            var measured = await InventoryCases.Dashboard.Single(c => c.Name == name).MeasureAsync(inventory.Db, inventory.Anchor);
            TestContext.Current.TestOutputHelper?.WriteLine($"{name}:{Environment.NewLine}{measured.Describe()}");
            if (!measured.Plan.Any(s => s.Detail.StartsWith("SEARCH n USING INDEX bellhop_nodes_by_heartbeat", StringComparison.Ordinal)))
            {
                failures.Add($"{name} does not read the nodes through nodes_by_heartbeat:{Environment.NewLine}{measured.Describe()}");
            }
        }

        string.Join(Environment.NewLine, failures).Should().BeEmpty("a page of the nodes seen reads the recent records, not every stopped node's");
    }

    /// <summary>
    /// The jobs list for every combination of the filters a viewer can set (state, one name or several, queue, parent,
    /// created from and before, a cursor), as the store composes it: no plan scans a table, and each page is read through
    /// the index the store names for the filters given (the parent's, else the name's, else the state's, else the queue's,
    /// else the creation time's: SQLite plans without statistics, so the store chooses), running at most
    /// <see cref="_stepsPerJob"/> steps for each job that index holds for the filter, and two pages and a thousand more.
    /// The unfiltered list walks the namespace's index from the newest job, or from the cursor, under the page's LIMIT:
    /// most of the seed's jobs are of the default namespace, so it is bound to about two pages.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-42")]
    public async Task TheJobsList_ForEveryCombinationOfItsFilters_ScansNoTable_AndIsDrivenByTheIndexOfAFilterItGives()
    {
        var failures = new List<string>();
        var report = new StringBuilder();
        var combinations = Combinations(Filters()).ToList();
        foreach (var combination in combinations)
        {
            var failure = await CheckJobsListAsync(combination, report);
            if (failure is not null)
            {
                failures.Add(failure);
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        combinations.Should().HaveCount(2 * 3 * 2 * 2 * 2 * 2 * 2, "every combination of seven filters, the name given as one or as several");
        string.Join(Environment.NewLine, failures).Should().BeEmpty("each page is read through the index of a filter it gives");
    }

    /// <summary>
    /// The jobs list without a filter for a namespace with no jobs, beside the million of the others: it walks the
    /// namespace's own entries of jobs_by_namespace, none here, not the other namespaces' jobs, from the newest and from a
    /// cursor alike.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(900_000L)]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-42")]
    public async Task TheUnfilteredJobsList_OfANamespaceWithNoJobs_ReadsNoOtherNamespacesJobs(long? after)
    {
        var combination = new JobFilterCombination(null, null, null, null, null, null, after);
        var statement = JobsList(combination);
        var values = new Dictionary<string, object?>(statement.Parameters, StringComparer.Ordinal) { ["namespace"] = "empty" };

        var measured = await MeasureAsync(statement with { Parameters = values });

        TestContext.Current.TestOutputHelper?.WriteLine(Line($"namespace empty, {combination}", measured, 0));
        measured.TableScans.Should().BeEmpty(measured.Describe());
        Walks(measured, _byNamespace).Should().BeTrue("the list walks the namespace's index: {0}", measured.Describe());
        measured.Rows.Should().Be(0);
        ((double)measured.Steps).Should().BeLessThanOrEqualTo(1000, "the walk finds no entry of the namespace: {0}", measured.Describe());
    }

    /// <summary>
    /// The jobs list filtered by a tag or a correlation id, or both, with every combination of the other filters: each
    /// walks the value's entries in job_index's key (the correlation id's when both are given) and probes each one's job
    /// by its rowid, so it runs at most <see cref="_stepsPerJob"/> steps for each of the value's entries, and two pages and
    /// a thousand more.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    [Trait("Req", "TECH-42")]
    public async Task TheJobsListByATagOrACorrelationId_ForEveryCombinationOfTheOtherFilters_ScansNoTable_AndWalksTheValuesEntries()
    {
        var failures = new List<string>();
        var report = new StringBuilder();
        var cases = 0;
        foreach (var (tag, correlationId) in new (string?, string?)[] { (_customerTag, null), (null, _flow), (_customerTag, _flow) })
        {
            var walked = await CountAsync(correlationId is not null
                ? $"SELECT count(*) FROM \"bellhop_job_index\" WHERE index_name = '{IJobIndex.CorrelationIdIndex}' AND value = '{correlationId}'"
                : $"SELECT count(*) FROM \"bellhop_job_index\" WHERE index_name = '{IJobIndex.TagIndex}' AND value = '{tag}'");
            foreach (var combination in Combinations(Filters()))
            {
                cases++;
                var measured = await MeasureAsync(JobsByIndex(combination, tag, correlationId));
                var label = $"tag {tag}, correlation id {correlationId}, {combination}";
                report.AppendLine(Line(label, measured, walked));
                if (measured.TableScans.Count > 0 || !Walks(measured, _jobIndexKey) || measured.Steps > Bound(walked))
                {
                    failures.Add(Failure(label, measured, walked, measured.TableScans));
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        cases.Should().Be(3 * 192);
        string.Join(Environment.NewLine, failures).Should().BeEmpty("a value's page reads that value's entries and their jobs");
    }

    /// <summary>
    /// The dead letters for every combination of their filters (one name or several, queue, dead-lettered from and before,
    /// a cursor), without a tag and with one: no plan scans a table. Without a tag the page walks jobs_by_state's dead
    /// letters from the cursor and judges every other filter on each, so it may walk them all for a page; with a tag it
    /// walks the tag's entries in job_index's key. Each runs at most <see cref="_stepsPerJob"/> steps for each job it may
    /// walk, and two pages and a thousand more.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "TECH-42")]
    public async Task TheDeadLetters_ForEveryCombinationOfTheirFilters_ScanNoTable_AndAreDrivenByTheirIndex()
    {
        var anchor = inventory.Anchor;
        var deadLetters = await CountJobsAsync($"state = {(int)JobState.DeadLettered}");
        var tagged = await CountAsync($"SELECT count(*) FROM \"bellhop_job_index\" WHERE index_name = '{IJobIndex.TagIndex}' AND value = '{_customerTag}'");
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
                                var walked = tag is null ? deadLetters : tagged;
                                report.AppendLine(Line(label, measured, walked));
                                if (measured.TableScans.Count > 0 || !Walks(measured, tag is null ? "bellhop_jobs_by_state" : _jobIndexKey) || measured.Steps > Bound(walked))
                                {
                                    failures.Add(Failure(label, measured, walked, measured.TableScans));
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
    /// A page of the jobs list with a created range, a day's range a month back and 20 days back, its last page, and the
    /// jobs created before a time a month back: each reads the range's entries of jobs_by_created, not every job created
    /// after it, as a walk of the rowids down from the newest would, nor every job below the cursor on the range's last
    /// page.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-42")]
    public async Task AJobsListPageOfACreatedRange_ReadsAboutTheJobsInItsRange_NotEveryJobOutsideIt()
    {
        var anchor = inventory.Anchor;
        var failures = new List<string>();
        var report = new StringBuilder();
        foreach (var combination in new[]
        {
            new JobFilterCombination(null, null, null, null, anchor - TimeSpan.FromDays(29), anchor - TimeSpan.FromDays(28), null),
            new JobFilterCombination(null, null, null, null, anchor - TimeSpan.FromDays(20), anchor - TimeSpan.FromDays(19), null),
            new JobFilterCombination(null, null, null, null, anchor - TimeSpan.FromDays(20), anchor - TimeSpan.FromDays(19), 360_000),
            new JobFilterCombination(null, null, null, null, null, anchor - TimeSpan.FromDays(29), null),
        })
        {
            var failure = await CheckJobsListAsync(combination, report);
            if (failure is not null)
            {
                failures.Add(failure);
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        string.Join(Environment.NewLine, failures).Should().BeEmpty("a page of a range reads about the range's jobs, not every job outside it");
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
    [Trait("Req", "TECH-42")]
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
        (inventoryCase.MaxSteps is not null || inventoryCase.Grows is not null).Should().BeTrue("a case bounds its steps or says why they grow");
        (inventoryCase.NewestFirst.Count == 0 || inventoryCase.MaxSteps is not null).Should().BeTrue("a walk from the newest is bounded by its steps");
        var half = inventory.AtHalf[inventoryCase.Name];
        var full = await inventoryCase.MeasureAsync(inventory.Db, inventory.Anchor);

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {inventoryCase.Name} | {full.Shape()} | {half.Steps} / {full.Steps} | {half.Pages} / {full.Pages} | {half.FullScanSteps} / {full.FullScanSteps} |"));
        TestContext.Current.TestOutputHelper?.WriteLine($"At half the jobs:{Environment.NewLine}{half.Describe()}At every job:{Environment.NewLine}{full.Describe()}");
        inventoryCase.Returns.Should().NotBeNull("a case says how many rows it finds at least, or that it finds none");
        foreach (var (size, measured) in new[] { ("half the jobs", half), ("every job", full) })
        {
            var found = Math.Max(measured.Rows, measured.Written);
            if (inventoryCase.Returns == 0)
            {
                found.Should().Be(0, "the case finds nothing by design with {0} stored: {1}", size, measured.Describe());
            }
            else
            {
                found.Should().BeGreaterThanOrEqualTo(inventoryCase.Returns!.Value, "the statement finds what the seed holds with {0} stored: {1}", size, measured.Describe());
            }

            measured.TableScans.Except(inventoryCase.WholeTables).Except(inventoryCase.NewestFirst).Should().BeEmpty(
                "the statement reads through indexes with {0} stored: {1}", size, measured.Describe());
        }

        if (inventoryCase.MaxSteps is { } most)
        {
            foreach (var (size, measured) in new[] { ("half the jobs", half), ("every job", full) })
            {
                ((double)measured.Steps).Should().BeLessThanOrEqualTo(
                    most, "the statement reads about what it uses with {0} stored, not rows past it: {1}", size, measured.Describe());
            }
        }

        if (inventoryCase.Grows is null)
        {
            ((double)full.Steps).Should().BeLessThanOrEqualTo(
                (half.Steps * 3.0 / 2) + _slack,
                "the statement runs about as many steps with twice the jobs: {0}, then {1}{2}{3}",
                half.Steps,
                full.Steps,
                Environment.NewLine,
                full.Describe());
            ((double)full.FullScanSteps).Should().BeLessThanOrEqualTo(
                (half.FullScanSteps * 3.0 / 2) + _slack,
                "a full scan the statement runs, of an index, a subquery's rows or a foreign key's table, steps as often with twice the jobs: {0}, then {1}{2}{3}",
                half.FullScanSteps,
                full.FullScanSteps,
                Environment.NewLine,
                full.Describe());
        }
        else
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"Its reads follow its data: {inventoryCase.Grows}.");
        }
    }

    private static IEnumerable<TheoryDataRow<string>> Rows(IEnumerable<InventoryCase> cases) =>
        cases.Select(c => new TheoryDataRow<string>(c.Name));

    /// <summary>
    /// <see cref="_stepsPerJob"/> for each job a walk reads, at most the <paramref name="walked"/> jobs the index holds for
    /// the filter it is driven by, and two pages and a thousand more.
    /// </summary>
    private static double Bound(long walked) => (_stepsPerJob * (walked + (2 * _pageSize))) + 1000;

    /// <summary>
    /// Measures the jobs list's statement for the combination and answers why it fails, if it does: a table scanned, the
    /// store's index for its driving filter not walked, or more steps than that filter's jobs take.
    /// </summary>
    private async Task<string?> CheckJobsListAsync(JobFilterCombination combination, StringBuilder report)
    {
        var (index, walked) = await DrivenByAsync(combination);
        var measured = await MeasureAsync(JobsList(combination));
        report.AppendLine(Line(combination.ToString(), measured, walked));
        var scanned = measured.TableScans;
        var driven = Walks(measured, index);
        return scanned.Count > 0 || !driven || measured.Steps > Bound(walked)
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{combination} ran {measured.Steps} steps, more than {Bound(walked)}, or did not walk {index}, or scanned [{string.Join(", ", scanned)}]:{Environment.NewLine}{measured.Describe()}")
            : null;
    }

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

    /// <summary>Whether the plan reads <paramref name="index"/> by a range of its key.</summary>
    private static bool Walks(MeasuredStatement measured, string index) =>
        measured.Plan.Any(s => s.Detail.StartsWith("SEARCH ", StringComparison.Ordinal) && s.Detail.Contains($"INDEX {index} (", StringComparison.Ordinal));

    private static string Line(string label, MeasuredStatement measured, long walked) => string.Create(
        CultureInfo.InvariantCulture,
        $"{label}: {measured.Steps} steps, {measured.Pages} pages, {measured.Rows} rows, walks up to {walked}, {measured.Steps / (double)(walked + (2 * _pageSize)):F1} steps a job, {measured.Shape()}");

    private static string Failure(string label, MeasuredStatement measured, long walked, IReadOnlyList<string> scanned) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{label} ran {measured.Steps} steps, more than {Bound(walked)}, or scanned [{string.Join(", ", scanned)}]:{Environment.NewLine}{measured.Describe()}");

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

    /// <summary><see cref="SqliteStoreSql.QueryJobs"/> for the combination, with the values <c>QueryJobsAsync</c> binds.</summary>
    private static InventoryStatement JobsList(JobFilterCombination c)
    {
        var query = new JobQuery(c.State, c.Names, c.Queue, null, null, c.Parent, c.From, c.Before);
        var values = Filtered(c);
        values["after_id"] = c.After;
        for (var i = 0; i < (c.Names?.Length ?? 0); i++)
        {
            values[string.Create(CultureInfo.InvariantCulture, $"name_{i}")] = c.Names![i];
        }

        return new InventoryStatement(Sql.QueryJobs(query, c.Names?.Length ?? 0, c.After is not null), values);
    }

    /// <summary><see cref="SqliteStoreSql.QueryJobsByIndex"/> for the combination, with the values <c>QueryJobsAsync</c> binds.</summary>
    private static InventoryStatement JobsByIndex(JobFilterCombination c, string? tag, string? correlationId)
    {
        var (index, value, alsoIndex, alsoValue) = correlationId is not null
            ? (IJobIndex.CorrelationIdIndex, correlationId, IJobIndex.TagIndex, tag)
            : (IJobIndex.TagIndex, tag!, IJobIndex.CorrelationIdIndex, null);
        var values = Filtered(c);
        values["index_name"] = index;
        values["value"] = value;
        values["also_index"] = alsoIndex;
        values["also_value"] = alsoValue;
        values["after"] = c.After is { } after ? InventorySeed.Text(after) : null;
        return new InventoryStatement(Sql.QueryJobsByIndex, values);
    }

    private static Dictionary<string, object?> Filtered(JobFilterCombination c) => InventoryCases.Values(
        ("state", (int?)c.State),
        ("names", c.Names is null ? null : JsonSerializer.Serialize(c.Names)),
        ("queue", c.Queue),
        ("parent_id", c.Parent?.Value),
        ("from", c.From?.UtcTicks),
        ("before", c.Before?.UtcTicks),
        ("size", _pageSize));

    /// <summary>The dead letters' statement for the query, with the values <c>QueryDeadLetteredJobsAsync</c> binds.</summary>
    private static InventoryStatement DeadLetters(DeadLetterQuery query, long? after) => new(
        query.Tag is null ? Sql.QueryDeadLetteredJobs(query, after is not null) : Sql.QueryDeadLetteredJobsByTag,
        InventoryCases.Values(
            ("after_id", query.Tag is null ? after : null),
            ("after", after is { } id ? InventorySeed.Text(id) : null),
            ("names", query.Names is null ? null : JsonSerializer.Serialize(query.Names)),
            ("queue", query.Queue),
            ("tag", query.Tag),
            ("from", query.DeadLetteredFrom?.UtcTicks),
            ("before", query.DeadLetteredBefore?.UtcTicks),
            ("size", _pageSize)));

    /// <summary>
    /// The index the store's statement for the combination is driven by, as <see cref="SqliteStoreSql.QueryJobs"/>
    /// chooses it, and the jobs that index holds for the filter: the parent's children of every namespace, else the jobs
    /// of the default namespace of the names, the state, the queue or the created range; <see cref="_byNamespace"/> and
    /// none for no filter, as nearly every job it walks is listed. The cursor is where the walk starts, not a filter: a walk from it reads no more.
    /// </summary>
    private async Task<(string Index, long Jobs)> DrivenByAsync(JobFilterCombination c)
    {
        if (c.Parent is { } parent)
        {
            return ("bellhop_jobs_by_parent", await CountAsync($"SELECT count(*) FROM \"bellhop_jobs\" WHERE parent_id = '{parent.Value}'"));
        }

        if (c.Names is { } names)
        {
            return ("bellhop_jobs_by_name", await CountJobsAsync($"name IN ({string.Join(", ", names.Select(n => $"'{n}'"))})"));
        }

        if (c.State is { } state)
        {
            return ("bellhop_jobs_by_state", await CountJobsAsync($"state = {(int)state}"));
        }

        if (c.Queue is { } queue)
        {
            return ("bellhop_jobs_by_queue", await CountJobsAsync($"queue = '{queue}'"));
        }

        if (c.From is not null || c.Before is not null)
        {
            return ("bellhop_jobs_by_created", await CountJobsAsync(FormattableString.Invariant(
                $"created_at >= {c.From?.UtcTicks ?? 0} AND created_at < {c.Before?.UtcTicks ?? long.MaxValue}")));
        }

        return (_byNamespace, 0);
    }

    private Task<long> CountJobsAsync(string condition) =>
        CountAsync($"SELECT count(*) FROM \"bellhop_jobs\" WHERE namespace = 'default' AND {condition}");

    private Task<long> CountAsync(string sql) => inventory.CountAsync(sql);

    private Task<MeasuredStatement> MeasureAsync(InventoryStatement statement) =>
        new InventoryCase("one read", _ => Task.FromResult(statement)).MeasureAsync(inventory.Db, inventory.Anchor);

    /// <summary>A client node with the dashboard open at /jobs on the seeded file, its clock at the seed's anchor.</summary>
    private async Task<WebApplication> StartDashboardAsync()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(inventory.Anchor));
        builder.Services.AddBellhop(b => b.UseSqlite(inventory.Db.ConnectionString).AddClient());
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
        public override string ToString() =>
            $"state {State}, names {Text(Names)}, queue {Queue}, parent {Parent?.Value}, from {From:O}, before {Before:O}, after {After}";
    }
}
