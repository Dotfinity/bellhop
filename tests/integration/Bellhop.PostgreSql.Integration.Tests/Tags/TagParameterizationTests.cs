using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Tags;

/// <summary>
/// Tags and correlation ids are application data, often taken from a request, so every statement that writes or filters
/// by one passes it as a parameter. Valid values holding quotes, backslashes, placeholders, comments, statement text and
/// array-literal syntax round-trip exactly through every way a job is created, a handler's add, the jobs list and the
/// dead-letter query, and no statement runs any of it.
/// </summary>
public sealed class TagParameterizationTests(PostgresServer server)
{
    private const string _client = "client";

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A tag and a correlation id, each valid by its rule: no control character, no padding, at most one ':' in a tag.</summary>
    public static TheoryData<string, string> HostileValues => new()
    {
        { "O'Brien", "it''s" },
        { "'; DROP TABLE bellhop.jobs; --", "'); DELETE FROM bellhop.job_index; --" },
        { "back\\slash", "\\'\\\\" },
        { "$1", "$1::text" },
        { "k:$2", "@tag" },
        { "@tag", ":name" },
        { "k:@value", "a:b:c" },
        { "--", "/* open" },
        { "{\"a\",\"b\"}", "{}" },
        { "NULL", "NULL" },
        { "a,b", "\"quoted\"" },
        { "%_*", "%" },
        { "ünï:日本🙂", "ünï 日本 🙂" },
    };

    [Theory]
    [MemberData(nameof(HostileValues))]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "TECH-32")]
    public async Task AHostileTagAndCorrelationId_RoundTripExactly_ThroughEveryCreateTheHandlersAddTheListAndTheDeadLetters(string tag, string correlationId)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        var single = (await store.CreateJobAsync(Job([tag, "plain"], correlationId, maxAttempts: 1), _client, Ct)).JobId;
        var bulk = (await store.CreateJobsAsync([Job([tag], correlationId), Job(["other", tag + "x"], correlationId)], _client, Ct)).Select(c => c.JobId).ToList();
        var continuation = (await store.CreateContinuationAsync(
            Job([tag], "another-request", parentId: single), ContinuationCondition.OnCompletion, _client, Ct))!.JobId;
        var handled = (await store.CreateJobAsync(Job(["plain"], "handled-flow"), _client, Ct)).JobId;
        var handledClaim = (await store.ClaimJobByIdAsync(handled, "runner", TimeSpan.FromHours(1), Ct)).Claimed!;
        (await store.AddJobTagAsync(handled, handledClaim.LeaseToken, tag, Ct)).Should().BeTrue();
        (await store.AddJobTagAsync(handled, handledClaim.LeaseToken, tag, Ct)).Should().BeTrue("the job carries the tag already");
        var singleClaim = (await store.ClaimJobByIdAsync(single, "runner", TimeSpan.FromHours(1), Ct)).Claimed!;
        (await store.EndRunAsync(single, singleClaim.LeaseToken, "runner", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct))
            .Should().NotBeNull();

        await ShouldCarryAsync(store, single, [tag, "plain"], correlationId);
        await ShouldCarryAsync(store, bulk[0], [tag], correlationId);
        await ShouldCarryAsync(store, bulk[1], ["other", tag + "x"], correlationId);
        await ShouldCarryAsync(store, continuation, [tag], correlationId);
        await ShouldCarryAsync(store, handled, ["plain", tag], "handled-flow");
        (await store.IndexedAsync(IJobIndex.TagIndex, tag, pageSize: 2)).Should().BeEquivalentTo([single, bulk[0], continuation, handled]);
        (await store.CountAsync(IJobIndex.TagIndex, tag, Ct)).Should().Be(4);
        (await store.IndexedAsync(IJobIndex.CorrelationIdIndex, correlationId)).Should().BeEquivalentTo([single, bulk[0], bulk[1], continuation]);
        (await ListedAsync(store, new JobQuery(tag: tag))).Should().BeEquivalentTo([single, bulk[0], continuation, handled]);
        (await ListedAsync(store, new JobQuery(correlationId: correlationId))).Should().BeEquivalentTo([single, bulk[0], bulk[1], continuation]);
        (await ListedAsync(store, new JobQuery(tag: tag, correlationId: correlationId))).Should().BeEquivalentTo([single, bulk[0], continuation]);
        (await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(tag: tag), new JobIndexPage(10), Ct)).Should().Equal(single);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(5, "no value ran as a statement");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_index")).Should().Be(13, "every tag and correlation id of the five jobs is filed, and nothing more");
    }

    private static NewJob Job(IReadOnlyList<string> tags, string correlationId, int maxAttempts = 5, JobId? parentId = null) =>
        new("PlainJob", "{}", "default", parentId: parentId, maxAttempts: maxAttempts, tags: tags, correlationId: correlationId);

    private static async Task ShouldCarryAsync(IJobStore store, JobId id, IReadOnlyList<string> tags, string correlationId)
    {
        var job = (await store.GetJobAsync(id, Ct))!;
        job.Tags.Should().Equal(tags, $"job {id} carries its tags exactly");
        job.CorrelationId.Should().Be(correlationId, $"job {id} carries its correlation id exactly");
    }

    /// <summary>Every job the jobs list shows for the query, read in pages of 2.</summary>
    private static async Task<List<JobId>> ListedAsync(IJobStore store, JobQuery query)
    {
        var ids = new List<JobId>();
        JobId? after = null;
        while (true)
        {
            var page = await store.QueryJobsAsync(query, new JobIndexPage(2, after), Ct);
            ids.AddRange(page.Select(j => j.Id));
            if (page.Count < 2)
            {
                return ids;
            }

            after = page[^1].Id;
        }
    }
}
