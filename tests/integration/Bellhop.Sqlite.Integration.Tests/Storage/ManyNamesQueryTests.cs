using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Sqlite.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// The SQLite store walks each name of a jobs list query on its own, one arm of a compound SELECT each, and SQLite takes
/// at most <see cref="SqliteStoreSql.MaxNameWalks"/> arms: a query with more names lists the same jobs, the names then
/// filtering whichever other criterion drives the walk.
/// </summary>
public sealed class ManyNamesQueryTests
{
    private static readonly DateTimeOffset _start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<int> NameCounts => new() { SqliteStoreSql.MaxNameWalks, SqliteStoreSql.MaxNameWalks + 1, 2000 };

    [Theory]
    [MemberData(nameof(NameCounts))]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-105")]
    public async Task AQueryWithManyNames_ListsTheJobsOfThoseNames_NewestFirst_ByEveryCriterionThatCanDriveTheWalk(int nameCount)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore(clock: new FakeTimeProvider(_start));
        await store.MigrateAsync(Ct);
        var created = new List<(JobId Id, string Name, string Queue)>();
        for (var i = 0; i < 30; i++)
        {
            var name = (i % 3) switch { 0 => "wanted-a", 1 => "wanted-b", _ => "other" };
            var queue = i % 2 == 0 ? "even" : "odd";
            created.Add(((await store.CreateJobAsync(new NewJob(name, "{}", queue), "client", Ct)).JobId, name, queue));
        }

        // The two wanted names among names no job has, as many as the theory asks for in all.
        string[] names =
        [
            "wanted-a",
            .. Enumerable.Range(0, nameCount - 2).Select(static i => string.Create(CultureInfo.InvariantCulture, $"absent-{i:D4}")),
            "wanted-b",
        ];
        var wanted = created
            .Where(static j => j.Name.StartsWith("wanted-", StringComparison.Ordinal))
            .OrderByDescending(static j => j.Id.ToString(), StringComparer.Ordinal)
            .ToList();
        var hour = TimeSpan.FromHours(1);

        foreach (var (label, query, expected) in new[]
        {
            ("names alone", new JobQuery(names: names), wanted),
            ("names and a queue", new JobQuery(names: names, queue: "even"), wanted.Where(static j => j.Queue == "even").ToList()),
            ("names and a state", new JobQuery(state: JobState.Enqueued, names: names), wanted),
            ("names and a creation range", new JobQuery(names: names, createdFrom: _start - hour, createdBefore: _start + hour), wanted),
        })
        {
            var listed = new List<JobId>();
            JobId? after = null;
            while (true)
            {
                var page = await store.QueryJobsAsync(query, new JobIndexPage(4, after), Ct);
                listed.AddRange(page.Select(static j => j.Id));
                if (page.Count < 4)
                {
                    break;
                }

                after = page[^1].Id;
            }

            listed.Should().Equal(
                expected.Select(static j => j.Id), "{0} with {1} names lists the wanted jobs, newest first, a page at a time", label, nameCount);
        }
    }
}
