using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The signal that ends a store's waits for work: a set completes every wait in progress, or the next one when none
/// waits, and a store that ends its waits at disposal cancels them.
/// </summary>
public sealed class WorkSignalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "TECH-63")]
    public async Task Set_CompletesEveryWaitInProgress_AndKeepsNothingForTheNext()
    {
        var signal = new WorkSignal();
        var first = signal.WaitAsync(Ct);
        var second = signal.WaitAsync(Ct);

        signal.Set();

        await Task.WhenAll(first, second).WaitAsync(Ct);
        signal.WaitAsync(Ct).IsCompleted.Should().BeFalse("the set was used up by the waits in progress");
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "TECH-63")]
    public async Task Set_WhileNothingWaits_IsKeptForTheNextWaitOnly()
    {
        var signal = new WorkSignal();

        signal.Set();
        signal.Set();

        signal.WaitAsync(Ct).IsCompletedSuccessfully.Should().BeTrue("news that arrived while nothing waited is kept");
        var next = signal.WaitAsync(Ct);
        next.IsCompleted.Should().BeFalse("two sets while nothing waited are kept as one");
        signal.Set();
        await next.WaitAsync(Ct);
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "TECH-63")]
    public async Task AWaitWhoseTokenIsCancelled_EndsAlone_AndALaterSetIsKeptForTheNextWait()
    {
        var signal = new WorkSignal();
        using var cancel = new CancellationTokenSource();
        var cancelled = signal.WaitAsync(cancel.Token);

        await cancel.CancelAsync();
        var wait = () => cancelled;
        await wait.Should().ThrowAsync<OperationCanceledException>();
        signal.Set();

        signal.WaitAsync(Ct).IsCompletedSuccessfully.Should().BeTrue("the cancelled wait no longer counts as waiting");
    }

    [Fact]
    [Trait("Req", "TECH-38")]
    [Trait("Req", "TECH-63")]
    public async Task CancelWaits_CancelsEveryWaitInProgress_AndLeavesTheSignalUsable()
    {
        var signal = new WorkSignal();
        var first = signal.WaitAsync(Ct);
        var second = signal.WaitAsync(Ct);

        signal.CancelWaits();

        var waits = () => Task.WhenAll(first, second);
        await waits.Should().ThrowAsync<OperationCanceledException>();
        first.IsCanceled.Should().BeTrue();
        second.IsCanceled.Should().BeTrue();
        var later = signal.WaitAsync(Ct);
        signal.Set();
        await later.WaitAsync(Ct);
    }
}
