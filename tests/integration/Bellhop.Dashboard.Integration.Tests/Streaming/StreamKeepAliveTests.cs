using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.Streaming;

/// <summary>
/// An event stream is never silent for longer than 15 s, so proxies do not close it as idle and the server notices a
/// client that went: not while the store read it waits for hangs, and not when PollInterval is longer than that.
/// </summary>
public sealed class StreamKeepAliveTests
{
    private static readonly TimeSpan _keepAlive = TimeSpan.FromSeconds(15);

    [Fact]
    [Trait("Req", "TECH-89")]
    [Trait("Req", "REQ-315")]
    public async Task WhileTheStoreReadHangs_AKeepAliveStillArrivesAfter15Seconds()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        await using var app = await OverviewApp.StartAsync(options: OverviewApp.NoSamples, clock: clock);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Store.HoldJobCounts = release.Task;
        try
        {
            await using var stream = await app.OpenStreamAsync();
            (await stream.ReadAsync()).Comment.Should().Be("open");
            await Eventually.Async(() => app.Store.JobCountReads == 1, "the stream's first read reaches the store and hangs there");

            // The stream waits for the read at most until its next keep-alive is due.
            await Eventually.Async(() => clock.Waits.Contains(_keepAlive), "the stream bounds its wait for the read");
            clock.Advance(_keepAlive);
            var message = await stream.ReadAsync();

            message.Comment.Should().Be("keep-alive");
            release.Task.IsCompleted.Should().BeFalse("the read is still held");
            app.Store.JobCountReads.Should().Be(1, "the stream waited for the shared read rather than starting another");
        }
        finally
        {
            release.SetResult();
        }
    }

    [Fact]
    [Trait("Req", "TECH-89")]
    [Trait("Req", "REQ-315")]
    public async Task WithAPollIntervalLongerThan15Seconds_KeepAlivesStillComeEvery15Seconds()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        await using var app = await OverviewApp.StartAsync(
            options: o =>
            {
                o.PollInterval = TimeSpan.FromMinutes(1);
                OverviewApp.NoSamples(o);
            },
            clock: clock);

        // Read once first, so the stream's first read is cached and its only 15 s waits are those before its keep-alives.
        await app.OverviewAsync();
        await using var stream = await app.OpenStreamAsync();
        await stream.NextOverviewAsync();
        var opened = clock.GetUtcNow();

        for (var n = 1; n <= 6; n++)
        {
            await StreamLifetimeTests.WaitStartedNowAsync(clock);
            clock.Advance(_keepAlive);
            var message = await stream.ReadAsync();

            message.Comment.Should().Be("keep-alive", "the overview did not change, so the stream says only that it is open");
            (clock.GetUtcNow() - opened).Should().Be(_keepAlive * n);
        }
    }
}
