namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>Two calls started together, so that each comes first in some rounds of a race test.</summary>
internal static class Race
{
    /// <summary>Far longer than any round takes; reaching it means two writes waited on each other.</summary>
    public static readonly TimeSpan NoDeadlock = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs both calls behind one start gate, each after a spin of up to its bound, seeded by the round so a failing
    /// round runs the same again; both answers.
    /// </summary>
    public static async Task<(T1 First, T2 Second)> RunAsync<T1, T2>(int round, int firstSpin, int secondSpin, Func<Task<T1>> first, Func<Task<T2>> second)
    {
        var ct = TestContext.Current.CancellationToken;
        var random = new Random(round);
        var (a, b) = (random.Next(firstSpin), random.Next(secondSpin));
        using var start = new ManualResetEventSlim();
        var one = Task.Run(
            () =>
            {
                start.Wait(ct);
                Thread.SpinWait(a);
                return first();
            },
            ct);
        var two = Task.Run(
            () =>
            {
                start.Wait(ct);
                Thread.SpinWait(b);
                return second();
            },
            ct);
        start.Set();
        await Task.WhenAll(one, two).WaitAsync(NoDeadlock, ct);
        return (await one, await two);
    }
}
