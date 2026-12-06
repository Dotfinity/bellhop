using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// Two and three worker stores of one namespace against one server, with runs that hold a queue's limit, a concurrency
/// key with Max 1, a unique key and an occurrence of a recurring job with overlap Skip, and one or two FLUSHALLs while
/// they run. After each flush the application enqueues jobs with the same keys and the same queue, and every node's
/// claims and lease renewals are released together. Once the pause ends, no second job holds the key, the queue slot or
/// the occurrence beside a run that kept its lease, the duplicate of the unique key was cancelled, and at no moment did two
/// active jobs hold it; each flush was reported by one node, and only the script that replaced the marker wrote the reset
/// record, one per namespace. The reconciliation's wait is passed on the stores' shared clock offset.
/// </summary>
public sealed class ResetConcurrencyTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string _queue = "default";
    private const string _limited = "limited";
    private const string _tenant = "tenant42";
    private const string _invoice = "invoice7";
    private const string _nightly = "nightly-cleanup";

    private static readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    private readonly List<ResetNode> _nodes = [];

    [Theory]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "REQ-534")]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-530")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-130")]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 1)]
    [InlineData(3, 2)]
    public async Task FlushesDuringRunsHoldingEveryKindOfKey_LeaveNoSecondHolderBesideTheRuns_AndOneRecordPerReplacement(int workers, int flushes)
    {
        var nodes = Enumerable.Range(1, workers).Select(i => Node($"n{i}")).ToList();
        var client = Scope.CreateStore();
        foreach (var node in nodes)
        {
            await node.IdleClaimAsync();
        }

        (await client.SetQueueConcurrencyLimitAsync(_limited, 1, Ct)).Should().BeTrue();
        var occurrence = new NewOccurrence(_nightly, new NewJob("PlainJob", "{}", _queue), OverlapPolicy.Skip);
        JobId[] held =
        [
            await CreateAsync(client, _limited),
            await CreateAsync(client, _queue, concurrencyKey: _tenant),
            await CreateAsync(client, _queue, uniqueKey: _invoice),
            (await client.CreateOccurrenceAsync(occurrence, "client", Ct)).Job!.Id,
        ];
        var runs = new List<(JobId Job, ResetNode Node, string Token)>();
        for (var i = 0; i < held.Length; i++)
        {
            var node = nodes[i % workers];
            runs.Add((held[i], node, (await node.Store.ClaimJobByIdAsync(held[i], node.Name, _lease, Ct)).Claimed!.LeaseToken));
        }

        var holders = new List<IReadOnlyList<string>>();
        (JobId Limited, JobId Keyed, JobId Unique, JobId Free) duplicates = default;
        var lines = await CallRecording.RecordAsync(Scope, async () =>
        {
            for (var flush = 0; flush < flushes; flush++)
            {
                await Scope.FlushAsync();
                holders.Add(await ResetRuns.ActiveHoldersAsync(Scope, _invoice));

                // What the operator and the application do during the pause: the queue's limit is set again, as a flush
                // takes runtime throttle limits back to their defaults, and jobs with the runs' keys are enqueued.
                (await client.SetQueueConcurrencyLimitAsync(_limited, 1, Ct)).Should().BeTrue();
                var unique = await client.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: _invoice), "client", Ct);
                unique.Outcome.Should().Be(JobCreationOutcome.Created, "the flush took the unique key's lock");
                duplicates = (await CreateAsync(client, _limited), await CreateAsync(client, _queue, concurrencyKey: _tenant), unique.JobId, await CreateAsync(client, _queue));
                holders.Add(await ResetRuns.ActiveHoldersAsync(Scope, _invoice));
                await FluentActions.Awaiting(() => client.CreateOccurrenceAsync(occurrence, "client", Ct)).Should().ThrowAsync<InvalidOperationException>(
                    "no occurrence is created while the marker is missing");

                var renewed = await ReleaseTogetherAsync(nodes, runs);

                renewed.Should().AllSatisfy(r => r.Should().NotBeNull("every run's renewal re-creates its record"), $"flush {flush + 1}");
                holders.Add(await ResetRuns.ActiveHoldersAsync(Scope, _invoice));
            }
        });
        var claimed = await ClaimUntilReadyAsync(nodes, duplicates.Free!, holders);

        holders.Should().AllSatisfy(h => h.Count.Should().BeLessThanOrEqualTo(1), "never two active jobs hold invoice7");
        holders[^1].Should().Equal([held[2].Value], "the run holds invoice7 again");
        claimed.Should().Equal([duplicates.Free!], "only the job without a key or a limited queue is claimed after the pause");
        foreach (var (job, node, _) in runs)
        {
            var info = (await client.GetJobAsync(job, Ct))!;
            (info.State, info.LeaseOwner).Should().Be((JobState.Processing, node.Name), "every run kept its lease and its record");
        }

        var admin = Server.AdminDatabase;
        (await admin.StringGetAsync(client.Keys.Concurrency(_tenant))).Should().Be(1, "the run alone holds tenant42");
        (await admin.HashGetAsync(client.Keys.Running, _limited)).Should().Be(1, "the run alone takes the queue's one slot");
        (await client.GetJobAsync(duplicates.Keyed!, Ct))!.State.Should().Be(JobState.Enqueued);
        (await client.GetJobAsync(duplicates.Limited!, Ct))!.State.Should().Be(JobState.Enqueued);
        var cancelled = (await client.GetJobHistoryAsync(duplicates.Unique!, Ct))!;
        (cancelled[^1].To, cancelled[^1].Reason).Should().Be((JobState.Cancelled, JobTransitionReason.DuplicateAfterReset));
        cancelled.Should().NotContain(t => t.To == JobState.Processing, "the duplicate never ran");
        var skipped = await client.CreateOccurrenceAsync(occurrence, "client", Ct);
        (skipped.Occurrence.State, skipped.Job).Should().Be((RecurringOccurrenceState.Skipped, null), "the run's occurrence is active again, so overlap Skip skips");
        (await admin.SortedSetLengthAsync(client.Keys.ActiveOccurrences(_nightly))).Should().Be(1);

        nodes.Sum(n => n.Logged("StoreWasReset").Count).Should().Be(flushes, "one node reports each flush");
        nodes.Sum(n => n.Logged("StoreReconciliationJoined").Count).Should().Be((workers - 1) * flushes, "every other node joins the value it wrote");
        var replacements = Replacements(lines);
        replacements.Should().HaveCount(flushes, "one replacement per flush");
        var recordWrites = lines.Where(l => l.Line.IsLua && CallRecording.WriteCommands.Contains(l.Line.Command) && l.Line.Arguments[1] == Scope.ResetKey().ToString()).ToList();
        recordWrites.Select(l => l.Parent).Should().OnlyContain(p => replacements.Select(r => r.Parent).Contains(p), "only the script that replaced the marker writes the record");
        replacements.Should().AllSatisfy(r => recordWrites.Where(w => w.Parent == r.Parent && w.Line.Command == "HSET").Should().ContainSingle(
            "every replacement records its reset in the same script"));
        var last = long.Parse(replacements[^1].Line.Arguments[3], CultureInfo.InvariantCulture);
        (await Scope.ResetAsync()).Should().Be(ResetHash.Unacknowledged(last), "the store holds one unacknowledged record, of the last reset");
    }

    public void Dispose()
    {
        foreach (var node in _nodes)
        {
            node.Dispose();
        }
    }

    private ResetNode Node(string name)
    {
        var node = new ResetNode(Scope, name, _leaseDuration);
        _nodes.Add(node);
        return node;
    }

    private static async Task<JobId> CreateAsync(RedisJobStore store, string queue, string? concurrencyKey = null, string? uniqueKey = null) =>
        (await store.CreateJobAsync(new NewJob("PlainJob", "{}", queue, uniqueKey: uniqueKey, concurrencyKey: concurrencyKey), "client", Ct)).JobId;

    /// <summary>The writes of the generation hash that replaced the marker: all three fields at once.</summary>
    private List<AttributedLine> Replacements(IReadOnlyList<AttributedLine> lines) =>
        [.. lines.Where(l => l.Line is { IsLua: true, Command: "HSET" } && l.Line.Arguments[1] == Scope.GenerationKey().ToString() && l.Line.Arguments.Count == 8)];

    /// <summary>
    /// Holds two claims of every node and a renewal of every run behind one gate, then opens it: every call continues on
    /// the thread pool at once. The renewals' answers.
    /// </summary>
    private static async Task<DateTimeOffset?[]> ReleaseTogetherAsync(List<ResetNode> nodes, List<(JobId Job, ResetNode Node, string Token)> runs)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claims = new List<Task>();
        foreach (var node in nodes)
        {
            claims.Add(Task.Run(async () => { await gate.Task; await node.IdleClaimAsync(); }, Ct));
            claims.Add(Task.Run(async () => { await gate.Task; await node.ClaimAsync(_lease, _queue, _limited); }, Ct));
        }

        var renewals = runs.Select(r => Task.Run(
            async () =>
            {
                await gate.Task;
                return await r.Node.Store.RenewLeaseAsync(r.Job, r.Token, _lease, Ct);
            },
            Ct)).ToList();
        gate.SetResult();
        await Task.WhenAll(claims);
        return await Task.WhenAll(renewals);
    }

    /// <summary>
    /// Ends the reconciliation: every node re-seeds, the wait passes, and every node claims at once, round after round,
    /// until every node is Ready and <paramref name="free"/> was claimed. The jobs the claims took; the unique key's holders
    /// after each round go to <paramref name="holders"/>.
    /// </summary>
    private async Task<List<JobId>> ClaimUntilReadyAsync(List<ResetNode> nodes, JobId free, List<IReadOnlyList<string>> holders)
    {
        foreach (var node in nodes)
        {
            node.Reseed();
        }

        Scope.PassTime(_leaseDuration + TimeSpan.FromSeconds(1));
        var claimed = new List<JobId>();
        for (var round = 0; round < 20 && (nodes.Any(n => n.Store.Readiness.State != RedisStoreState.Ready) || !claimed.Contains(free)); round++)
        {
            var taken = await Task.WhenAll(nodes.Select(n => Task.Run(() => n.ClaimAsync(_lease, _queue, _limited), Ct)));
            claimed.AddRange(taken.OfType<ClaimedJob>().Select(c => c.Job.Id));
            holders.Add(await ResetRuns.ActiveHoldersAsync(Scope, _invoice));
        }

        nodes.Should().AllSatisfy(n => n.Store.Readiness.State.Should().Be(RedisStoreState.Ready));
        var more = await Task.WhenAll(nodes.Select(n => Task.Run(() => n.ClaimAsync(_lease, _queue, _limited), Ct)));
        claimed.AddRange(more.OfType<ClaimedJob>().Select(c => c.Job.Id));
        return claimed;
    }
}
