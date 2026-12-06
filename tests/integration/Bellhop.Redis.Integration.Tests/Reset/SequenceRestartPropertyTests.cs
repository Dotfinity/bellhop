using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// Job ids across resets: random runs of creates, one job or a bulk call, on two stores of one namespace, with flushes
/// between them, over a fixed set of seeds. A sequence counter a flush erased starts again from the server's time, so no
/// id is ever handed out twice, and every id is above every id handed out before it, in their ordinal order too, which a
/// run that survived a flush relies on to keep its id to itself.
/// </summary>
public sealed class SequenceRestartPropertyTests(RedisServer server) : RedisTest(server)
{
    private const int _steps = 25;

    private static readonly int[] _seeds = [3, 17, 29, 43, 61];

    [Fact]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "TECH-130")]
    public async Task RandomCreatesAndFlushes_NeverHandOutAnIdTwice_AndEveryIdIsAboveTheOnesBefore()
    {
        var stores = new[] { Scope.CreateStore(), Scope.CreateStore() };
        var given = new HashSet<string>(StringComparer.Ordinal);
        var flushes = 0;
        string? last = null;
        foreach (var seed in _seeds)
        {
            var random = new Random(seed);
            for (var step = 0; step < _steps; step++)
            {
                var roll = random.Next(10);
                if (roll < 2)
                {
                    await Scope.FlushAsync();
                    flushes++;
                    continue;
                }

                var count = roll < 6 ? 1 : random.Next(2, 60);
                var store = stores[random.Next(stores.Length)];
                var created = await store.CreateJobsAsync([.. Enumerable.Range(0, count).Select(_ => new NewJob("PlainJob", "{}", "q"))], "client", Ct);
                foreach (var id in created.Select(c => c.JobId.Value))
                {
                    given.Add(id).Should().BeTrue($"seed {seed}, step {step}: id {id} was handed out before");
                    if (last is not null)
                    {
                        string.CompareOrdinal(id, last).Should().BePositive($"seed {seed}, step {step}: id {id} comes after {last}");
                    }

                    last = id;
                }
            }
        }

        flushes.Should().BePositive("the runs must flush between creates");
    }
}
