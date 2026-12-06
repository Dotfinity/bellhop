using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.Streaming;

/// <summary>
/// A job's stream sends a change at the tick that reads it, also where that tick falls when a keep-alive is due: with a
/// PollInterval of at least the 15 s keep-alive interval, every tick does, and with the default 1 s every fifteenth.
/// Keep-alive comments still come no more than 15 s apart. In-memory store, the dashboard on a fake clock whose waits are
/// recorded, so the clock is moved only once the stream waits, and no metrics samples, whose waits are 15 s ones too.
/// </summary>
public sealed class JobStreamKeepAliveTests
{
    private static readonly TimeSpan _keepAlive = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-89")]
    public async Task WithAPollIntervalLongerThanTheKeepAliveInterval_EachChange_IsSentRightAfterTheKeepAliveItsTickFallsOn()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        await using var app = await OverviewApp.StartAsync(
            b => b.AddClient(),
            options: o =>
            {
                o.PollInterval = TimeSpan.FromSeconds(30);
                OverviewApp.NoSamples(o);
            },
            clock: clock);
        var (id, run) = await ProcessingAsync(app);
        await using var stream = await app.App.OpenJobStreamAsync(id);
        await stream.NextEventAsync("job");
        await stream.NextEventAsync("log");
        var opened = clock.GetUtcNow();

        foreach (var (fraction, step) in new[] { (0.25, 1), (0.5, 2) })
        {
            // The first tick's deadline and the wait after it, both until the keep-alive is due.
            await ParkedAsync(clock, _keepAlive, count: 2);
            (await app.Memory.SetJobProgressAsync(id, run.LeaseToken, fraction, $"step {step}", Ct)).Should().BeTrue();
            clock.Advance(_keepAlive);

            var keepAlive = await stream.ReadAsync();
            var job = await stream.ReadAsync();

            keepAlive.Comment.Should().Be("keep-alive", "the stream has been silent for 15 s (step {0})", step);
            job.Event.Should().Be("job", "the tick at the keep-alive reads the change and sends it, though PollInterval is 30 s (step {0})", step);
            using var data = JsonDocument.Parse(job.Data!);
            data.RootElement.GetProperty("progress").GetProperty("fraction").GetDouble().Should().Be(fraction);
            (clock.GetUtcNow() - opened).Should().Be(_keepAlive * step, "both came at the keep-alive, with no more time passing");
        }

        await ParkedAsync(clock, _keepAlive, count: 2);
        clock.Advance(_keepAlive);
        (await stream.ReadAsync()).Comment.Should().Be("keep-alive", "with nothing changed, the next message is the keep-alive 15 s on");
        (clock.GetUtcNow() - opened).Should().Be(_keepAlive * 3);
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-89")]
    public async Task WithTheDefaultPollInterval_AChangeReadByTheTickAtTheKeepAlive_IsSentAtThatTick_RightAfterTheKeepAlive()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        await using var app = await OverviewApp.StartAsync(b => b.AddClient(), options: OverviewApp.NoSamples, clock: clock);
        app.PollInterval.Should().Be(TimeSpan.FromSeconds(1), "the default");
        var (id, run) = await ProcessingAsync(app);
        await using var stream = await app.App.OpenJobStreamAsync(id);
        await stream.NextEventAsync("job");
        await stream.NextEventAsync("log");
        var opened = clock.GetUtcNow();
        var reads = app.Store.JobReads;

        // Fourteen ticks that find nothing new. At 14 s the tick's deadline and the wait after it are both 1 s.
        for (var second = 1; second <= 14; second++)
        {
            await ParkedAsync(clock, app.PollInterval, count: 1);
            clock.Advance(app.PollInterval);
            await Eventually.Async(() => app.Store.JobReads >= reads + (3 * second), $"the tick at {second} s reads the job");
        }

        await ParkedAsync(clock, app.PollInterval, count: 2);
        (await app.Memory.SetJobProgressAsync(id, run.LeaseToken, 0.75, "most of it", Ct)).Should().BeTrue();
        clock.Advance(app.PollInterval);

        var keepAlive = await stream.ReadAsync();
        var job = await stream.ReadAsync();

        keepAlive.Comment.Should().Be("keep-alive", "nothing was written for 15 s");
        job.Event.Should().Be("job", "the tick at 15 s sends the change, not one a PollInterval later");
        (clock.GetUtcNow() - opened).Should().Be(_keepAlive, "the clock did not move past the keep-alive");
        using var data = JsonDocument.Parse(job.Data!);
        data.RootElement.GetProperty("progress").GetProperty("message").GetString().Should().Be("most of it");
    }

    /// <summary>A job claimed through the store under a lease no test outlasts.</summary>
    private static async Task<(JobId Id, ClaimedJob Run)> ProcessingAsync(OverviewApp app)
    {
        var id = (await app.Memory.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var run = (await app.Memory.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromDays(1), Ct)).Claimed!;
        return (id, run);
    }

    /// <summary>
    /// Waits until <paramref name="count"/> waits of <paramref name="due"/> have started at the clock's current time: the
    /// stream's wait for its next tick, and, where it is as long, the deadline of the tick before it.
    /// </summary>
    private static Task ParkedAsync(WaitRecordingClock clock, TimeSpan due, int count) =>
        Eventually.Async(
            () => clock.Started.Count(w => w.DueTime == due && w.StartedAt == clock.GetUtcNow()) >= count,
            $"{count} waits of {due} have started at {clock.GetUtcNow():O}");
}
