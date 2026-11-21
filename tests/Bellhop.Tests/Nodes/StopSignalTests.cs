using Bellhop.Nodes;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// The stop of a worker loop, signalled by any number of stops and by the host's disposal in any order: its token is
/// cancelled once, its callbacks always run, and nothing throws.
/// </summary>
public sealed class StopSignalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task SignalledThenDisposedAtOnce_StillRunsTheTokensCallbacks_AndEverySignalGetsTheSameOnes()
    {
        var signal = new StopSignal();
        using var release = new ManualResetEventSlim();
        var ran = 0;
        using var registration = signal.Token.Register(() =>
        {
            // Holds the callbacks on the pool, so the disposal comes while they still run.
            release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            Interlocked.Increment(ref ran);
        });

        var first = signal.SignalAsync();
        signal.Dispose();
        var second = signal.SignalAsync();
        release.Set();

        await first.WaitAsync(Ct);
        second.Should().BeSameAs(first, "a later signal waits for the first one's callbacks");
        ran.Should().Be(1, "the callback ran once, though the source was disposed while it was pending");
        signal.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task DisposedFirst_SignalsTheToken_AndALaterSignalOrDisposalDoesNotThrow()
    {
        var signal = new StopSignal();
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = signal.Token.Register(called.SetResult);

        signal.Dispose();
        var later = () => signal.SignalAsync();
        var again = signal.Dispose;

        await called.Task.WaitAsync(Ct);
        await later.Should().NotThrowAsync();
        again.Should().NotThrow();
        signal.Token.IsCancellationRequested.Should().BeTrue("the token stays readable after disposal");
        var registerAfter = () => signal.Token.Register(() => { });
        registerAfter.Should().NotThrow("a cancelled token runs a late callback at once");
    }
}
