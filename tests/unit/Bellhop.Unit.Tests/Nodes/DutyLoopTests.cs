using Bellhop.Nodes;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// The loop a background duty runs: started once, stopped by any number of stops at once or ended by disposal, cleared
/// by exactly one stop, and started again with a new loop after that.
/// </summary>
public sealed class DutyLoopTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-27")]
    public async Task Start_RunsTheLoopOnce_AndIsAliveUntilItEnds()
    {
        using var loop = new DutyLoop();
        var runs = 0;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        loop.IsAlive.Should().BeTrue("a loop not started yet is not reported dead");
        loop.Start(_ => { Interlocked.Increment(ref runs); return ended.Task; }).Should().BeTrue();
        loop.Start(_ => { Interlocked.Increment(ref runs); return Task.CompletedTask; }).Should().BeFalse("it is running already");
        await Eventually.Async(() => Volatile.Read(ref runs) == 1, "the loop ran");
        loop.IsAlive.Should().BeTrue();

        ended.SetException(new InvalidOperationException("The loop faulted."));
        await Eventually.Async(() => !loop.IsAlive, "the faulted loop is reported dead");
        runs.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    public async Task StopAsync_OfALoopNotStarted_ReturnsFalse_AndRunsNeitherStep()
    {
        using var loop = new DutyLoop();
        var steps = 0;

        var cleared = await loop.StopAsync(Ct, Step, Step);

        cleared.Should().BeFalse();
        steps.Should().Be(0);

        Task Step(CancellationToken ct)
        {
            steps++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task TwoStopsAtOnce_BothWaitForTheLoop_AndOnlyOneClearsIt()
    {
        using var loop = new DutyLoop();
        using var release = new ManualResetEventSlim();
        loop.Start(async stopping =>
        {
            await Task.Delay(Timeout.Infinite, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
        });

        var first = loop.StopAsync(Ct);
        var second = loop.StopAsync(Ct);
        await Task.Delay(20, Ct);
        first.IsCompleted.Should().BeFalse("the loop has not ended");
        second.IsCompleted.Should().BeFalse("the loop has not ended");
        release.Set();

        var cleared = await Task.WhenAll(first, second);
        cleared.Should().ContainSingle(c => c, "only the first stop to see the loop end clears it");
        (await loop.StopAsync(Ct)).Should().BeFalse("a later stop finds no loop");
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    public async Task StopAsync_StartsAlongsideOnceSignalled_AndRunsBeforeReleaseOnceBothHaveEnded()
    {
        using var loop = new DutyLoop();
        var order = new List<string>();
        var alongsideEnds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Start(async stopping =>
        {
            await Task.Delay(Timeout.Infinite, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (order)
            {
                order.Add("loop ended");
            }
        });

        var stop = loop.StopAsync(
            Ct,
            alongside: _ =>
            {
                lock (order)
                {
                    order.Add("alongside started");
                }

                return alongsideEnds.Task;
            },
            beforeRelease: _ =>
            {
                lock (order)
                {
                    order.Add("before release");
                }

                loop.Start(_ => Task.CompletedTask).Should().BeFalse("the loop is not cleared until the step has run");
                return Task.CompletedTask;
            });
        await Eventually.Async(() => { lock (order) { return order.Count == 2; } }, "the loop ended and the step alongside started");
        stop.IsCompleted.Should().BeFalse("the step alongside has not ended");
        alongsideEnds.SetResult();

        (await stop).Should().BeTrue();
        order.Should().HaveCount(3).And.EndWith("before release");
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    public async Task StopAsync_WhoseTokenEnds_StopsWaiting_ButLeavesTheLoopForALaterStopToClear()
    {
        using var loop = new DutyLoop();
        using var release = new ManualResetEventSlim();
        loop.Start(async stopping =>
        {
            await Task.Delay(Timeout.Infinite, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
        });
        using var impatient = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        impatient.CancelAfter(TimeSpan.FromMilliseconds(20));

        var stop = () => loop.StopAsync(impatient.Token);

        await stop.Should().ThrowAsync<OperationCanceledException>();
        release.Set();
        (await loop.StopAsync(Ct)).Should().BeTrue("the loop ended, and this stop cleared it");
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task Disposed_EndsTheLoop_AndALaterStopClearsIt_SoAStartRunsANewLoop()
    {
        var loop = new DutyLoop();
        var runs = 0;
        loop.Start(Run);

        loop.Dispose();
        var cleared = await loop.StopAsync(Ct);

        cleared.Should().BeTrue();
        loop.Start(Run).Should().BeTrue("the stop cleared the loop, so a new one starts");
        (await loop.StopAsync(Ct)).Should().BeTrue();
        runs.Should().Be(2);
        loop.Dispose();

        async Task Run(CancellationToken stopping)
        {
            Interlocked.Increment(ref runs);
            await Task.Delay(Timeout.Infinite, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
