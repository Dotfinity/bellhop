using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store's bulk create: it runs the conformance suite's <see cref="BulkCreateConformance"/>, and here
/// the store's clock is checked to be read once per call and its own atomic step against concurrent claimers.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class BulkCreateStoreTests : BulkCreateConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task TheCall_ReadsTheStoresClockOnce_ForAllOfItsJobs()
    {
        var clock = new SteppingClock(JobNode.Start);
        var store = new InMemoryJobStore(clock);

        var creations = await store.CreateJobsAsync([BulkCreateStoreChecks.Job(0), BulkCreateStoreChecks.Job(1), BulkCreateStoreChecks.Job(2)], "client", Ct);

        clock.Reads.Should().Be(1);
        creations.Select(c => store.Job(c.JobId).CreatedAt).Should().AllBeEquivalentTo(JobNode.Start);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task ClaimersRacingBulkCalls_NeverSeePartOfACall()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        const int calls = 60;
        const int size = 12;
        var claim = new JobClaim("node-a", ["default"], ["PlainJob"], TimeSpan.FromMinutes(1));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new List<int>();
        var claimers = Enumerable.Range(0, 3).Select(_ => Task.Run(
            async () =>
            {
                var observations = new List<int>();
                while (!stop.IsCancellationRequested)
                {
                    if (await store.ClaimJobAsync(claim, CancellationToken.None) is not { } claimed)
                    {
                        await Task.Yield();
                        continue;
                    }

                    // The claimed job's call: every job of it must be stored already, whatever its state.
                    var call = CallOf(claimed.Job.Payload);
                    observations.Add((await KeyHolders.AllJobsAsync(store)).Count(job => CallOf(job.Payload) == call));
                }

                return observations;
            },
            CancellationToken.None)).ToList();

        for (var call = 0; call < calls; call++)
        {
            var jobs = Enumerable.Range(0, size).Select(i => new NewJob("PlainJob", PayloadOf(call, i), "default")).ToList();
            await Task.Run(() => store.CreateJobsAsync(jobs, "client", Ct), Ct);
        }

        await Eventually.Async(() => store.Job(Payloads.NthId(calls * size)).State == JobState.Processing, "every job was claimed");
        await stop.CancelAsync();
        foreach (var claimer in claimers)
        {
            seen.AddRange(await claimer);
        }

        seen.Should().HaveCount(calls * size);
        seen.Should().OnlyContain(visible => visible == size, "a claimer that took one job of a call finds every job of it stored");
    }

    private static string PayloadOf(int call, int index) => FormattableString.Invariant($"{{\"To\":\"call-{call}\",\"Count\":{index}}}");

    private static int CallOf(string payload)
    {
        var start = payload.IndexOf("call-", StringComparison.Ordinal) + 5;
        return int.Parse(payload.AsSpan(start, payload.IndexOf('"', start) - start), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A store's clock that moves on a millisecond at every read, so a test can count the reads.</summary>
    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public override DateTimeOffset GetUtcNow() => start.AddMilliseconds(Interlocked.Increment(ref _reads) - 1);
    }
}
