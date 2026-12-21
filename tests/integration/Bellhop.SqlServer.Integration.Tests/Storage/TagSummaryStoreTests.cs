using Bellhop.Jobs;
using Bellhop.SqlServer.Storage;
using Bellhop.Storage;

namespace Bellhop.SqlServer.Tests.Storage;

/// <summary>
/// Tag summaries on SQL Server, whose <c>=</c> and <c>&gt;</c> on text ignore trailing spaces: tags that differ only by
/// them are tags of their own, each listed once with its own counts however the pages fall.
/// </summary>
public sealed class TagSummaryStoreTests(SqlServerServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "TECH-40")]
    public async Task TagsDifferingOnlyByTrailingSpaces_AreEachListedOnce_WithTheirOwnCounts_OnePageAtATimeOrAll()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var enqueued = await EnqueuedAsync(store);
        var succeeded = await FinishedAsync(store, JobState.Succeeded);
        var deadLettered = await FinishedAsync(store, JobState.DeadLettered);
        var otherSucceeded = await FinishedAsync(store, JobState.Succeeded);
        var otherEnqueued = await EnqueuedAsync(store);
        var otherDeadLettered = await FinishedAsync(store, JobState.DeadLettered);
        var tagged = new (string Tag, JobId[] Jobs)[]
        {
            ("vip", [enqueued, succeeded, deadLettered]),
            ("vip ", [otherSucceeded, otherEnqueued]),
            ("vip  ", [otherDeadLettered]),
            ("vip!", [enqueued]),
        };
        foreach (var (tag, jobs) in tagged)
        {
            foreach (var id in jobs)
            {
                (await store.AddAsync(id, IJobIndex.TagIndex, tag, Ct)).Should().BeTrue();
            }
        }

        // The key orders a value as if padded with spaces, then by its length: the three "vip"s, shorter first, before
        // "vip!", whose "!" follows the space.
        (string Tag, long Jobs, long Succeeded, long DeadLettered)[] expected =
            [("vip", 3, 1, 1), ("vip ", 2, 1, 0), ("vip  ", 1, 0, 1), ("vip!", 1, 0, 0)];
        foreach (var (tag, jobs, _, _) in expected)
        {
            (await store.CountAsync(IJobIndex.TagIndex, tag, Ct)).Should().Be(jobs, "the index counts \"{0}\" apart from the others", tag);
        }

        foreach (var size in new[] { 1, 2, 3, TagSummaryPage.MaxSize })
        {
            var read = new List<TagSummary>();
            string? after = null;
            do
            {
                var page = await store.GetTagSummariesAsync(new TagSummaryPage(size, after), Ct);
                page.Tags.Count.Should().BeLessThanOrEqualTo(size);
                read.AddRange(page.Tags);
                after = page.Next;
                read.Count.Should().BeLessThanOrEqualTo(expected.Length, "pages of {0} end", size);
            }
            while (after is not null);

            read.Select(t => (t.Tag, t.Jobs, t.Succeeded, t.DeadLettered)).Should().Equal(
                expected, "pages of {0} list each tag once, with the counts of its own entries", size);
        }
    }

    private static async Task<JobId> EnqueuedAsync(SqlServerJobStore store, int maxAttempts = 5) =>
        (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: maxAttempts), "client", Ct)).JobId;

    private static async Task<JobId> FinishedAsync(SqlServerJobStore store, JobState state)
    {
        var id = await EnqueuedAsync(store, maxAttempts: 1);
        var token = (await store.ClaimJobByIdAsync(id, "runner", TimeSpan.FromMinutes(5), Ct)).Claimed!.LeaseToken;
        var ended = state == JobState.Succeeded
            ? await store.MarkJobSucceededAsync(id, token, "runner", null, null, Ct)
            : await store.MarkJobFailedAsync(
                id, token, "runner", new JobFailure("System.Exception", "it failed", "at Somewhere()"), null, JobTransitionReason.AttemptsExhausted, null, Ct);
        ended.Should().NotBeNull();
        return id;
    }
}
