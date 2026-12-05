using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// The race checks' start gate lets no caller go before every caller has started, and holds no thread while they wait,
/// so more callers than the pool has threads still all run at once.
/// </summary>
public sealed class RaceGateTests
{
    [Fact]
    [Trait("Req", "TECH-105")]
    public async Task EveryCaller_RunsAtTheSameTimeAsAllTheOthers_AndTheResultsComeBackInCallerOrder()
    {
        const int callers = 64;
        var inside = 0;
        var allInside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var results = await RaceGate.RunAsync(callers, async caller =>
        {
            if (Interlocked.Increment(ref inside) == callers)
            {
                allInside.SetResult();
            }

            // Only a caller every other caller has reached in its call gets past here.
            await allInside.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            return caller;
        });

        results.Should().Equal(Enumerable.Range(0, callers));
    }

    [Fact]
    [Trait("Req", "TECH-105")]
    public async Task ACallThatThrows_FailsTheRace_WithItsException()
    {
        var race = () => RaceGate.RunAsync(4, caller => caller == 2 ? Task.FromException<int>(new InvalidOperationException("caller 2 failed")) : Task.FromResult(caller));

        await race.Should().ThrowAsync<InvalidOperationException>().WithMessage("caller 2 failed");
    }
}
