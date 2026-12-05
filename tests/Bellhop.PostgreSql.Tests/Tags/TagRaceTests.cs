using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Tags;

/// <summary>
/// Two adds of a tag to one job at once, from stores of their own as two attempts' writes would come. A session of the
/// test's own holds the job's row while both wait on it, so they overlap on every run: each must decide on the row as the
/// other left it, never on what it read before the other committed.
/// </summary>
public sealed class TagRaceTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public async Task TwoAddsOfDifferentNewTags_ToAJobCarryingOneLessThanTheMost_AddExactlyOne_AndTheJobEndsWithTheMostTagsAndEntries()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var given = Enumerable.Range(1, NewJob.MaxTagCount - 1).Select(i => $"t:{i}").ToList();
        var (id, token) = await ClaimedJobAsync(store, given);

        var outcomes = await RaceOnTheRowAsync(db, id, token, "new:1", "new:2");

        outcomes.Should().BeEquivalentTo(["added", "refused"], "the second add finds the job full once the first committed");
        var added = outcomes[0] == "added" ? "new:1" : "new:2";
        (await store.GetJobAsync(id, Ct))!.Tags.Should().Equal([.. given, added]);
        (await EntriesAsync(db, id)).Should().BeEquivalentTo([.. given, added], "only the tag stored is filed");
    }

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public async Task TwoAddsOfTheSameNewTag_BothSucceed_AndLeaveTheTagOnce_WithOneEntry()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var given = Enumerable.Range(1, NewJob.MaxTagCount - 1).Select(i => $"t:{i}").ToList();
        var (id, token) = await ClaimedJobAsync(store, given);

        var outcomes = await RaceOnTheRowAsync(db, id, token, "new:1", "new:1");

        outcomes.Should().Equal(["added", "added"], "the second add finds the tag carried already, which is no new tag");
        (await store.GetJobAsync(id, Ct))!.Tags.Should().Equal([.. given, "new:1"]);
        (await EntriesAsync(db, id)).Should().BeEquivalentTo([.. given, "new:1"]);
    }

    private static async Task<(JobId Id, string LeaseToken)> ClaimedJobAsync(PostgreSqlJobStore store, IReadOnlyList<string> tags)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", tags: tags), "client", Ct)).JobId;
        var claim = (await store.ClaimJobByIdAsync(id, "runner", TimeSpan.FromHours(1), Ct)).Claimed!;
        return (id, claim.LeaseToken);
    }

    /// <summary>
    /// Holds the job's row in a transaction of the test's own, starts both adds, each on a store of its own, waits until
    /// both wait on the row, then lets them go. Each outcome is "added" (the call answered true) or "refused" (it threw
    /// ArgumentException, the job carrying the most tags).
    /// </summary>
    private static async Task<string[]> RaceOnTheRowAsync(TestDatabase db, JobId id, string token, string firstTag, string secondTag)
    {
        await using var first = db.CreateStore();
        await using var second = db.CreateStore();
        await using var holder = await db.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand($"UPDATE bellhop.jobs SET tags = tags WHERE id = {PostgresJobs.Number(id)}", holder, transaction))
        {
            (await hold.ExecuteNonQueryAsync(Ct)).Should().Be(1);
        }

        var one = Task.Run(() => OutcomeAsync(first.AddJobTagAsync(id, token, firstTag, Ct)), Ct);
        var two = Task.Run(() => OutcomeAsync(second.AddJobTagAsync(id, token, secondTag, Ct)), Ct);
        await Polling.UntilAsync(
            async () => one.IsCompleted || two.IsCompleted || await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND pid <> pg_backend_pid()") == 2,
            "both adds wait on the job's row");
        one.IsCompleted.Should().BeFalse("the first add waits on the held row");
        two.IsCompleted.Should().BeFalse("the second add waits on the held row");

        await transaction.CommitAsync(Ct);
        return await Task.WhenAll(one, two).WaitAsync(Race.NoDeadlock, Ct);
    }

    private static async Task<string> OutcomeAsync(Task<bool> add)
    {
        try
        {
            (await add).Should().BeTrue("the attempt holds the job");
            return "added";
        }
        catch (ArgumentException)
        {
            return "refused";
        }
    }

    /// <summary>The values the job is filed under in the tag index.</summary>
    private static async Task<List<string>> EntriesAsync(TestDatabase db, JobId id)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT value FROM bellhop.job_index WHERE index_name = '{IJobIndex.TagIndex}' AND job_id = @job_id", connection);
        command.Parameters.AddWithValue("job_id", id.Value);
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
