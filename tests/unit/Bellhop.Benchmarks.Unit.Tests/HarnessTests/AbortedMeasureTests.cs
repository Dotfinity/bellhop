using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class AbortedMeasureTests
{
    private const string _canary = "canary-74";
    private const string _postgresConnection = "Host=bench-db;Username=bench;Password=" + _canary;
    private const string _redisConnection = "bench-redis:6379,password=" + _canary;

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Verdict_IsAlwaysIncomplete()
    {
        var aborted = SampleResults.Aborted(machine: SampleResults.ReferenceMachine(), server: new ServerInfo("Redis", "7.4.1", null, null));

        aborted.Verdict.Should().Be(Verdict.Incomplete);
        (aborted with { Mode = BenchmarkRun.FullModeName, Error = string.Empty }).Verdict.Should().Be(Verdict.Incomplete);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Describe_OneException_IsItsTypeAndMessage()
    {
        AbortedMeasure.Describe(new TimeoutException("The probe timed out.")).Should().Be("TimeoutException: The probe timed out.");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Describe_InnerExceptions_FollowOutermostFirst()
    {
        var exception = new InvalidOperationException(
            "The node would not stop.",
            new TimeoutException("Stop timed out.", new IOException("Connection reset.")));

        AbortedMeasure.Describe(exception).Should().Be(
            "InvalidOperationException: The node would not stop. Inner: TimeoutException: Stop timed out. Inner: IOException: Connection reset.");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Describe_ThrownException_LeavesOutTheStackTrace()
    {
        Exception thrown;
        try
        {
            throw new InvalidOperationException("Thrown.");
        }
        catch (InvalidOperationException exception)
        {
            thrown = exception;
        }

        thrown.StackTrace.Should().NotBeNullOrEmpty();
        AbortedMeasure.Describe(thrown).Should().Be("InvalidOperationException: Thrown.");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Describe_NoException_IsRejected()
    {
        var act = () => AbortedMeasure.Describe(null!);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("exception");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Record_OfAnExceptionQuotingTheConnectionStringsAndPassword_LeavesThemOutOfEveryText()
    {
        // Built as BenchmarkRun builds the record, which needs BELLHOP_BENCHMARK set to construct.
        var settings = Settings();
        var exception = new InvalidOperationException(
            "Could not connect with '" + _postgresConnection + "'.",
            new InvalidOperationException(
                "Redis at " + _redisConnection + " refused AUTH.",
                new UnauthorizedAccessException("password authentication failed: " + _canary)));

        var aborted = SampleResults.Aborted(error: settings.Redact(AbortedMeasure.Describe(exception)));

        aborted.Error.Should().Be(
            "InvalidOperationException: Could not connect with '***'. Inner: InvalidOperationException: Redis at *** refused AUTH. " +
            "Inner: UnauthorizedAccessException: password authentication failed: ***");
        ResultFormat.ToJson(aborted).Should().NotContain(_canary).And.NotContain("bench-db").And.NotContain("bench-redis");
        ResultFormat.ToMarkdown(aborted).Should().NotContain(_canary).And.NotContain("bench-db").And.NotContain("bench-redis");
    }

    private static BenchmarkSettings Settings() =>
        BenchmarkSettings.Read(
            name => name switch
            {
                BenchmarkSettings.ModeVariable => "short",
                BenchmarkSettings.PostgresVariable => _postgresConnection,
                BenchmarkSettings.RedisVariable => _redisConnection,
                _ => null,
            },
            Path.GetTempPath());
}
