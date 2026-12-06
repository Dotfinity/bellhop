using System.Globalization;
using System.Text;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Performance;

/// <summary>
/// The commands every retention cleanup and every read behind the dashboard send to
/// a Redis store of a million jobs and everything else a busy month leaves (<see cref="RedisInventory"/>), as MONITOR
/// records them and the server's command statistics count them: no KEYS and no SCAN of any kind, no whole read of a
/// collection that grows with the jobs or their history (the settings-sized ones <see cref="InventoryCommands"/> names
/// are allowed), every range read bounded, about one page's work, and no more than half as much again when the store
/// holds twice as many jobs. The jobs list is checked for every combination of its filters, and every list of the JSON
/// API is read through the dashboard on the same store. Seeding loads the machine, so the class runs with the
/// measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class InventoryCommandTests(RedisInventory inventory) : IClassFixture<RedisInventory>
{
    // A few commands more are the edges of a read, or a duty that fell due during it; a read that grows with the store
    // sends hundreds more.
    private const double _slack = 50;
    private const int _pageSize = 51;

    // A filter's index of more jobs than this is a common one, which a created time before, checked on each job's hash,
    // walks through for a page: the gap InventoryCases.NoCreatedIndex names.
    private const long _commonIndex = 10_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static IEnumerable<TheoryDataRow<string>> DashboardCases => Rows(InventoryCases.Dashboard());

    public static IEnumerable<TheoryDataRow<string>> CleanupCases => Rows(InventoryCases.Cleanup());

    [Theory]
    [MemberData(nameof(CleanupCases))]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "TECH-70")]
    public Task ACleanup_SendsNoScan_ReadsTheTimeScoredSetsAPageAtATime_AndSendsNoMoreWhenTheStoreHoldsTwiceAsManyJobs(string name) =>
        CheckAsync(InventoryCases.Cleanup().Single(c => c.Name == name), cleanup: true);

    [Theory]
    [MemberData(nameof(DashboardCases))]
    [Trait("Req", "NFR-16")]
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
    [Trait("Req", "TECH-66")]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "TECH-70")]
    public Task ADashboardRead_SendsNoScan_ReadsOnePageOfItsIndexes_AndSendsNoMoreWhenTheStoreHoldsTwiceAsManyJobs(string name) =>
        CheckAsync(InventoryCases.Dashboard().Single(c => c.Name == name), cleanup: false);

    /// <summary>
    /// A page of the jobs list for every combination of its filters, through the store as the list reads it: it is read
    /// from the index set of the filter with the fewest jobs, a page of entries at a time with ZRANGE ... BYSCORE ...
    /// LIMIT, and reads about that filter's jobs at most, never every job; a parent's children are one such index. The
    /// combinations with a created time before and no indexed filter of fewer than <see cref="_commonIndex"/> jobs are
    /// left out, as <see cref="InventoryCases.NoCreatedIndex"/> says.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-66")]
    [Trait("Req", "TECH-70")]
    public async Task APageOfTheJobsList_ForEveryCombinationOfItsFilters_ReadsTheIndexOfItsFewestJobs_APageAtATime()
    {
        SkipUnlessAvailable();
        var failures = new List<string>();
        var report = new StringBuilder();
        var (measured, skipped) = (0, 0);
        foreach (var combination in Combinations())
        {
            var fewest = await FewestAsync(combination);
            if (combination.ChecksEachJob && fewest > _commonIndex)
            {
                skipped++;
                continue;
            }

            measured++;
            var commands = await inventory.MeasureAsync(async () =>
                (await inventory.Store.QueryJobsAsync(combination.Query, new JobIndexPage(_pageSize, combination.After), Ct)).Count.Should().BeLessThanOrEqualTo(_pageSize));
            var bound = Bound(fewest);
            report.AppendLine(CultureInfo.InvariantCulture, $"{combination}: {commands.Entries} entries, {commands.Commands} commands, fewest {fewest}");
            var problems = Problems(commands, cleanup: false);
            var ranges = commands.Lines.Where(l => !l.IsLua && l.Command == "ZRANGE").ToList();
            if (problems.Count > 0 || commands.Entries > bound || ranges.Any(l => !l.Arguments.Contains("BYSCORE") || InventoryCommands.RangeCount(l) is not <= _pageSize))
            {
                failures.Add($"{combination} read {commands.Entries} entries, more than {bound}, or a range not BYSCORE ... LIMIT {_pageSize}, or [{string.Join(", ", problems)}]:{Environment.NewLine}{commands.Describe()}");
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{measured} combinations measured, {skipped} with a time before and no indexed filter of fewer than {_commonIndex} jobs left out{Environment.NewLine}{report}");
        string.Join(Environment.NewLine, failures).Should().BeEmpty("each page is read from the index of its fewest jobs, a page of entries at a time");
    }

    /// <summary>
    /// A page of the dead letters a requeue reads, for every combination of its filters: read from the smallest of the
    /// DeadLettered index and the sets of its names, queue and tag, a page of entries at a time, never every job. The
    /// combinations with a created time before and no filter of fewer than <see cref="_commonIndex"/> jobs are left out, as
    /// <see cref="InventoryCases.NoCreatedIndex"/> says.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "TECH-66")]
    [Trait("Req", "TECH-70")]
    public async Task APageOfDeadLetters_ForEveryCombinationOfItsFilters_ReadsTheIndexOfItsFewestJobs_APageAtATime()
    {
        SkipUnlessAvailable();
        var failures = new List<string>();
        var report = new StringBuilder();
        var deadLettered = await inventory.Server.AdminDatabase.SortedSetLengthAsync(inventory.Store.Keys.State(JobState.DeadLettered));
        foreach (var tag in new[] { null, InventoryValues.RareTag(7) })
        {
            foreach (var names in new string[]?[] { null, ["task-7"], ["task-7", "task-8"] })
            {
                foreach (var queue in new[] { null, InventoryValues.SmallQueue(7) })
                {
                    foreach (var from in new DateTimeOffset?[] { null, inventory.Anchor.AddDays(-2) })
                    {
                        foreach (var before in new DateTimeOffset?[] { null, inventory.Anchor.AddDays(-1) })
                        {
                            foreach (var after in new[] { null, inventory.Middle })
                            {
                                var fewest = Math.Min(deadLettered, await FewestAsync(new JobQuery(null, names, queue, tag)));
                                if (before is not null && fewest > _commonIndex)
                                {
                                    continue;
                                }

                                var label = FormattableString.Invariant($"tag {tag}, names {Text(names)}, queue {queue}, from {from:O}, before {before:O}, after {after?.Value}");
                                var commands = await inventory.MeasureAsync(async () =>
                                    (await inventory.Store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(names, queue, tag, from, before), new JobIndexPage(_pageSize, after), Ct)).Count.Should().BeLessThanOrEqualTo(_pageSize));
                                report.AppendLine(CultureInfo.InvariantCulture, $"{label}: {commands.Entries} entries, {commands.Commands} commands, fewest {fewest}");
                                var problems = Problems(commands, cleanup: false);
                                if (problems.Count > 0 || commands.Entries > Bound(fewest))
                                {
                                    failures.Add($"{label} read {commands.Entries} entries, more than {Bound(fewest)}, or [{string.Join(", ", problems)}]:{Environment.NewLine}{commands.Describe()}");
                                }
                            }
                        }
                    }
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        string.Join(Environment.NewLine, failures).Should().BeEmpty("each page of dead letters is read from the index of its fewest jobs");
    }

    /// <summary>
    /// Every list of the dashboard's JSON API, on the store of a million jobs, answers one page of at most its documented
    /// size (docs/dashboard.md, "The dashboard's lists"), full here as the store holds more, and names the next page where
    /// more follow; the next page is another page of at most that size. Reading them all sends no KEYS or SCAN.
    /// </summary>
    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "TECH-92")]
    [Trait("Req", "TECH-66")]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "REQ-308")]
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
    [Trait("Req", "TECH-70")]
    public async Task EveryListOfTheJsonApi_AnswersOnePageOfAtMostItsSize_AndNamesTheNextWhereMoreFollow()
    {
        SkipUnlessAvailable();
        var lists = new (string Path, string Items, int Size, bool Paged)[]
        {
            ("/api/jobs", "jobs", 50, true),
            ("/api/jobs?limit=100", "jobs", 100, true),
            ("/api/jobs?state=deadLettered", "jobs", 50, true),
            ("/api/jobs?name=send-email&queue=default&state=succeeded", "jobs", 50, true),
            ("/api/jobs?tag=team:1", "jobs", 50, true),
            ("/api/queues", "queues", 100, true),
            ("/api/nodes", "nodes", 25, true),
            ("/api/recurring", "jobs", 100, true),
            ("/api/keys", "keys", 100, true),
            ("/api/tags", "tags", 100, true),
            ("/api/throttles", "keys", 100, true),
            ("/api/launches", "launches", 100, false),
            ("/api/notifications", "deliveries", 50, false),
            ("/api/notifications", "failed", 50, false),
            ($"/api/recurring/history?name={RedisInventory.BusyRecurringJob}", "occurrences", 50, false),
            ("/api/overview", "nodes", 25, false),
        };

        var commands = await inventory.MeasureAsync(async () =>
        {
            foreach (var (path, items, size, paged) in lists)
            {
                var first = await inventory.GetAsync(path);
                first.GetProperty(items).GetArrayLength().Should().Be(size, "{0} answers one full page, as the store holds more", path);
                if (!paged)
                {
                    continue;
                }

                var next = first.GetProperty("next").GetString();
                next.Should().NotBeNull("{0} names the next page, as more follow", path);
                var second = await inventory.GetAsync(path + (path.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "after=" + Uri.EscapeDataString(next!));
                second.GetProperty(items).GetArrayLength().Should().BeInRange(1, size, "the next page of {0} is one page too", path);
            }

            (await inventory.GetAsync("/api/overview")).GetProperty("moreNodes").GetBoolean().Should().BeTrue("more than 25 nodes have a recent heartbeat");
        });

        Problems(commands, cleanup: false).Should().BeEmpty("no list scans or reads a collection that grows with the jobs whole:{0}{1}", Environment.NewLine, commands.Describe());
    }

    private async Task CheckAsync(InventoryCase inventoryCase, bool cleanup)
    {
        SkipUnlessAvailable();
        if (inventory.FailedAtHalf.TryGetValue(inventoryCase.Name, out var failed))
        {
            throw new InvalidOperationException($"{inventoryCase.Name} failed with half the jobs stored.", failed);
        }

        var half = inventory.AtHalf[inventoryCase.Name];
        var full = await inventory.MeasureAsync(() => inventoryCase.Run(inventory));

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {inventoryCase.Name} | {Shape(full)} | {half.Commands} / {full.Commands} | {half.Entries} / {full.Entries} | {string.Join(", ", full.AllowedWholeReads(RedisInventory.Prefix))} |"));
        TestContext.Current.TestOutputHelper?.WriteLine($"At half the jobs:{Environment.NewLine}{half.Describe()}At every job:{Environment.NewLine}{full.Describe()}");
        foreach (var (size, measured) in new[] { ("half the jobs", half), ("every job", full) })
        {
            Problems(measured, cleanup).Should().BeEmpty("with {0} stored, the read sends no scan and reads only bounded ranges and settings-sized collections whole:{1}{2}", size, Environment.NewLine, measured.Describe());
            measured.Entries.Should().BeLessThanOrEqualTo(inventoryCase.MaxEntries, "with {0} stored, the read asks for about what it uses:{1}{2}", size, Environment.NewLine, measured.Describe());
        }

        if (inventoryCase.Name.StartsWith("jobs", StringComparison.Ordinal))
        {
            full.Lines.Where(l => !l.IsLua && l.Command == "ZRANGE").Should().NotBeEmpty("the jobs list reads an index set")
                .And.OnlyContain(l => l.Arguments.Contains("BYSCORE") && InventoryCommands.RangeCount(l) <= 101, "each read of an index is ZRANGE ... BYSCORE ... LIMIT of a page and one more");
        }

        if (cleanup && inventoryCase.Name != "expired jobs, none expired")
        {
            full.Lines.Should().Contain(l => !l.IsLua && (l.Command == "ZRANGEBYSCORE" || l.Arguments.Contains("BYSCORE")) && InventoryCommands.RangeCount(l) > 0, "the cleanup finds what expired by score, a page at a time")
                .And.Contain(l => l.IsLua && l.Command == "ZREM", "its script trims the sets with ZREM");
        }

        if (inventoryCase.Grows is null)
        {
            ((double)full.Commands).Should().BeLessThanOrEqualTo(
                (half.Commands * 1.5) + _slack, "the read sends about as many commands with twice the jobs: {0}, then {1}{2}{3}", half.Commands, full.Commands, Environment.NewLine, full.Describe());
            ((double)full.Entries).Should().BeLessThanOrEqualTo(
                (half.Entries * 1.5) + _slack, "the read asks for about as many entries with twice the jobs: {0}, then {1}{2}{3}", half.Entries, full.Entries, Environment.NewLine, full.Describe());
        }
        else
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"Its reads follow its data: {inventoryCase.Grows}.");
        }
    }

    /// <summary>The scans the server counted or MONITOR recorded, and the unbounded reads of collections the allow-list does not name.</summary>
    private static List<string> Problems(InventoryCommands commands, bool cleanup)
    {
        var problems = new List<string>();
        problems.AddRange(commands.ScansCounted.Select(s => "counted " + s));
        problems.AddRange(commands.ScansRecorded.Select(l => "recorded " + l.Text));
        problems.AddRange(commands.UnboundedReads(RedisInventory.Prefix).Select(l => "unbounded " + l.Text));
        if (cleanup)
        {
            // The janitor reads the time-scored sets of finished jobs, batches, misses and samples by score, at most 500 a read.
            problems.AddRange(commands.Lines
                .Where(l => !l.IsLua && (l.Command == "ZRANGEBYSCORE" || (l.Command == "ZRANGE" && l.Arguments.Contains("BYSCORE"))) && InventoryCommands.RangeCount(l) is not <= 500)
                .Select(l => "more than 500 " + l.Text));
        }

        return problems;
    }

    private static string Shape(InventoryCommands commands) =>
        string.Join(", ", commands.Lines.Where(l => !l.IsLua).GroupBy(l => l.Command, StringComparer.Ordinal).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} x{g.Count()}"));

    private static IEnumerable<TheoryDataRow<string>> Rows(IEnumerable<InventoryCase> cases) =>
        cases.Select(c => new TheoryDataRow<string>(c.Name) { Skip = c.Skip });

    /// <summary>
    /// Four times the page or four times the fewest jobs a filter matches, and a thousand more: about one filter's jobs, its
    /// index read and each job's hash, far below every job; for no filter, a walk from the newest job, two pages.
    /// </summary>
    private static long Bound(long fewest) => fewest == long.MaxValue ? (4 * _pageSize) + 100 : (4 * Math.Max(_pageSize, fewest)) + 1000;

    /// <summary>The entries of the index set the store pages through for the query's indexed filters; long.MaxValue for none.</summary>
    private async Task<long> FewestAsync(JobQuery query)
    {
        var admin = inventory.Server.AdminDatabase;
        var keys = inventory.Store.Keys;
        var counts = new List<long>();
        if (query.State is { } state)
        {
            counts.Add(await admin.SortedSetLengthAsync(keys.State(state)));
        }

        if (query.Names is { } names)
        {
            long sum = 0;
            foreach (var name in names)
            {
                sum += await admin.SortedSetLengthAsync(keys.Namespace(RedisKeys.NameJobsEntry(name)));
            }

            counts.Add(sum);
        }

        if (query.Queue is { } queue)
        {
            counts.Add(await admin.SortedSetLengthAsync(keys.Namespace(RedisKeys.QueueJobsEntry(queue))));
        }

        if (query.Tag is { } tag)
        {
            counts.Add(await admin.SortedSetLengthAsync(keys.Index(IJobIndex.TagIndex, tag)));
        }

        if (query.CorrelationId is { } correlationId)
        {
            counts.Add(await admin.SortedSetLengthAsync(keys.Index(IJobIndex.CorrelationIdIndex, correlationId)));
        }

        if (query.ParentId is { } parentId)
        {
            counts.Add(await admin.SortedSetLengthAsync(keys.Children(parentId.Value)));
        }

        return counts.Count == 0 ? long.MaxValue : counts.Min();
    }

    private Task<long> FewestAsync(JobCombination combination) => FewestAsync(combination.Query);

    /// <summary>
    /// Every combination of the jobs list's filters, each with a value that holds few jobs where one exists: the
    /// DeadLettered state, a rare name or two, a small queue, a rare tag, a common correlation id, the parent of a
    /// thousand, a day's range a day back, and a cursor in the middle of the ids.
    /// </summary>
    private IEnumerable<JobCombination> Combinations()
    {
        foreach (var state in new JobState?[] { null, JobState.DeadLettered })
        {
            foreach (var names in new string[]?[] { null, ["task-7"], ["task-7", "task-8"] })
            {
                foreach (var queue in new[] { null, InventoryValues.SmallQueue(7) })
                {
                    foreach (var tag in new[] { null, InventoryValues.RareTag(7) })
                    {
                        foreach (var correlationId in new[] { null, "flow-1" })
                        {
                            foreach (var parent in new[] { null, inventory.FanOutParent })
                            {
                                foreach (var from in new DateTimeOffset?[] { null, inventory.Anchor.AddDays(-2) })
                                {
                                    foreach (var before in new DateTimeOffset?[] { null, inventory.Anchor.AddDays(-1) })
                                    {
                                        foreach (var after in new[] { null, inventory.Middle })
                                        {
                                            yield return new JobCombination(new JobQuery(state, names, queue, tag, correlationId, parent, from, before), after);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private void SkipUnlessAvailable()
    {
        if (inventory.Unavailable is { } why)
        {
            Assert.Skip(why);
        }
    }

    private static string Text(string[]? names) => names is null ? "" : string.Join("+", names);

    /// <summary>A query of the jobs list and the cursor of its page.</summary>
    private sealed record JobCombination(JobQuery Query, JobId? After)
    {
        /// <summary>
        /// Whether the page has a filter the store checks on each job's hash, which may pass over every newer job of the
        /// index it reads: a created time before.
        /// </summary>
        public bool ChecksEachJob => Query.CreatedBefore is not null;

        public override string ToString() => FormattableString.Invariant(
            $"state {Query.State}, names {Text(Query.Names?.ToArray())}, queue {Query.Queue}, tag {Query.Tag}, correlation {Query.CorrelationId}, parent {Query.ParentId?.Value}, from {Query.CreatedFrom:O}, before {Query.CreatedBefore:O}, after {After?.Value}");
    }
}
