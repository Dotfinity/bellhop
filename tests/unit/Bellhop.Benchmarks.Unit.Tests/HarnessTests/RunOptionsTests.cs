using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class RunOptionsTests
{
    private const string _store = "PostgreSQL, UsePostgres with LISTEN/NOTIFY";

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(64)]
    public void For_RecordsThePollIntervalTheResolvedConcurrencyAndTheStore(int? concurrency)
    {
        var options = new BellhopOptions { PollInterval = TimeSpan.FromMilliseconds(250) };
        var workerOptions = new BellhopWorkerOptions { Concurrency = concurrency };

        var recorded = RunOptions.For(options, workerOptions, _store);

        recorded.Should().Be(new RunOptions(TimeSpan.FromMilliseconds(250), concurrency, _store));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void For_NullOptions_AreRejected()
    {
        var noOptions = () => RunOptions.For(null!, new BellhopWorkerOptions(), _store);
        var noWorkerOptions = () => RunOptions.For(new BellhopOptions(), null!, _store);

        noOptions.Should().ThrowExactly<ArgumentNullException>().WithParameterName("options");
        noWorkerOptions.Should().ThrowExactly<ArgumentNullException>().WithParameterName("workerOptions");
    }
}
