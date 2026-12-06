using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// Running nodes after a loss: an idle worker writes a missing marker at its next poll and a busy one at its next lease
/// renewal; a worker that saw a flush re-seeds its code-defined recurring jobs and registration, clears the flag and
/// claims again; code-defined recurring jobs removed from the store come back within RecurringReconcileInterval on a
/// worker, never on a client-only node, and two workers bring them back once; a client-only node never advances or
/// clears the marker. The node's clock is a fake the test moves to drive its loops; the reconciliation's wait passes in
/// real time on the server's clock.
/// </summary>
public sealed class ReconcilingHostTests(RedisServer server) : RedisTest(server)
{
    private const string _recurring = "hourly-report";

    private static readonly TimeSpan _step = TimeSpan.FromMilliseconds(200);

    [Fact]
    [Trait("Req", "LIV-501")]
    [Trait("Req", "REQ-507")]
    public async Task AnIdleWorker_WritesAMissingMarker_WithinOnePollInterval()
    {
        await using var host = WorkerHost();
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        await Polling.UntilAsync(() => Task.FromResult(store.Generation.LastSeen is not null), "the worker's first claim read the marker");
        var step = TimeSpan.FromMilliseconds(100);

        // Removed inside the recording: a claim the startup left in flight can run at once and write the marker again.
        var elapsed = TimeSpan.Zero;
        var lines = await CallRecording.RecordAsync(Scope, async () =>
        {
            await Scope.RemoveGenerationAsync();
            elapsed = await StepUntilMarkerAsync(host, step);
        });
        await LoggedAsync(host, "StoreWasReset");

        elapsed.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(1) + step, "the claim loop reads the marker every PollInterval");
        Writer(lines).Should().Be("generation", "the idle claim read the marker with the generation script");
        host.Logged("StoreWasReset").Should().ContainSingle("the node had seen a marker, so the write is REQ-507's");
        (await Scope.GenerationAsync()).IsFlagged.Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "LIV-501")]
    [Trait("Req", "REQ-507")]
    public async Task AWorkerWithEverySlotBusy_WritesAMissingMarker_AtItsNextLeaseRenewal()
    {
        var hold = new JobHold();

        // The steps below move the node's clock a fifth as fast as the server's, so the held job's lease, which ends by the
        // server's clock, can end before its renewal falls due by the node's. A lease-recovery pass then would take the
        // job back and read the marker first; with PollInterval at a day, none runs after the one at start, and the
        // enqueue wakes the claim.
        await using var host = WorkerHost(
            b => b.AddJob<HeldJob, HeldJobHandler>().Services.AddSingleton(hold), o => o.Concurrency = 1, pollInterval: TimeSpan.FromDays(1));
        await host.StartAsync();
        await host.Client.EnqueueAsync(new HeldJob(), ct: Ct);
        await Pacing.HostsUntilAsync([host], () => Task.FromResult(hold.Started.Task.IsCompleted), "the held job started");
        var step = TimeSpan.FromMilliseconds(50);

        // Removed inside the recording: a renewal the earlier steps left due can run at once and write the marker again.
        var elapsed = TimeSpan.Zero;
        var lines = await CallRecording.RecordAsync(Scope, async () =>
        {
            await Scope.RemoveGenerationAsync();
            elapsed = await StepUntilMarkerAsync(host, step);
        });
        await LoggedAsync(host, "StoreWasReset");
        hold.Release.SetResult();

        elapsed.Should().BeLessThanOrEqualTo((TimeSpan.FromSeconds(1) / 3) + step, "the lease is renewed every LeaseDuration / 3, the HeartbeatInterval");
        Writer(lines).Should().Be("renew-lease", "with no slot free the lease renewal is the read that finds the marker missing");
        host.Logged("StoreWasReset").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "LIV-500")]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "REQ-203")]
    public async Task AfterAFlush_AWorkerReseedsItsRecurringJobsAndRegistration_ClearsTheFlag_AndClaimsAgain()
    {
        await using var host = WorkerHost(b => b.AddRecurring(_recurring, "0 * * * *", new PlainJob("ada@example.com", 1)));
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        await Pacing.HostsUntilAsync([host], async () => (await store.GetRecurringJobsAsync(Ct)).Count == 1 && store.Generation.LastSeen is not null, "the node stored its recurring job");

        await Scope.FlushAsync();
        var id = (await host.Client.EnqueueAsync(new PlainJob("bob@example.com", 2), ct: Ct)).JobId;
        await Pacing.HostsUntilAsync(
            [host],
            async () =>
            {
                var state = (await store.GetJobAsync(id, Ct))!.State;
                if (state != JobState.Enqueued)
                {
                    (await Scope.GenerationAsync()).IsFlagged.Should().BeFalse("no job is claimed while the marker is flagged");
                }

                // The node logs StoreReconciled after it becomes Ready, so another loop can claim and run the job first.
                return state == JobState.Succeeded && host.Logged("StoreReconciled").Count > 0;
            },
            "the job ran after the reconciliation, which the node logged");

        host.Logged("StoreWasReset").Should().ContainSingle();
        host.Logged("StoreReconciled").Should().ContainSingle();
        (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Name.Should().Be(_recurring);

        // The registry itself: GetNodesAsync leaves out a registration StaleNodeAge (LeaseDuration here) old by the
        // server's clock, which passes in real time once the test stops moving the node's clock to its next heartbeat.
        (await Server.AdminDatabase.SortedSetLengthAsync(store.Keys.Nodes)).Should().Be(1, "the worker registered again after the flush");
        (await Scope.GenerationAsync()).IsFlagged.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-510")]
    [Trait("Req", "REQ-203")]
    public async Task ACodeDefinedRecurringJobRemovedFromTheStore_ExistsAgainOnAWorker_WithinRecurringReconcileInterval()
    {
        await using var host = WorkerHost(b => b.AddRecurring(_recurring, "0 * * * *", new PlainJob("ada@example.com", 1)));
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        await Pacing.HostsUntilAsync([host], async () => (await store.GetRecurringJobsAsync(Ct)).Count == 1, "the node stored its recurring job");
        await RemoveAsync();
        var removedAt = host.Clock.GetUtcNow();

        await Pacing.HostsUntilAsync([host], async () => (await store.GetRecurringJobsAsync(Ct)).Count == 1, "the node stored its recurring job again");

        (host.Clock.GetUtcNow() - removedAt).Should().BeLessThan(RedisStoreOptions.DefaultRecurringReconcileInterval);
    }

    [Fact]
    [Trait("Req", "REQ-510")]
    [Trait("Req", "REQ-203")]
    public async Task TwoWorkersBringingBackTheSameRemovedDefinition_StoreItOnce_AndNeitherFails()
    {
        await using var first = WorkerHost(b => b.AddRecurring(_recurring, "0 * * * *", new PlainJob("ada@example.com", 1)));
        await using var second = WorkerHost(b => b.AddRecurring(_recurring, "0 * * * *", new PlainJob("ada@example.com", 1)));
        await first.StartAsync();
        await second.StartAsync();
        var store = (RedisJobStore)first.Store;
        await Pacing.HostsUntilAsync([first, second], async () => (await store.GetRecurringJobsAsync(Ct)).Count == 1, "the nodes stored their recurring job");
        await RemoveAsync();

        await Pacing.HostsUntilAsync([first, second], async () => (await store.GetRecurringJobsAsync(Ct)).Count == 1, "a node stored the recurring job again");
        for (var i = 0; i < 10; i++)
        {
            first.Clock.Advance(_step);
            second.Clock.Advance(_step);
            await Task.Delay(20, Ct);
        }

        (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle();
        (await Server.AdminDatabase.SortedSetLengthAsync(Scope.Prefix + "{_shared}{default}:recurring")).Should().Be(1, "one definition is due once");
        first.Logged("RecurringReconciliationFailed").Concat(second.Logged("RecurringReconciliationFailed")).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-510")]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "REQ-527")]
    [Trait("Req", "REQ-509")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClientOnlyNode_NeverReconcilesRecurringJobs_NorAdvancesOrClearsTheMarker(bool flagged)
    {
        var seeded = await Scope.GenerationAsync();
        if (flagged)
        {
            await Scope.WriteGenerationAsync(seeded.Marker!.Value, seeded.Marker, seeded.LastReset!.Value);
            seeded = await Scope.GenerationAsync();
        }

        await using var host = RedisHost.Create(
            b => b.UseRedis(Scope.ConnectionString(), o =>
            {
                o.KeyPrefix = Scope.Prefix;
                o.RecurringReconcileInterval = TimeSpan.FromSeconds(1);
            }).AddClient().AddRecurring(_recurring, "0 * * * *", new PlainJob("ada@example.com", 1)),
            new Dictionary<string, string?> { ["Bellhop:LeaseDuration"] = "00:00:01" });
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        await host.Client.EnqueueAsync(new PlainJob("bob@example.com", 2), ct: Ct);

        for (var i = 0; i < 20; i++)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(75, Ct);
        }

        (await store.GetRecurringJobsAsync(Ct)).Should().BeEmpty("a client-only node runs no Redis recurring reconciliation");
        (await Scope.GenerationAsync()).Should().Be(seeded, "a client-only node never advances or clears the marker");
        host.Logs.Entries.Where(e => e.EventId.Id is >= 4315 and <= 4318).Should().BeEmpty();
    }

    private RedisHost WorkerHost(
        Action<BellhopBuilder>? configure = null, Action<BellhopWorkerOptions>? worker = null, TimeSpan? pollInterval = null)
    {
        var settings = new Dictionary<string, string?> { ["Bellhop:LeaseDuration"] = "00:00:01" };
        if (pollInterval is { } interval)
        {
            settings["Bellhop:PollInterval"] = interval.ToString("c", CultureInfo.InvariantCulture);
        }

        return RedisHost.Create(
            b =>
            {
                b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddWorker(worker);
                configure?.Invoke(b);
            },
            settings);
    }

    /// <summary>Removes the recurring job's definition as another node would, through a store of its own.</summary>
    private async Task RemoveAsync()
    {
        var other = Scope.CreateStore();
        var read = (await other.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;
        (await other.WriteRecurringJobAsync(new RecurringJobWrite(read, null), "remover", Ct)).Should().NotBeNull();
        (await other.GetRecurringJobsAsync(Ct)).Should().BeEmpty();
    }

    /// <summary>The script that wrote the generation hash in <paramref name="lines"/>: one write, by one script.</summary>
    private string Writer(IReadOnlyList<AttributedLine> lines)
    {
        var generation = Scope.GenerationKey().ToString();
        var write = lines.Where(l => l.Line is { IsLua: true, Command: "HSET" } && l.Line.Arguments[1] == generation).Should().ContainSingle().Subject;
        return CallRecording.ScriptName(lines[write.Parent].Line);
    }

    /// <summary>
    /// Moves the host's clock on by <paramref name="step"/> at a time until the marker exists, giving the node a quarter
    /// of a second of real time after each step to make the call it fell due for; how far the clock moved.
    /// </summary>
    private async Task<TimeSpan> StepUntilMarkerAsync(RedisHost host, TimeSpan step)
    {
        var start = host.Clock.GetUtcNow();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            host.Clock.Advance(step);
            var settled = DateTime.UtcNow + TimeSpan.FromMilliseconds(250);
            while (DateTime.UtcNow < settled)
            {
                if (!(await Scope.GenerationAsync()).IsMissing)
                {
                    return host.Clock.GetUtcNow() - start;
                }

                await Task.Delay(10, Ct);
            }

            DateTime.UtcNow.Should().BeBefore(deadline, "a worker writes the marker");
        }
    }

    /// <summary>
    /// Waits, without moving the clock, until the host logged <paramref name="eventName"/>: the call that wrote the marker
    /// logs the reset once its reply is in, after the marker is already there to read.
    /// </summary>
    private static Task LoggedAsync(RedisHost host, string eventName) =>
        Polling.UntilAsync(() => Task.FromResult(host.Logged(eventName).Count > 0), $"the node logged {eventName}");
}

/// <summary>A job whose handler runs until the test releases it.</summary>
public sealed record HeldJob : IJob;

/// <summary>Holds every <see cref="HeldJob"/> until <see cref="Release"/> completes.</summary>
public sealed class JobHold
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class HeldJobHandler(JobHold hold) : IJobHandler<HeldJob>
{
    public async Task HandleAsync(HeldJob job, JobContext ctx, CancellationToken ct)
    {
        hold.Started.TrySetResult();
        await hold.Release.Task.WaitAsync(ct);
    }
}
