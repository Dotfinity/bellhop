using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Redis.Storage;
using Bellhop.Redis.Tests.TestSupport;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Storage.Conformance.Checks;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// Each retention cleanup the node runs on Redis removes at most the count it asks for per call, the duty's
/// CleanupBatchSize of 500 or a lower count, and calls repeated until one removes nothing remove every expired record
/// and nothing else: expired jobs, batches (counted by their members), missed recurring instants and node samples. Each
/// call reads the time-scored set with ZRANGEBYSCORE ... LIMIT of at most 500 (the jobs' janitor reads a page of 500
/// whatever its count, as index entries of expired hashes it trims do not count) and sends no KEYS or SCAN.
/// </summary>
public sealed class CleanupBatchTests(RedisServer server) : RedisTest(server)
{
    private const int _expired = 1_234;
    private const int _kept = 10;
    private const string _node = "cleaner";
    private const string _recurring = "nightly";
    private static readonly TimeSpan _retention = TimeSpan.FromHours(1);
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    public static TheoryData<string, int> Cleanups => new()
    {
        { "jobs", RetentionCleanupDuty.BatchSize },
        { "jobs", 120 },
        { "batches", RetentionCleanupDuty.BatchSize },
        { "batches", 120 },
        { "missed instants", RetentionCleanupDuty.BatchSize },
        { "missed instants", 120 },
        { "node samples", RetentionCleanupDuty.BatchSize },
        { "node samples", 120 },
    };

    [Theory]
    [MemberData(nameof(Cleanups))]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-67")]
    [Trait("Req", "TECH-70")]
    public async Task MoreExpiredRecordsThanABatch_AreRemovedAtMostTheCountAskedPerCall_UntilACallRemovesNone(string cleanup, int batch)
    {
        var store = Scope.CreateStore(bellhop: new BellhopOptions { RetentionSucceeded = _retention });
        await SeedAsync(store, cleanup, _expired);
        Scope.PassTime(TimeSpan.FromDays(2));
        await SeedAsync(store, cleanup, _kept);
        var before = await store.GetUtcNowAsync(Ct) - TimeSpan.FromDays(1);

        var removed = new List<int>();
        var lines = await CallRecording.RecordAsync(Scope, async () =>
        {
            for (var call = 0; call < 50 && (removed.Count == 0 || removed[^1] > 0); call++)
            {
                removed.Add(cleanup switch
                {
                    "jobs" => (await store.RemoveExpiredJobsAsync(_retention, _retention, _retention, batch, _node, Ct)).Jobs.Count,
                    "batches" => (await store.RemoveExpiredBatchesAsync(_retention, _retention, _retention, batch, _node, Ct)).Sum(r => r.Members.Count),
                    "missed instants" => await store.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(1), batch, Ct),
                    _ => await store.RemoveNodeSamplesAsync(before, batch, Ct),
                });
            }
        });

        var full = Enumerable.Repeat(batch, _expired / batch);
        removed.Should().Equal(
            [.. full, _expired % batch, 0],
            "each call removes a full batch of {0} while more than one is left, then the rest, then none", batch);
        (await Server.AdminDatabase.SortedSetLengthAsync(TimeScored(store, cleanup))).Should().Be(_kept, "only the records not yet expired are left");
        var sent = CallRecording.Sent(lines);
        sent.Select(l => l.Command).Should().NotContain(["KEYS", "SCAN", "SSCAN", "HSCAN", "ZSCAN"]);
        var reads = sent.Where(l => l.Command == "ZRANGEBYSCORE" && l.Arguments[1] == TimeScored(store, cleanup).ToString()).ToList();
        reads.Should().NotBeEmpty("the expired records are found by time");
        reads.Select(CallRecording.Limit).Should().OnlyContain(
            count => count > 0 && count <= RetentionCleanupDuty.BatchSize, "each read of the time-scored set takes a page of at most 500, whatever the call's count");
    }

    /// <summary>The set that orders the cleanup's records by the time they expire from, which the kept records are left in.</summary>
    private static RedisKey TimeScored(RedisJobStore store, string cleanup) => cleanup switch
    {
        "jobs" => store.Keys.Finished(JobState.Succeeded),
        "batches" => store.Keys.FinishedBatches,
        "missed instants" => store.Keys.MissTimes,
        _ => store.Keys.NodeSampleTimes,
    };

    /// <summary>
    /// Stores <paramref name="count"/> records through the store, finished or recorded at the store's time now: jobs that
    /// succeeded; batches of one member each that succeeded, so a batch's members count one per batch; missed instants of
    /// one recurring job; samples of five nodes, a second apart.
    /// </summary>
    private static async Task SeedAsync(RedisJobStore store, string cleanup, int count)
    {
        switch (cleanup)
        {
            case "jobs":
                for (var start = 0; start < count; start += 500)
                {
                    var created = await store.CreateJobsAsync([.. Enumerable.Range(0, Math.Min(500, count - start)).Select(_ => new NewJob("PlainJob", "{}", "default"))], "client", Ct);
                    await Parallel.ForEachAsync(created, SixteenAtATime(), async (job, ct) => await SucceedAsync(store, job.JobId, ct));
                }

                break;
            case "batches":
                await Parallel.ForAsync(0, count, SixteenAtATime(), async (_, ct) =>
                {
                    var batch = await store.CreateBatchAsync(new NewBatch("nightly", [new NewJob("PlainJob", "{}", "default")], []), "client", ct);
                    await SucceedAsync(store, batch.Members[0].JobId!, ct);
                });
                break;
            case "missed instants":
                if (await store.GetRecurringJobAsync(_recurring, Ct) is null)
                {
                    (await store.AddRecurringJobAsync(RecurringTriggerChecks.Hourly(_recurring, await store.GetUtcNowAsync(Ct)), Ct)).Should().BeTrue();
                }

                var missing = (await store.GetRecurringJobAsync(_recurring, Ct))!;
                for (var i = 0; i < count; i++)
                {
                    var at = missing.NextRunAt!.Value;
                    var write = await store.WriteRecurringJobAsync(
                        new RecurringJobWrite(missing, missing with { NextRunAt = at.AddHours(1) }, missed: new MissedInstants(at, at, 1, 1, RecurringMissDropReason.ScheduleChange)), _node, Ct);
                    missing = write!.Written!;
                }

                break;
            default:
                var now = await store.GetUtcNowAsync(Ct);
                for (var i = 0; i < count; i++)
                {
                    await store.WriteNodeSampleAsync(InventoryValues.Sample(InventoryValues.NodeName(i % 5), now.AddSeconds(-i)), Ct);
                }

                break;
        }
    }

    private static async Task SucceedAsync(RedisJobStore store, JobId id, CancellationToken ct)
    {
        var claim = (await store.ClaimJobByIdAsync(id, _node, _lease, ct)).Claimed!;
        (await store.EndRunAsync(id, claim.LeaseToken, _node, RunOutcome.Succeeded(), ct)).Should().NotBeNull();
    }

    private static ParallelOptions SixteenAtATime() => new() { MaxDegreeOfParallelism = 16, CancellationToken = Ct };
}
