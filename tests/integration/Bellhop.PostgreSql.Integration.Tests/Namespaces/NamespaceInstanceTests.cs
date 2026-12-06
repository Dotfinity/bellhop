using System.Globalization;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.PostgreSql.Tests.Namespaces;

/// <summary>
/// Two independent Bellhop instances in one process on one PostgreSQL database and schema, under namespaces a and b:
/// each with the same job type, its own recurring job, handler recorder, clock and PollInterval, 1 second for A and 3
/// for B. Each clock records the waits its instance starts, so an instance that read the other's options would show it.
/// </summary>
public sealed class NamespaceInstanceTests(PostgresServer server)
{
    private static readonly TimeSpan _pollA = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _pollB = TimeSpan.FromSeconds(3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-53")]
    [Trait("Req", "INV-125")]
    public async Task TwoInstancesOnOneDatabaseUnderTwoNamespaces_EachRunOnlyTheirOwnJobsOfOneName_WithTheirOwnOptions_AndOneOutlivesTheOther()
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        var timeA = new FakeTimeProvider(now);
        var timeB = new FakeTimeProvider(now);
        var clockA = new TimerRecordingClock(timeA);
        var clockB = new TimerRecordingClock(timeB);
        var ranA = new NamespaceRecorder();
        var ranB = new NamespaceRecorder();
        var a = Instance(db, "a", clockA, ranA, _pollA, bellhop => bellhop.AddRecurring("a-nightly", "0 3 * * *", new NamespacedJob("a", 0)));
        var b = Instance(db, "b", clockB, ranB, _pollB, bellhop => bellhop.AddRecurring("b-nightly", "0 4 * * *", new NamespacedJob("b", 0)));
        try
        {
            await a.StartAsync(Ct);
            await b.StartAsync(Ct);

            var jobsB = new List<JobId>();
            for (var i = 1; i <= 3; i++)
            {
                jobsB.Add((await Client(b).EnqueueAsync(new NamespacedJob("b", i), ct: Ct)).JobId);
            }

            var jobA = (await Client(a).EnqueueAsync(new NamespacedJob("a", 1), ct: Ct)).JobId;
            await RunUntilAsync(() => ranA.Ran.Count == 1, timeA, _pollA, "instance A ran its job");
            await RunUntilAsync(() => ranB.Ran.Count == 3, timeB, _pollB, "instance B ran its jobs");

            ranA.Ran.Should().Equal([("a", 1, jobA)], "A ran its one job and none of B's, though all four share a name and a queue");
            ranB.Ran.Select(r => (r.App, r.Id)).Should().BeEquivalentTo(jobsB.Select(id => ("b", id)));
            jobsB.Should().NotContain(jobA, "ids are unique across the namespaces of a store");
            foreach (var id in jobsB)
            {
                (await Client(a).GetAsync(id, Ct)).Should().BeNull("A's store shows none of B's jobs");
            }

            (await Client(b).GetAsync(jobA, Ct)).Should().BeNull("B's store shows none of A's jobs");
            (await Client(a).GetAsync(jobA, Ct))!.Payload.Should().Contain("\"a\"");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs WHERE namespace = 'a'")).Should().Be(1);
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs WHERE namespace = 'b'")).Should().Be(3);
            (await Manager(a).ListAsync(Ct)).Select(j => j.Name).Should().Equal("a-nightly");
            (await Manager(b).ListAsync(Ct)).Select(j => j.Name).Should().Equal("b-nightly");
            clockA.StartsOf(_pollA).Should().NotBeEmpty("A waits its own PollInterval");
            clockA.StartsOf(_pollB).Should().BeEmpty("A never waits B's PollInterval");
            clockB.StartsOf(_pollB).Should().NotBeEmpty("B waits its own PollInterval");
            clockB.StartsOf(_pollA).Should().BeEmpty("B never waits A's PollInterval");

            await a.StopAsync(Ct);
            var lateB = (await Client(b).EnqueueAsync(new NamespacedJob("b", 4), ct: Ct)).JobId;
            await RunUntilAsync(() => ranB.Ran.Count == 4, timeB, _pollB, "instance B ran a job after A stopped");

            ranB.Ran.Last().Should().Be(("b", 4, lateB));
            ranA.Ran.Should().ContainSingle("A ran nothing more");
            a.Node().State.Should().Be(NodeState.Stopped);
            b.Node().State.Should().Be(NodeState.Running);
            b.WorkerIsRunning().Should().BeTrue();
            var health = b.Services.GetRequiredService<HealthCheckService>();
            HealthReport? report = null;
            for (var run = 0; run < 3; run++)
            {
                report = await health.CheckHealthAsync(Ct);
            }

            report!.Status.Should().Be(HealthStatus.Healthy, "B reports healthy once its third run in a row passed, with A stopped");
        }
        finally
        {
            try
            {
                await a.StopAsync(CancellationToken.None);
                a.Dispose();
            }
            finally
            {
                await b.StopAsync(CancellationToken.None);
                b.Dispose();
            }
        }
    }

    private static IHost Instance(TestDatabase db, string ns, TimerRecordingClock clock, NamespaceRecorder recorder, TimeSpan pollInterval, Action<BellhopBuilder> configure)
    {
        var builder = HostingTesting.Builder(new Dictionary<string, string?>
        {
            ["Bellhop:Namespace"] = ns,
            ["Bellhop:PollInterval"] = pollInterval.ToString("c", CultureInfo.InvariantCulture),
        });
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton(recorder);
        builder.Services.AddHealthChecks().AddBellhopHealthCheck();
        builder.Services.AddBellhop(bellhop => configure(bellhop
            .UsePostgres(db.ConnectionString)
            .AddWorker()
            .AddJob<NamespacedJob, NamespacedJobHandler>()));
        return builder.Build();
    }

    private static IJobClient Client(IHost host) => host.Services.GetRequiredService<IJobClient>();

    private static IRecurringJobManager Manager(IHost host) => host.Services.GetRequiredService<IRecurringJobManager>();

    /// <summary>Moves the instance's clock on by its PollInterval until the condition holds.</summary>
    private static Task RunUntilAsync(Func<bool> condition, FakeTimeProvider time, TimeSpan pollInterval, string what) =>
        Eventually.Async(condition, what, () => time.Advance(pollInterval));
}
