namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// Property: Redis signals only change when nodes claim, never what happens to a job. Over seeded random signal streams
/// (the nodes' own wake-ups, duplicates, signals naming jobs that do not exist, arbitrary bytes, and B losing a random
/// share of them), a seeded workload of jobs that succeed and jobs that fail once first leaves every job with the history
/// the same workload leaves on the same two nodes with no Redis at all.
/// </summary>
public sealed class NotificationPropertyTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "INV-501")]
    public Task OverRandomSignalStreams_EveryJobsHistory_EqualsThatOfTheSameRunWithoutRedis() =>
        RandomCases.ForAllAsync(4, async random =>
        {
            var plain = random.Next(1, 6);
            var flaky = random.Next(1, 4);
            var withoutRedis = await RunAsync(plain, flaky, signals: null);
            var withRedis = await RunAsync(plain, flaky, signals: random);

            withRedis.Should().Equal(withoutRedis, "each of {0} jobs moves as without Redis, whatever the signals", plain + flaky);
        });

    private async Task<IReadOnlyList<string>> RunAsync(int plain, int flaky, Random? signals)
    {
        if (signals is null)
        {
            await using var polling = await NotificationRun.StartAsync(null, null);
            var polled = await polling.EnqueueAsync(plain, flaky);
            await polling.DrainAsync(polled);
            return await polling.HistoriesAsync(polled);
        }

        // B loses each signal by its own seeded draw, on the thread the client hands messages to.
        var losses = new Random(signals.Next());
        var share = signals.Next(0, 4);
        var multiplexerOfB = LossyMultiplexer.Wrap(await Scope.ConnectAsync("tiebreaker="), () =>
        {
            lock (losses)
            {
                return losses.Next(4) < share;
            }
        });
        await using var run = await NotificationRun.StartAsync(
            a => a.UseRedisNotifications(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix),
            b => b.UseRedisNotifications(multiplexerOfB, o => o.KeyPrefix = Scope.Prefix));
        await InjectedSignals.PublishAsync(Server.Admin, Scope.Prefix, signals, signals.Next(0, 8));
        var ids = await run.EnqueueAsync(plain, flaky);
        await run.DrainAsync(ids, () => InjectedSignals.PublishAsync(Server.Admin, Scope.Prefix, signals, signals.Next(0, 4)));
        return await run.HistoriesAsync(ids);
    }
}
