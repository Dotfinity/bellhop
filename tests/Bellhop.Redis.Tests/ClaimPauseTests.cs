using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests;

/// <summary>
/// The pause while the generation marker is missing or flagged, attacked by three worker stores that poll ready jobs and
/// a due recurring job, heartbeat and re-seed as a node's duties do, in real time with LeaseDuration lowered to one
/// second: whether the marker is removed, flagged or rolled back to an older value, the server's recording shows no job
/// claimed and no occurrence created before the flag is cleared, both resume after it, and enqueues made during the
/// pause, with a unique key or without, are accepted.
/// </summary>
public sealed class ClaimPauseTests(RedisServer server) : RedisTest(server)
{
    private const string Recurring = "nightly-sync";
    private const int Jobs = 6;

    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    [Theory]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-530")]
    [Trait("Req", "REQ-509")]
    [InlineData("missing")]
    [InlineData("flagged")]
    [InlineData("older")]
    public async Task WorkersPollingThroughALoss_ClaimNothing_AndCreateNoOccurrence_UntilTheFlagIsCleared_ThenBothResume(string loss)
    {
        var stores = Enumerable.Range(0, 3).Select(_ => Scope.CreateStore(bellhop: new BellhopOptions { LeaseDuration = LeaseDuration })).ToList();
        foreach (var store in stores)
        {
            store.WorkerStarting();
            await store.ClaimJobAsync(new JobClaim("seeing", ["idle"], ["PlainJob"], Lease), Ct);
        }

        var seen = (await Scope.GenerationAsync()).Marker!.Value;
        await LoseAsync(loss, seen);

        var enqueued = await stores[0].CreateJobsAsync(
            [.. Enumerable.Range(0, Jobs).Select(i => new NewJob("PlainJob", "{}", "default", uniqueKey: i % 2 == 0 ? $"unique-{i}" : null))], "client", Ct);
        enqueued.Should().AllSatisfy(c => c.Outcome.Should().Be(JobCreationOutcome.Created), "enqueues are never held by the pause");
        var now = await stores[0].GetUtcNowAsync(Ct);
        var due = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero).AddMinutes(-1);
        (await stores[0].AddRecurringJobAsync(RecurringJob(due), Ct)).Should().BeTrue();

        var claimed = new System.Collections.Concurrent.ConcurrentBag<JobId>();
        var triggers = new System.Collections.Concurrent.ConcurrentBag<RecurringJobWriteResult>();
        using var done = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        done.CancelAfter(TimeSpan.FromSeconds(30));
        var lines = await CallRecording.RecordAsync(Scope, () => Task.WhenAll(stores.Select((store, n) => Task.Run(
            () => PollAsync(store, $"node-{n}", claimed, triggers, done.Token), Ct))));

        claimed.Should().HaveCount(Jobs, "claims resumed after the clear");
        triggers.Should().ContainSingle("the trigger resumed after the clear, and one node's write won").Which.Occurrences.Should().ContainSingle();
        var generation = Scope.GenerationKey().ToString();
        var clear = Index(lines, l => l.IsLua && l.Command == "HDEL" && l.Arguments[1] == generation);
        clear.Should().BeGreaterThanOrEqualTo(0, "a worker cleared the flag");
        var claims = Indexes(lines, l => l.IsLua && l.Command == "HSET" && l.Arguments.Skip(2).Take(2).SequenceEqual(["state", "2"]));
        claims.Should().HaveCount(Jobs).And.OnlyContain(i => i > clear, "no job moved to Processing before the flag was cleared");
        var jobKey = new System.Text.RegularExpressions.Regex("^" + System.Text.RegularExpressions.Regex.Escape(Scope.Prefix + "{default}:job:") + "[^:]+$");
        var created = Enumerable.Range(0, lines.Count).Where(i => lines[i].Line is { IsLua: true, Command: "HSET" } line && jobKey.IsMatch(line.Arguments[1])
            && lines[i].Parent >= 0 && CallRecording.ScriptName(lines[lines[i].Parent].Line) == "write-recurring").Select(i => lines[i].Parent).Distinct().ToList();
        created.Should().ContainSingle("one trigger created the occurrence's job").Which.Should().BeGreaterThan(clear, "no occurrence was created during the pause");
        (await Scope.GenerationAsync()).IsFlagged.Should().BeFalse();
        stores.Should().AllSatisfy(s => s.Readiness.State.Should().Be(RedisStoreState.Ready));
    }

    /// <summary>
    /// A node's work, in a loop until every job is claimed and the trigger landed: a heartbeat pass stamped before its
    /// heartbeat and re-seeded after it, a claim, and a trigger of each due recurring job its store reads.
    /// </summary>
    private static async Task PollAsync(
        RedisJobStore store, string node, System.Collections.Concurrent.ConcurrentBag<JobId> claimed,
        System.Collections.Concurrent.ConcurrentBag<RecurringJobWriteResult> triggers, CancellationToken ct)
    {
        while (claimed.Count < Jobs || triggers.IsEmpty || store.Readiness.State != RedisStoreState.Ready)
        {
            ct.ThrowIfCancellationRequested();
            var pass = store.ReseedPassStarting();
            await store.RecordHeartbeatAsync(new NodeHeartbeat(node, ["PlainJob"]), ct);
            store.Reseeded(pass);
            if (await store.ClaimJobAsync(new JobClaim(node, ["default"], ["PlainJob"], Lease), ct) is { } job)
            {
                claimed.Add(job.Job.Id);
            }

            foreach (var read in await store.GetDueRecurringJobsAsync(10, ct))
            {
                var write = RecurringJobWrite.Trigger(read, read.NextRunAt!.Value.AddHours(1), null, [Occurrence(read.NextRunAt)], null);
                if (await store.WriteRecurringJobAsync(write, node, ct) is { } written)
                {
                    triggers.Add(written);
                }
            }

            await Task.Delay(50, ct);
        }
    }

    private async Task LoseAsync(string loss, long seen)
    {
        switch (loss)
        {
            case "missing":
                await Scope.RemoveGenerationAsync();
                break;
            case "flagged":
                await Server.AdminDatabase.HashSetAsync(Scope.GenerationKey(), "reconciling", seen);
                break;
            default:
                await Scope.WriteGenerationAsync(seen - 60_000_000, null, seen - 60_000_000);
                break;
        }
    }

    private static int Index(IReadOnlyList<AttributedLine> lines, Func<MonitorLine, bool> match)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (match(lines[i].Line))
            {
                return i;
            }
        }

        return -1;
    }

    private static List<int> Indexes(IReadOnlyList<AttributedLine> lines, Func<MonitorLine, bool> match) =>
        [.. Enumerable.Range(0, lines.Count).Where(i => match(lines[i].Line))];

    private static NewOccurrence Occurrence(DateTimeOffset? at) =>
        new(Recurring, new NewJob("PlainJob", "{}", "recurring"), OverlapPolicy.Allow, 1, at);

    private static RecurringJobRecord RecurringJob(DateTimeOffset nextRunAt) => new()
    {
        Name = Recurring,
        Origin = RecurringJobOrigin.Runtime,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = OverlapPolicy.Allow,
        Payload = "{}",
        NextRunAt = nextRunAt,
    };
}
