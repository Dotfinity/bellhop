using System.Globalization;
using System.Text.Json;
using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class ResultFormatTests
{
    private const string Canary = "canary-74";

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToJson_RecordsTheVerdictValueBoundJobsMachineAndServer()
    {
        var result = SampleResults.Result(
            value: 1.25,
            jobs: new JobTally(Enqueued: 10, Executed: 10, Duplicates: 3),
            machine: SampleResults.ReferenceMachine());

        using var json = JsonDocument.Parse(ResultFormat.ToJson(result));
        var root = json.RootElement;

        root.GetProperty("measureId").GetString().Should().Be("NFR-5-postgres-enqueue");
        root.GetProperty("requirement").GetString().Should().Be("NFR-5");
        root.GetProperty("verdict").GetString().Should().Be("Pass");
        root.GetProperty("value").GetDouble().Should().Be(1.25);
        root.GetProperty("unit").GetString().Should().Be("ms");
        root.GetProperty("bound").GetProperty("limit").GetDouble().Should().Be(2);
        root.GetProperty("bound").GetProperty("atLeast").GetBoolean().Should().BeFalse();
        root.GetProperty("bound").GetProperty("text").GetString().Should().Be("< 2 ms");
        root.GetProperty("jobs").GetProperty("enqueued").GetInt32().Should().Be(10);
        root.GetProperty("jobs").GetProperty("executed").GetInt32().Should().Be(10);
        root.GetProperty("jobs").GetProperty("duplicates").GetInt32().Should().Be(3);
        root.GetProperty("distribution").GetProperty("p50").GetDouble().Should().Be(1.25);
        root.GetProperty("warmUp").GetInt32().Should().Be(5);
        root.GetProperty("samples").GetInt32().Should().Be(10);
        root.GetProperty("options").GetProperty("workerConcurrency").GetInt32().Should().Be(4);
        root.GetProperty("machine").GetProperty("referenceMachine").GetBoolean().Should().BeTrue();
        root.GetProperty("machine").GetProperty("processorCount").GetInt32().Should().Be(2);
        root.GetProperty("machine").GetProperty("environment").GetProperty("RUNNER_ENVIRONMENT").GetString().Should().Be("github-hosted");
        root.GetProperty("server").GetProperty("kind").GetString().Should().Be("PostgreSQL");
        root.GetProperty("server").GetProperty("version").GetString().Should().Be("17.2");
        root.GetProperty("server").GetProperty("image").GetString().Should().Be("postgres:17.2");
        root.GetProperty("server").GetProperty("location").GetString().Should().Be("same host");
        root.GetProperty("details").GetProperty("jobs").GetInt32().Should().Be(10);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToJson_IncompleteRunWithNoValue_RecordsTheVerdictAndANullValue()
    {
        var result = SampleResults.Result(value: null, jobs: new JobTally(10, 7, 0)) with { Distribution = null };

        using var json = JsonDocument.Parse(ResultFormat.ToJson(result));
        var root = json.RootElement;

        root.GetProperty("verdict").GetString().Should().Be("Incomplete");
        root.GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("distribution").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("jobs").GetProperty("executed").GetInt32().Should().Be(7);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToJson_KeepsTheBoundsSymbolReadable()
    {
        var json = ResultFormat.ToJson(SampleResults.Result(value: 99.5, bound: Bound.NotBelow(99, "%")));

        json.Should().Contain("≥ 99 %");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(true, "**Pass** on the reference machine: ", "| Machine | reference: ")]
    [InlineData(false, "**Pass** on an indicative machine, not a result: ", "| Machine | indicative: ")]
    public void ToMarkdown_SaysWhetherTheMachineGivesAResult(bool reference, string verdictLine, string machineRow)
    {
        var machine = reference ? SampleResults.ReferenceMachine() : SampleResults.Machine();

        var markdown = ResultFormat.ToMarkdown(SampleResults.Result(value: 1.25, machine: machine));

        markdown.Should().Contain(verdictLine + "p50 enqueue latency 1.25 ms, bound < 2 ms.").And.Contain(machineRow);
        markdown.Should().NotContain(reference ? "indicative" : "reference");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToMarkdown_ReportsTheJobsExecutedOfThoseEnqueuedAndTheDuplicates()
    {
        var markdown = ResultFormat.ToMarkdown(SampleResults.Result(jobs: new JobTally(Enqueued: 10, Executed: 9, Duplicates: 2)));

        markdown.Should().StartWith("### NFR-5-postgres-enqueue: Enqueue latency, PostgreSQL\n\n**Incomplete** on ");
        markdown.Should().Contain("| Jobs | enqueued 10, executed 9, duplicates 2 |\n");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToMarkdown_NothingMeasured_SaysSoRatherThanAValue()
    {
        var result = SampleResults.Result(value: null, server: new ServerInfo("Redis", "7.4.1", Image: null, Location: null)) with { Distribution = null };

        var markdown = ResultFormat.ToMarkdown(result);

        markdown.Should().Contain("p50 enqueue latency n/a ms, bound < 2 ms.");
        markdown.Should().Contain("| Distribution | none |\n");
        markdown.Should().Contain("| Server | Redis 7.4.1, image not given, location not given |\n");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToMarkdown_TableBreakingCharacters_AreEscapedInTheirCell()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal) { ["BELLHOP_BENCH_HOST"] = "vm|2" };
        var details = new Dictionary<string, object>(StringComparer.Ordinal) { ["a|b"] = "line one\nline|two" };

        var markdown = ResultFormat.ToMarkdown(SampleResults.Result(machine: SampleResults.Machine(environment), details: details));

        markdown.Should().Contain("| a\\|b | line one line\\|two |\n");
        markdown.Should().Contain("| Environment | BELLHOP_BENCH_HOST=vm\\|2 |\n");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToMarkdown_UnderACommaDecimalCulture_WritesInvariantNumbers()
    {
        var details = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["ratio"] = 0.12345,
            ["pollMs"] = TimeSpan.FromMilliseconds(1_500.5),
            ["jobs"] = 4_200,
            ["store"] = "PostgreSQL",
        };
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        string markdown;
        try
        {
            markdown = ResultFormat.ToMarkdown(SampleResults.Result(value: 1.25, details: details));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        markdown.Should().Contain("p50 enqueue latency 1.25 ms");
        markdown.Should().Contain("| ratio | 0.123 |\n");
        markdown.Should().Contain("| pollMs | 1500.5 ms |\n");
        markdown.Should().Contain("| jobs | 4200 |\n");
        markdown.Should().Contain("| store | PostgreSQL |\n");
        markdown.Should().Contain("7.0 GiB available");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void FailureMessage_IncompleteRun_SaysItIsNoResultWithTheValueBoundAndJobs()
    {
        var result = SampleResults.Result(value: 1.25, jobs: new JobTally(Enqueued: 10, Executed: 9, Duplicates: 2));

        var message = ResultFormat.FailureMessage(result);

        message.Should().StartWith("NFR-5-postgres-enqueue is incomplete, so it is no result");
        message.Should().Contain("1.25 ms").And.Contain("< 2 ms").And.Contain("9 of 10 enqueued jobs executed").And.Contain("2 duplicates");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-5")]
    public void FailureMessage_FailedRun_SaysItFailedWithTheValueBoundAndJobs()
    {
        var result = SampleResults.Result(value: 2, jobs: new JobTally(Enqueued: 10, Executed: 10, Duplicates: 1));

        var message = ResultFormat.FailureMessage(result);

        message.Should().StartWith("NFR-5-postgres-enqueue failed: ");
        message.Should().Contain("p50 enqueue latency 2 ms").And.Contain("< 2 ms").And.Contain("10 of 10 enqueued jobs executed").And.Contain("1 duplicates");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void FailureMessage_IncompleteRunWithNoValue_SaysThereIsNone()
    {
        var message = ResultFormat.FailureMessage(SampleResults.Result(value: null, jobs: new JobTally(10, 0, 0)));

        message.Should().Contain("is incomplete").And.Contain("n/a ms").And.Contain("0 of 10 enqueued jobs executed");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void FailureMessage_PassedRun_SaysItPassed()
    {
        ResultFormat.FailureMessage(SampleResults.Result(value: 1.25)).Should().StartWith("NFR-5-postgres-enqueue passed: ");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(1.25, 10)]
    [InlineData(2.5, 10)]
    [InlineData(1.25, 9)]
    public void EveryText_OfAResultBuiltFromTheSettings_LeavesOutTheConnectionStrings(double value, int executed)
    {
        var settings = BenchmarkSettings.Read(
            name => name switch
            {
                BenchmarkSettings.ModeVariable => "short",
                BenchmarkSettings.PostgresVariable => "Host=bench-db;Username=bench;Password=" + Canary,
                BenchmarkSettings.RedisVariable => "bench-redis:6379,password=" + Canary,
                "BELLHOP_BENCH_POSTGRES_IMAGE" => "postgres:17.2",
                "BELLHOP_BENCH_SERVER_LOCATION" => "same host",
                "RUNNER_ENVIRONMENT" => "github-hosted",
                _ => null,
            },
            Path.GetTempPath());

        // Built as PostgresScope.Server builds it, which needs a live server to call.
        var server = new ServerInfo(
            "PostgreSQL", "17.2", settings.Describe("BELLHOP_BENCH_POSTGRES_IMAGE"), settings.Describe("BELLHOP_BENCH_SERVER_LOCATION"));
        var result = SampleResults.Result(
            value: value, jobs: new JobTally(10, executed, 0), machine: SampleResults.Machine(settings.Descriptive), server: server);

        ResultFormat.ToJson(result).Should().NotContain(Canary).And.NotContain("bench-db").And.NotContain("bench-redis");
        ResultFormat.ToMarkdown(result).Should().NotContain(Canary).And.NotContain("bench-db").And.NotContain("bench-redis");
        ResultFormat.FailureMessage(result).Should().NotContain(Canary).And.NotContain("bench-db").And.NotContain("bench-redis");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void EveryText_NoResult_IsRejected()
    {
        var json = () => ResultFormat.ToJson((MeasureResult)null!);
        var markdown = () => ResultFormat.ToMarkdown((MeasureResult)null!);
        var message = () => ResultFormat.FailureMessage(null!);

        json.Should().ThrowExactly<ArgumentNullException>();
        markdown.Should().ThrowExactly<ArgumentNullException>();
        message.Should().ThrowExactly<ArgumentNullException>();
    }
}
