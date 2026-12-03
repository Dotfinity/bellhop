using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

// BenchmarkRun itself is built only by Begin, which skips the test unless BELLHOP_BENCHMARK is set, so only its static
// members are reachable here; the record it writes for a throwing measure is covered through AbortedMeasure,
// BenchmarkSettings.Redact and ResultFormat, which it is built from.
public sealed class BenchmarkRunTests
{
    [Fact]
    [Trait("Req", "TECH-123")]
    public void ReportCleanupFailure_WritesTheStepAndTheExceptionsToTheTestOutputInsteadOfThrowing()
    {
        var failure = new InvalidOperationException("The node would not stop.", new IOException("Connection reset."));

        BenchmarkRun.ReportCleanupFailure("Stopping the node", failure);

        TestContext.Current.TestOutputHelper!.Output.Should().Contain(
            "Stopping the node: InvalidOperationException: The node would not stop. Inner: IOException: Connection reset.");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ReportCleanupFailure_NullArguments_AreRejected()
    {
        var noStep = () => BenchmarkRun.ReportCleanupFailure(null!, new IOException());
        var noException = () => BenchmarkRun.ReportCleanupFailure("Stopping the node", null!);

        noStep.Should().ThrowExactly<ArgumentNullException>().WithParameterName("what");
        noException.Should().ThrowExactly<ArgumentNullException>().WithParameterName("exception");
    }
}
