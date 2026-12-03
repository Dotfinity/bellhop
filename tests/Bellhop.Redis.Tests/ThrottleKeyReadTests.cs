using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests;

/// <summary>
/// The Redis store's read of the throttle keys pages each namespace's <c>state:processing</c> by score, so a job that
/// ends while the read is between two steps does not make it pass over a job still processing.
/// </summary>
public sealed class ThrottleKeyReadTests(RedisServer server) : RedisTest(server)
{
    private const string Node = "node-1";

    // One more than a step of the read, so the last job is the only one the second step reads.
    private const int Jobs = 1_001;

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(30);

    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "TECH-105")]
    public async Task AJobThatEndsBetweenTheStepsOfTheRead_MakesItPassOverNoProcessingJob()
    {
        var armed = 0;
        RedisJobStore? store = null;
        Dictionary<string, ClaimedJob> claimed = [];

        // Once the first step was read, the first job ends before the store reads the jobs it found.
        var hooked = HookedMultiplexer.Wrap(await Scope.ConnectAsync(), beforeHashFieldsGet: async key =>
        {
            if (key.ToString().Contains(":job:", StringComparison.Ordinal) && Interlocked.Exchange(ref armed, 0) == 1)
            {
                var first = claimed[Key(0)];
                (await store!.MarkJobSucceededAsync(first.Job.Id, first.LeaseToken, Node, null, Ct)).Should().NotBeNull();
            }
        });
        store = Scope.CreateStore(hooked);
        await store.CreateJobsAsync([.. Enumerable.Range(0, Jobs).Select(i => new NewJob("PlainJob", "{}", "default", concurrencyKey: Key(i)))], "client", Ct);
        for (var i = 0; i < Jobs; i++)
        {
            var job = (await store.ClaimJobAsync(new JobClaim(Node, ["default"], ["PlainJob"], Lease), Ct))!;
            claimed[job.Job.ConcurrencyKey!] = job;
        }

        Volatile.Write(ref armed, 1);
        var keys = await store.GetThrottleKeysAsync(Key(Jobs - 2), 10, Ct);

        Volatile.Read(ref armed).Should().Be(0, "the first job ended while the read was under way");
        keys.Select(k => (k.Key, k.Running, k.Holders.Count)).Should().Equal(
            [(Key(Jobs - 1), 1L, 1)], "the last job, which the read's second step finds, still holds its key");
    }

    private static string Key(int i) => string.Create(CultureInfo.InvariantCulture, $"k{i:D4}");
}
