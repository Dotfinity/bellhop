using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Jobs;

/// <summary>Creating calls with one unique key, arriving at once from clients on two nodes that share one store.</summary>
public sealed class UniqueKeyClusterTests
{
    private const int _callsPerRound = 40;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-105")]
    [Trait("Req", "REQ-120")]
    [Trait("Req", "REQ-150")]
    public async Task DuplicateKeyOnAnotherNode_ReturnsTheExistingJob()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var nodeA = await JobNode.StartAsync(store);
        await using var nodeB = await JobNode.StartAsync(store);

        var first = await nodeA.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { UniqueKey = "order-42" }, Ct);
        var second = await nodeB.Client.EnqueueAsync(new PlainJob("ada", 1), new EnqueueOptions { UniqueKey = "order-42" }, Ct);

        first.WasDuplicate.Should().BeFalse();
        second.Should().Be(new EnqueueResult(first.JobId, WasDuplicate: true));
        (await KeyHolders.AllJobsAsync(store)).Where(job => job.UniqueKey == "order-42" && KeyHolders.IsActive(job.State))
            .Should().ContainSingle().Which.Id.Should().Be(first.JobId);
    }

    [Fact]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "REQ-152")]
    public async Task ManyCallsWithAFreeKeyFromTwoNodes_CreateExactlyOneJob_AndEveryOtherCallReturnsItOrFails()
    {
        await using var cluster = await Cluster.StartAsync();

        for (var round = 0; round < 25; round++)
        {
            var key = $"order-{round}";
            var random = new Random(round);
            var policies = Enumerable.Range(0, _callsPerRound)
                .Select(_ => random.Pick<DuplicatePolicy?>([null, DuplicatePolicy.Ignore, DuplicatePolicy.Error, DuplicatePolicy.ReplaceSchedule]))
                .ToList();
            var kinds = Enumerable.Range(0, _callsPerRound).Select(_ => random.Next(4)).ToList();

            var outcomes = await Cluster.RaceAsync(call => cluster.Create(call, kinds[call], new EnqueueOptions { UniqueKey = key, DuplicatePolicy = policies[call] }));

            var created = outcomes.Where(o => o.Result is { WasDuplicate: false }).Should().ContainSingle($"round {round}").Which.Result!.JobId;
            for (var call = 0; call < _callsPerRound; call++)
            {
                if (outcomes[call].Result is { WasDuplicate: false })
                {
                    continue;
                }

                if (policies[call] == DuplicatePolicy.Error)
                {
                    outcomes[call].Failure.Should().BeOfType<DuplicateJobException>($"round {round}, call {call}")
                        .Which.ExistingJobId.Should().Be(created);
                }
                else
                {
                    outcomes[call].Result.Should().Be(new EnqueueResult(created, WasDuplicate: true), $"round {round}, call {call}");
                }
            }

            (await cluster.JobsWithKeyAsync(key)).Should().ContainSingle($"round {round}").Which.Id.Should().Be(created);
        }
    }

    [Fact]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "INV-100")]
    public async Task ManyCallsUnderErrorWithAFreeKeyFromTwoNodes_CreateExactlyOneJob_AndEveryOtherOneFails()
    {
        await using var cluster = await Cluster.StartAsync();

        for (var round = 0; round < 25; round++)
        {
            var key = $"order-{round}";
            var options = new EnqueueOptions { UniqueKey = key, DuplicatePolicy = DuplicatePolicy.Error };

            var outcomes = await Cluster.RaceAsync(call => cluster.Create(call, call % 4, options));

            var created = outcomes.Where(o => o.Result is not null).Should().ContainSingle($"round {round}").Which.Result!;
            created.WasDuplicate.Should().BeFalse();
            outcomes.Where(o => o.Result is null).Should().HaveCount(_callsPerRound - 1)
                .And.AllSatisfy(o => o.Failure.Should().BeOfType<DuplicateJobException>().Which.ExistingJobId.Should().Be(created.JobId));
            (await cluster.JobsWithKeyAsync(key)).Should().ContainSingle().Which.Id.Should().Be(created.JobId);
        }
    }

    /// <summary>Two client nodes on one in-memory store.</summary>
    private sealed class Cluster : IAsyncDisposable
    {
        private readonly JobNode[] _nodes;

        private Cluster(InMemoryJobStore store, JobNode[] nodes)
        {
            Store = store;
            _nodes = nodes;
        }

        public InMemoryJobStore Store { get; }

        public static async Task<Cluster> StartAsync()
        {
            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            return new Cluster(store, [await JobNode.StartAsync(store), await JobNode.StartAsync(store)]);
        }

        /// <summary>
        /// One creating call from the node <paramref name="call"/> picks: an enqueue, or a schedule for a future time, a
        /// past time or a delay.
        /// </summary>
        public Task<EnqueueResult> Create(int call, int kind, EnqueueOptions options)
        {
            var client = _nodes[call % _nodes.Length].Client;
            var job = new PlainJob($"call {call}", call);
            return kind switch
            {
                0 => client.EnqueueAsync(job, options, Ct),
                1 => client.ScheduleAsync(job, JobNode.Start.AddHours(1), options, Ct),
                2 => client.ScheduleAsync(job, JobNode.Start.AddHours(-1), options, Ct),
                _ => client.ScheduleAsync(job, TimeSpan.FromMinutes(30), options, Ct),
            };
        }

        /// <summary>Starts every call at once and gathers what each returned or threw, by call.</summary>
        public static async Task<IReadOnlyList<(EnqueueResult? Result, Exception? Failure)>> RaceAsync(Func<int, Task<EnqueueResult>> create)
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var outcomes = new ConcurrentDictionary<int, (EnqueueResult?, Exception?)>();
            var calls = Enumerable.Range(0, _callsPerRound).Select(call => Task.Run(
                async () =>
                {
                    await start.Task;
                    try
                    {
                        outcomes[call] = (await create(call), null);
                    }
                    catch (DuplicateJobException exception)
                    {
                        outcomes[call] = (null, exception);
                    }
                },
                Ct)).ToList();
            start.SetResult();
            await Task.WhenAll(calls);
            return [.. Enumerable.Range(0, _callsPerRound).Select(call => outcomes[call])];
        }

        public async Task<IReadOnlyList<JobInfo>> JobsWithKeyAsync(string key) =>
            [.. (await KeyHolders.AllJobsAsync(Store)).Where(job => job.UniqueKey == key)];

        public async ValueTask DisposeAsync()
        {
            foreach (var node in _nodes)
            {
                await node.DisposeAsync();
            }
        }
    }
}
