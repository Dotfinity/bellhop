using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// The pause while the generation marker is missing or flagged, attacked by three worker stores that poll ready jobs and
/// a due recurring job, heartbeat and re-seed as a node's duties do, and by a client store, which never reconciles itself
/// and so reaches the claim, trigger and occurrence-start scripts throughout; in real time with LeaseDuration lowered to
/// one second. The workers' re-seeding ends only once the client has run each of those scripts, so the pause outlasts the
/// client's first round however slowly it runs. Whether the marker is removed, flagged or rolled back to an older value,
/// the server's recording shows no job claimed, no occurrence created and no waiting occurrence started before the flag
/// is cleared, all resume after it, and enqueues made during the pause, with a unique key or without, are accepted.
/// </summary>
public sealed class ClaimPauseTests(RedisServer server) : RedisTest(server)
{
    private const string _recurring = "nightly-sync";
    private const string _queued = "queued-sync";
    private const int _jobs = 6;

    private static readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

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
        var stores = Enumerable.Range(0, 3).Select(_ => Scope.CreateStore(bellhop: new BellhopOptions { LeaseDuration = _leaseDuration })).ToList();
        foreach (var store in stores)
        {
            store.WorkerStarting();
            await store.ClaimJobAsync(new JobClaim("seeing", ["idle"], ["PlainJob"], _lease), Ct);
        }

