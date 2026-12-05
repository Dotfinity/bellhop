using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;

namespace Bellhop.Redis.Tests.Performance;

/// <summary>
/// The round trips a bulk enqueue through the client makes to Redis, as MONITOR recorded them: one TIME, the read of the
/// namespace's sequence the script checks, and one script call that creates every job, whatever the batch's size.
/// </summary>
public sealed class BulkRoundTripTests(RedisServer server) : RedisTest(server)
{
    [Theory]
    [Trait("Req", "NFR-17")]
    [Trait("Req", "TECH-57")]
    [InlineData(1)]
    [InlineData(1_000)]
    public async Task ABulkEnqueue_IsOneTimeAndOneScriptCall_WhateverItsSize(int count)
    {
        await using var node = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());
        await node.StartAsync();

        // A store's first write records its namespace once; only a later call is the one measured.
        await node.Client.EnqueueManyAsync([new PlainJob("warm-up", 0)], ct: Ct);
        IReadOnlyList<EnqueueResult> results = [];
        var lines = await CallRecording.RecordAsync(
            Scope,
            async () => results = await node.Client.EnqueueManyAsync(Enumerable.Range(0, count).Select(i => new PlainJob(i.ToString(CultureInfo.InvariantCulture), i)), ct: Ct));

        results.Should().HaveCount(count);
        var sent = CallRecording.Sent(lines);
        sent.Select(l => l.Command).Should().Equal(["TIME", "GET", "EVALSHA"], "a call of {0} jobs is one TIME, the sequence's read and one script", count);
        CallRecording.ScriptCalls(sent).Should().Equal("create-jobs");
        (await Server.AdminDatabase.SortedSetLengthAsync(new RedisKeys(Scope.Prefix, "default").State(JobState.Enqueued))).Should().Be(count + 1);
    }
}
