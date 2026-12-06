using System.Globalization;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.PostgreSql.Tests.Hosting;

/// <summary>
/// Two independent Bellhop instances in one process: one on the in-memory store with a PollInterval of 1 second, one
/// on PostgreSQL with 3 seconds, each with its own job type, recurring job, handler recorder and clock. Each clock
/// records the waits its instance starts, so an instance that read the other's options would show it.
/// </summary>
public sealed class TwoInstanceTests(PostgresServer server)
{
    private static readonly TimeSpan _pollA = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _pollB = TimeSpan.FromSeconds(3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-53")]
    public async Task TwoInstancesOnDifferentStores_EachRunOnlyTheirOwnJobs_WithTheirOwnOptions_AndOneOutlivesTheOther()
    {
        await using var db = await server.CreateDatabaseAsync();
        var timeA = new FakeTimeProvider(JobNode.Start);
        var timeB = new FakeTimeProvider(await db.NowAsync());
        var clockA = new TimerRecordingClock(timeA);
        var clockB = new TimerRecordingClock(timeB);
        var ranA = new InstanceRecorder();
        var ranB = new InstanceRecorder();
        var a = Instance(clockA, ranA, _pollA, bellhop => bellhop.UseInMemoryStore()
            .AddJob<InstanceAJob, InstanceJobHandler<InstanceAJob>>()
            .AddRecurring<InstanceAJob>("a-nightly", "0 3 * * *", new InstanceAJob(0)));
        var b = Instance(clockB, ranB, _pollB, bellhop => bellhop.UsePostgres(db.ConnectionString)
            .AddJob<InstanceBJob, InstanceJobHandler<InstanceBJob>>()
            .AddRecurring<InstanceBJob>("b-nightly", "0 4 * * *", new InstanceBJob(0)));
        try
        {
            await a.StartAsync(Ct);
            await b.StartAsync(Ct);

            var jobA = (await Client(a).EnqueueAsync(new InstanceAJob(1), ct: Ct)).JobId;
            var jobB = (await Client(b).EnqueueAsync(new InstanceBJob(1), ct: Ct)).JobId;
            await RunUntilAsync(() => ranA.Ran.Count == 1, timeA, _pollA, "instance A ran its job");
            await RunUntilAsync(() => ranB.Ran.Count == 1, timeB, _pollB, "instance B ran its job");

            ranA.Ran.Should().Equal([(nameof(InstanceAJob), jobA)]);
            ranB.Ran.Should().Equal([(nameof(InstanceBJob), jobB)]);
            (await Client(a).GetAsync(jobB, Ct))?.Name.Should().NotBe("instance-b-job", "A's store holds none of B's jobs, whatever its ids");
            (await Client(b).GetAsync(jobA, Ct))?.Name.Should().NotBe("instance-a-job", "B's store holds none of A's jobs, whatever its ids");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs WHERE name = 'instance-a-job'")).Should().Be(0);
            await FluentActions.Awaiting(() => Client(a).EnqueueAsync(new InstanceBJob(9), ct: Ct))
                .Should().ThrowAsync<InvalidOperationException>("A registered only its own job type");
            await FluentActions.Awaiting(() => Client(b).EnqueueAsync(new InstanceAJob(9), ct: Ct))
                .Should().ThrowAsync<InvalidOperationException>("B registered only its own job type");
            (await Manager(a).ListAsync(Ct)).Select(j => j.Name).Should().Equal("a-nightly");
            (await Manager(b).ListAsync(Ct)).Select(j => j.Name).Should().Equal("b-nightly");
            clockA.StartsOf(_pollA).Should().NotBeEmpty("A waits its own PollInterval");
            clockA.StartsOf(_pollB).Should().BeEmpty("A never waits B's PollInterval");
            clockB.StartsOf(_pollB).Should().NotBeEmpty("B waits its own PollInterval");
            clockB.StartsOf(_pollA).Should().BeEmpty("B never waits A's PollInterval");

            await a.StopAsync(Ct);
            var lateB = (await Client(b).EnqueueAsync(new InstanceBJob(2), ct: Ct)).JobId;
            await RunUntilAsync(() => ranB.Ran.Count == 2, timeB, _pollB, "instance B ran a job after A stopped");

            ranB.Ran.Select(r => r.Id).Should().Equal(jobB, lateB);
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

    private static IHost Instance(TimerRecordingClock clock, InstanceRecorder recorder, TimeSpan pollInterval, Action<BellhopBuilder> configure)
    {
        var builder = HostingTesting.Builder(new Dictionary<string, string?>
        {
            ["Bellhop:PollInterval"] = pollInterval.ToString("c", CultureInfo.InvariantCulture),
        });
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton(recorder);
        builder.Services.AddHealthChecks().AddBellhopHealthCheck();
        builder.Services.AddBellhop(bellhop => configure(bellhop.AddWorker()));
        return builder.Build();
    }

    private static IJobClient Client(IHost host) => host.Services.GetRequiredService<IJobClient>();

    private static IRecurringJobManager Manager(IHost host) => host.Services.GetRequiredService<IRecurringJobManager>();

    /// <summary>Moves the instance's clock on by its PollInterval until the condition holds.</summary>
    private static Task RunUntilAsync(Func<bool> condition, FakeTimeProvider time, TimeSpan pollInterval, string what) =>
        Eventually.Async(condition, what, () => time.Advance(pollInterval));
}
