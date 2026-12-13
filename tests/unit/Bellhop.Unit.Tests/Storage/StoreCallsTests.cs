using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// A store call made for an application: a failure is logged and thrown on, while the caller's own cancellation and a
/// rejection of the caller's mistake are thrown on without the log entry.
/// </summary>
public sealed class StoreCallsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task LoggedAsync_ReturnsTheAnswer_AndLogsNothing()
    {
        var logged = new List<Exception>();

        var answer = await StoreCalls.LoggedAsync(() => Task.FromResult(42), logged.Add, Ct);

        answer.Should().Be(42);
        logged.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task LoggedAsync_LogsAFailure_ThenThrowsItOn()
    {
        var logged = new List<Exception>();
        var failure = new IOException("connection reset");

        var call = () => StoreCalls.LoggedAsync<int>(() => throw failure, logged.Add, Ct);

        (await call.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        logged.Should().Equal(failure);
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task LoggedAsync_ThrowsTheCallersCancellation_WithoutLoggingIt_ButLogsACancellationTheCallerDidNotAskFor()
    {
        var logged = new List<Exception>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var timedOut = new TaskCanceledException("the store's own timeout");

        var callersCancellation = () => StoreCalls.LoggedAsync<int>(() => throw new OperationCanceledException(cancelled.Token), logged.Add, cancelled.Token);
        var storesCancellation = () => StoreCalls.LoggedAsync<int>(() => throw timedOut, logged.Add, Ct);

        await callersCancellation.Should().ThrowAsync<OperationCanceledException>();
        logged.Should().BeEmpty("the caller cancelled the call");
        await storesCancellation.Should().ThrowAsync<TaskCanceledException>();
        logged.Should().Equal(timedOut);
    }

    [Fact]
    [Trait("Req", "REQ-120")]
    public async Task LoggedAsync_ThrowsARejection_WithoutLoggingIt()
    {
        var logged = new List<Exception>();

        var call = () => StoreCalls.LoggedAsync<int>(
            () => throw new NotSupportedException("no transactions"), logged.Add, Ct, static exception => exception is NotSupportedException);

        await call.Should().ThrowAsync<NotSupportedException>();
        logged.Should().BeEmpty();
    }
}
