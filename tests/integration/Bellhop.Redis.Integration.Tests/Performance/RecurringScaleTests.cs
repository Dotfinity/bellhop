using System.Globalization;
using Bellhop.Redis.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Performance;

/// <summary>
/// The due recurring jobs among 1,000 definitions: a poll finds them with one range read of the NextRunAt sorted set,
/// bounded by the batch it asks for, and reads the definitions of the due ones only, whether none or some are due.
/// </summary>
public sealed class RecurringScaleTests(RedisServer server) : RedisTest(server)
{
    private const int _definitions = 1_000;
    private const int _due = 10;
    private const int _batchSize = 100;

    [Fact]
    [Trait("Req", "NFR-14")]
    [Trait("Req", "TECH-45")]
    public async Task APoll_ReadsTheNextRunAtSetOnceAsABoundedRange_AndOnlyTheDueDefinitions_WhetherNoneOrSomeAreDue()
    {
        var store = Scope.CreateStore();
        var now = await store.GetUtcNowAsync(Ct);
        var start = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero).AddHours(1);
        for (var i = 0; i < _definitions; i++)
        {
            (await store.AddRecurringJobAsync(Recurring(i, start.AddSeconds(i * 100)), Ct)).Should().BeTrue();
        }

        var none = await PollAsync(store);

        // The server's clock ran on while the definitions were written, for however long that took: the time passed is
        // measured from the store's time now, to halfway between the last definition due and the first one not.
        var pollAt = start.AddSeconds(((_due - 1) * 100) + 50);
        Scope.PassTime(pollAt - await store.GetUtcNowAsync(Ct));
        var some = await PollAsync(store);

        none.Due.Should().BeEmpty();
        some.Due.Select(j => j.Name).Should().Equal(Enumerable.Range(0, _due).Select(Name));
        foreach (var (_, lines) in new[] { none, some })
        {
            var sent = CallRecording.Sent(lines);
            var ranges = sent.Where(l => l.Command is "ZRANGEBYSCORE" or "ZRANGE").ToList();
            ranges.Should().ContainSingle("a poll is one range read").Which.Should().Match<MonitorLine>(
                l => l.Arguments[1] == store.Keys.RecurringDue.ToString() && CallRecording.Limit(l) == _batchSize);
            sent.Select(l => l.Command).Should().NotContain(["SMEMBERS", "SCAN", "SSCAN", "KEYS"], "a poll never reads every definition");
        }

        CallRecording.Sent(none.Lines).Select(l => l.Command).Should().Equal(["TIME", "ZRANGEBYSCORE"], "with nothing due no definition is read");
        CallRecording.Sent(some.Lines).Where(l => l.Command.StartsWith('H')).Should().HaveCount(_due, "the due definitions alone are read");
    }

    private async Task<(IReadOnlyList<RecurringJobRecord> Due, IReadOnlyList<AttributedLine> Lines)> PollAsync(RedisJobStore store)
    {
        IReadOnlyList<RecurringJobRecord> due = [];
        var lines = await CallRecording.RecordAsync(Scope, async () => due = await store.GetDueRecurringJobsAsync(_batchSize, Ct));
        return (due, lines);
    }

    private static string Name(int i) => string.Create(CultureInfo.InvariantCulture, $"tenant-{i:D4}/report");

    private static RecurringJobRecord Recurring(int i, DateTimeOffset nextRunAt) => new()
    {
        Name = Name(i),
        Origin = RecurringJobOrigin.Runtime,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = OverlapPolicy.Skip,
        MaxQueuedOccurrences = 1,
        Payload = "{}",
        NextRunAt = nextRunAt,
    };
}