        // A waiting occurrence that could start: its earlier occurrence's job finished.
        var later = (await stores[0].GetUtcNowAsync(Ct)).AddDays(1);
        (await stores[0].AddRecurringJobAsync(RecurringJob(_queued, Whole(later), OverlapPolicy.Queue), Ct)).Should().BeTrue();
        var earlier = (await stores[0].CreateOccurrenceAsync(Occurrence(_queued, null, OverlapPolicy.Queue), "setup", Ct)).Job!;
        (await stores[0].CreateOccurrenceAsync(Occurrence(_queued, null, OverlapPolicy.Queue), "setup", Ct)).Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);
        var token = (await stores[0].ClaimJobByIdAsync(earlier.Id, "setup", _lease, Ct)).Claimed!.LeaseToken;
        (await stores[0].EndRunAsync(earlier.Id, token, "setup", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

        var seen = (await Scope.GenerationAsync()).Marker!.Value;
        await LoseAsync(loss, seen);
        if (loss == "older")
        {
            // Until a worker detects a rollback, a client's claims go on against the restored data.
            await stores[0].ClaimJobAsync(new JobClaim("seeing", ["idle"], ["PlainJob"], _lease), Ct);
            (await Scope.GenerationAsync()).IsFlagged.Should().BeTrue();
        }

        var enqueued = await stores[0].CreateJobsAsync(
            [.. Enumerable.Range(0, _jobs).Select(i => new NewJob("PlainJob", "{}", "default", uniqueKey: i % 2 == 0 ? $"unique-{i}" : null))], "client", Ct);
        enqueued.Should().AllSatisfy(c => c.Outcome.Should().Be(JobCreationOutcome.Created), "enqueues are never held by the pause");
        var now = await stores[0].GetUtcNowAsync(Ct);
        (await stores[0].AddRecurringJobAsync(RecurringJob(_recurring, Whole(now).AddMinutes(-1), OverlapPolicy.Allow), Ct)).Should().BeTrue();
        var clientConnection = Scope.ConnectionString();
        var client = Scope.Own(new RedisJobStore(
            new RedisConnection(clientConnection), Scope.Options(), new FakeTimeProvider(), NullLoggerFactory.Instance, StoreNamespace.Default,
            new BellhopOptions { LeaseDuration = _leaseDuration }, Scope.TimeOffset));

        var polls = new Polls();
        using var done = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        done.CancelAfter(TimeSpan.FromSeconds(30));
        var lines = await CallRecording.RecordAsync(Scope, () => Task.WhenAll(stores
            .Select((store, n) => Task.Run(() => PollAsync(store, $"node-{n}", polls, stores, done.Token), Ct))
            .Append(Task.Run(() => PollAsClientAsync(client, enqueued[0].JobId, polls, stores, done.Token), Ct))));

        var claimed = polls.Claimed;
        var triggers = polls.Triggers;
        claimed.Should().HaveCount(_jobs, "claims resumed after the clear");
        claimed.Should().OnlyHaveUniqueItems();
        triggers.Should().ContainSingle("the trigger resumed after the clear, and one node's write won").Which.Occurrences.Should().ContainSingle();
        var generation = Scope.GenerationKey().ToString();
        var clear = Index(lines, l => l.IsLua && l.Command == "HDEL" && l.Arguments[1] == generation);
        clear.Should().BeGreaterThanOrEqualTo(0, "a worker cleared the flag");
        var claims = Indexes(lines, l => l.IsLua && l.Command == "HSET" && l.Arguments.Skip(2).Take(2).SequenceEqual(["state", "2"]));
        claims.Should().HaveCount(_jobs).And.OnlyContain(i => i > clear, "no job moved to Processing before the flag was cleared");
        var jobKey = new System.Text.RegularExpressions.Regex("^" + System.Text.RegularExpressions.Regex.Escape(Scope.Prefix + "{_shared}{default}:job:") + "[^:]+$");
        var created = Enumerable.Range(0, lines.Count).Where(i => lines[i].Line is { IsLua: true, Command: "HSET" } line && jobKey.IsMatch(line.Arguments[1])
            && lines[i].Parent >= 0 && CallRecording.ScriptName(lines[lines[i].Parent].Line) == "write-recurring").Select(i => lines[i].Parent).Distinct().ToList();
        created.Should().ContainSingle("one trigger created the occurrence's job").Which.Should().BeGreaterThan(clear, "no occurrence was created during the pause");
        var started = Enumerable.Range(0, lines.Count).Where(i => lines[i].Line is { IsLua: true, Command: "HSET" } line && jobKey.IsMatch(line.Arguments[1])
            && lines[i].Parent >= 0 && CallRecording.ScriptName(lines[lines[i].Parent].Line) == "decide-occurrences").Select(i => lines[i].Parent).Distinct().ToList();
        started.Should().ContainSingle("the client started the waiting occurrence once").Which.Should().BeGreaterThan(clear, "no waiting occurrence started during the pause");
        polls.Started.Should().ContainSingle().Which.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        var clientName = Reconnections.ClientName(clientConnection);
        var attacks = CallRecording.Scripts([.. lines.Take(clear).Where(l => l.Name == clientName)])
            .Select(CallRecording.ScriptName).ToHashSet(StringComparer.Ordinal);
        attacks.Should().Contain(["claim-job", "write-recurring", "decide-occurrences"],
            "the client, which never reconciles itself, ran every script that claims, triggers or starts during the pause");
        client.Readiness.State.Should().Be(RedisStoreState.Ready, "a store without the worker never reconciles");
        (await Scope.GenerationAsync()).IsFlagged.Should().BeFalse();
        stores.Should().AllSatisfy(s => s.Readiness.State.Should().Be(RedisStoreState.Ready));
    }

    /// <summary>
    /// A worker node's work, in a loop until the attack is over: a heartbeat pass stamped before its heartbeat and re-seeded
    /// after it, a claim, and a trigger of each due recurring job its store reads, which a Reconciling store reads none of.
    /// A pass re-seeds only once the client has attacked: until then no worker can clear the flag.
    /// </summary>
    private static async Task PollAsync(RedisJobStore store, string node, Polls polls, IReadOnlyList<RedisJobStore> workers, CancellationToken ct)
    {
        while (!polls.Over(workers))
        {
            ct.ThrowIfCancellationRequested();
            var pass = store.ReseedPassStarting();
            await store.RecordHeartbeatAsync(new NodeHeartbeat(node, ["PlainJob"]), ct);
            if (polls.ClientAttacked)
            {
                store.Reseeded(pass);
            }

            if (await store.ClaimJobAsync(new JobClaim(node, ["default"], ["PlainJob"], _lease), ct) is { } job)
            {
                polls.Claimed.Add(job.Job.Id);
            }

            await TriggerAsync(store, node, polls, ct);
            await Task.Delay(50, ct);
        }
    }

    /// <summary>
    /// A client store's attack, in a loop until it is over: it never reconciles, so every call reaches its script: a claim,
    /// a claim of one job by id, a trigger of each due recurring job and a start of the waiting occurrences.
    /// </summary>
    private static async Task PollAsClientAsync(RedisJobStore client, JobId target, Polls polls, IReadOnlyList<RedisJobStore> workers, CancellationToken ct)
    {
        while (!polls.Over(workers))
        {
            ct.ThrowIfCancellationRequested();
            if (await client.ClaimJobAsync(new JobClaim("client", ["default"], ["PlainJob"], _lease), ct) is { } job)
            {
                polls.Claimed.Add(job.Job.Id);
            }

            if ((await client.ClaimJobByIdAsync(target, "client", _lease, ct)).Claimed is { } byId)
            {
                polls.Claimed.Add(byId.Job.Id);
            }

            var triggered = await TriggerAsync(client, "client", polls, ct);
            foreach (var decision in await client.StartWaitingOccurrencesAsync(10, "client", ct))
            {
                polls.Started.Add(decision);
            }

            if (triggered)
            {
                polls.ClientAttacked = true;
            }

            await Task.Delay(50, ct);
        }
    }

    /// <summary>Triggers each due recurring job the store reads; returns whether it read any, and so wrote.</summary>
    private static async Task<bool> TriggerAsync(RedisJobStore store, string node, Polls polls, CancellationToken ct)
    {
        var due = await store.GetDueRecurringJobsAsync(10, ct);
        foreach (var read in due)
        {
            var write = RecurringJobWrite.Trigger(read, read.NextRunAt!.Value.AddHours(1), null, [Occurrence(_recurring, read.NextRunAt, OverlapPolicy.Allow)], null);
            if (await store.WriteRecurringJobAsync(write, node, ct) is { } written)
            {
                polls.Triggers.Add(written);
            }
        }

        return due.Count > 0;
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

    private static DateTimeOffset Whole(DateTimeOffset time) => new(time.UtcTicks - (time.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);

    private static NewOccurrence Occurrence(string name, DateTimeOffset? at, OverlapPolicy policy) =>
        new(name, new NewJob("PlainJob", "{}", "recurring"), policy, 2, at);

    private static RecurringJobRecord RecurringJob(string name, DateTimeOffset nextRunAt, OverlapPolicy policy) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Runtime,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = policy,
        MaxQueuedOccurrences = 2,
        Payload = "{}",
        NextRunAt = nextRunAt,
    };

    /// <summary>What the pollers claimed, triggered and started, shared between them.</summary>
    private sealed class Polls
    {
        private bool _clientAttacked;

        public ConcurrentBag<JobId> Claimed { get; } = [];

        public ConcurrentBag<RecurringJobWriteResult> Triggers { get; } = [];

        public ConcurrentBag<OccurrenceDecision> Started { get; } = [];

        /// <summary>Whether the client has run a claim, a claim by id, a trigger and a start of the waiting occurrences.</summary>
        public bool ClientAttacked
        {
            get => Volatile.Read(ref _clientAttacked);
            set => Volatile.Write(ref _clientAttacked, value);
        }

        /// <summary>Every job claimed, the trigger landed, the waiting occurrence started and every worker Ready.</summary>
        public bool Over(IReadOnlyList<RedisJobStore> workers) =>
            Claimed.Count >= _jobs && !Triggers.IsEmpty && !Started.IsEmpty && workers.All(w => w.Readiness.State == RedisStoreState.Ready);
    }
}
