using System.Diagnostics;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// How fast worker slots on separate connection pools claim and succeed jobs without throttles on the PostgreSQL store:
/// claims per second and each claim's latency. A measurement to compare across changes of the claim, not a goal;
/// its assertion only catches a claim that became unusably slow.
/// </summary>
[Collection(Measurements.Name)]
public sealed class ClaimThroughputTests(PostgresServer server)
{
    private const int Jobs = 2000;
    private const int Workers = 8;

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-39")]
    public async Task EightWorkers_ClaimAndSucceedTwoThousandJobsWithoutThrottles_AtAMeasuredRateAndLatency()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var seeder = await db.CreateMigratedStoreAsync();
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(w => Task.Run(
            async () =>
            {
                for (var i = w; i < Jobs; i += Workers)
                {
                    await seeder.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
                }
            },
            Ct)));

        var workers = new List<PostgreSqlJobStore>();
        try
        {
            for (var i = 0; i < Workers; i++)
            {
                var worker = db.CreateStore();
                workers.Add(worker);
                await worker.GetUtcNowAsync(Ct);
            }

            var latencies = new List<double>[Workers];
            var claimed = new List<JobId>[Workers];
            var total = Stopwatch.StartNew();
            await Task.WhenAll(workers.Select((worker, w) => Task.Run(
                async () =>
                {
                    (latencies[w], claimed[w]) = ([], []);
                    var node = $"node-{w % 2}";
                    var claim = new JobClaim(node, ["default"], ["PlainJob"], Lease);
                    while (true)
                    {
                        var started = Stopwatch.GetTimestamp();
                        var job = await worker.ClaimJobAsync(claim, Ct);
                        if (job is null)
                        {
                            return;
                        }

                        latencies[w].Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                        claimed[w].Add(job.Job.Id);
                        (await worker.MarkJobSucceededAsync(job.Job.Id, job.LeaseToken, node, null, Ct)).Should().NotBeNull();
                    }
                },
                Ct)));
            total.Stop();

            claimed.SelectMany(c => c).Should().OnlyHaveUniqueItems().And.HaveCount(Jobs, "every job is claimed once");
            var all = latencies.SelectMany(l => l).Order().ToArray();
            var perSecond = Jobs / total.Elapsed.TotalSeconds;
            TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{Jobs} unthrottled jobs, {Workers} workers: {total.Elapsed.TotalMilliseconds:F0} ms, {perSecond:F0} claims/s, " +
                $"claim latency p50 {Percentile(all, 0.50):F2} ms, p95 {Percentile(all, 0.95):F2} ms, p99 {Percentile(all, 0.99):F2} ms, max {all[^1]:F2} ms"));
            perSecond.Should().BeGreaterThan(50, "a claim and a success take well under the 160 ms per slot this allows");
        }
        finally
        {
            foreach (var worker in workers)
            {
                await worker.DisposeAsync();
            }
        }
    }

    private static double Percentile(double[] sorted, double fraction) => sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(fraction * sorted.Length) - 1)];
}
