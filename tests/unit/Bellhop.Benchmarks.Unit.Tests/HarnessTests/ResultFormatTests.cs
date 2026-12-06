using System.Globalization;
using System.Text.Json;
using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class ResultFormatTests
{
    private const string _canary = "canary-74";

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
                BenchmarkSettings.PostgresVariable => "Host=bench-db;Username=bench;Password=" + _canary,
                BenchmarkSettings.RedisVariable => "bench-redis:6379,password=" + _canary,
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

        ResultFormat.ToJson(result).Should().NotContain(_canary).And.NotContain("bench-db").And.NotContain("bench-redis");
        ResultFormat.ToMarkdown(result).Should().NotContain(_canary).And.NotContain("bench-db").And.NotContain("bench-redis");
        ResultFormat.FailureMessage(result).Should().NotContain(_canary).And.NotContain("bench-db").And.NotContain("bench-redis");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(1.9996, false, 2, "1.9996")]
    [InlineData(2.0004, false, 2, "2.0004")]
    [InlineData(999.9996, true, 1000, "999.9996")]
    [InlineData(1000.0004, true, 1000, "1000.0004")]
    public void Judged_RoundingWouldReadAsTheLimit_IsWrittenInFull(double value, bool atLeast, double limit, string expected)
    {
        ResultFormat.Judged(value, new Bound(limit, "ms", atLeast)).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(2, false, 2, "2")]
    [InlineData(1000, true, 1000, "1000")]
    [InlineData(1.9994, false, 2, "1.999")]
    [InlineData(1.25, false, 2, "1.25")]
    [InlineData(1.23456, false, 2, "1.235")]
    [InlineData(1234.56789, true, 1000, "1234.568")]
    public void Judged_ExactlyTheLimitOrRoundingAwayFromIt_IsRoundedLikeTheOtherNumbers(double value, bool atLeast, double limit, string expected)
    {
        ResultFormat.Judged(value, new Bound(limit, "ms", atLeast)).Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Judged_NoValue_IsNotAvailable()
    {
        ResultFormat.Judged(null, Bound.Below(2, "ms")).Should().Be("n/a");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Judged_NoBound_IsRejected()
    {
        var act = () => ResultFormat.Judged(1, null!);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("bound");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void HeadlineAndMessage_LatencyJustBelowTheBound_ShowTheValueInFullSoThePassDoesNotReadAsTheBound()
    {
        var result = SampleResults.Result(value: 1.9996, bound: Bound.Below(2, "ms"));

        result.Verdict.Should().Be(Verdict.Pass);
        ResultFormat.ToMarkdown(result).Should().Contain(": p50 enqueue latency 1.9996 ms, bound < 2 ms.");
        ResultFormat.FailureMessage(result).Should().Contain("p50 enqueue latency 1.9996 ms, bound < 2 ms;");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void HeadlineAndMessage_ThroughputJustBelowTheBound_ShowTheValueInFullSoTheFailDoesNotReadAsTheBound()
    {
        var result = SampleResults.Result(value: 999.9996, bound: Bound.NotBelow(1000, "jobs/s")) with
        {
            Statistic = "steady throughput",
            Unit = "jobs/s",
        };

        result.Verdict.Should().Be(Verdict.Fail);
        ResultFormat.ToMarkdown(result).Should().Contain("**Fail** on ").And.Contain(": steady throughput 999.9996 jobs/s, bound ≥ 1000 jobs/s.");
        ResultFormat.FailureMessage(result).Should().StartWith("NFR-5-postgres-enqueue failed: steady throughput 999.9996 jobs/s, bound ≥ 1000 jobs/s;");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(true, "**Pass** on the reference machine, short mode, not a result: ")]
    [InlineData(false, "**Pass** on an indicative machine, short mode, not a result: ")]
    public void ToMarkdown_ShortMode_SaysItIsNotAResultEvenOnTheReferenceMachine(bool reference, string expected)
    {
        var machine = reference ? SampleResults.ReferenceMachine() : SampleResults.Machine();
        var result = SampleResults.Result(machine: machine) with { Mode = BenchmarkRun.ShortModeName };

        ResultFormat.ToMarkdown(result).Should().Contain("\n\n" + expected + "p50 enqueue latency 1.25 ms");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(1.25, 10, "passed")]
    [InlineData(2.5, 10, "failed")]
    [InlineData(1.25, 9, "is incomplete")]
    public void FailureMessage_ShortMode_EndsSayingItIsNotAResult(double value, int executed, string verdict)
    {
        var result = SampleResults.Result(value: value, jobs: new JobTally(10, executed, 0), machine: SampleResults.ReferenceMachine()) with
        {
            Mode = BenchmarkRun.ShortModeName,
        };

        var message = ResultFormat.FailureMessage(result);

        message.Should().StartWith("NFR-5-postgres-enqueue " + verdict).And.EndWith(". Short mode, not a result.");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void HeadlineAndMessage_FullMode_DoNotMentionShortMode()
    {
        var result = SampleResults.Result(machine: SampleResults.ReferenceMachine());

        ResultFormat.ToMarkdown(result).Should().NotContain("short mode");
        ResultFormat.FailureMessage(result).Should().NotContain("Short mode");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(1.25, "**Pass**")]
    [InlineData(2.5, "**Fail**")]
    public void ToMarkdown_DuplicateExecutions_AreNamedInTheHeadlineWithoutChangingTheVerdict(double value, string verdict)
    {
        var result = SampleResults.Result(value: value, jobs: new JobTally(Enqueued: 10, Executed: 10, Duplicates: 3));

        var headline = Headline(ResultFormat.ToMarkdown(result));

        headline.Should().StartWith(verdict).And.EndWith(", bound < 2 ms; 3 duplicate executions.");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToMarkdown_NoDuplicateExecutions_SaysNothingOfThemInTheHeadline()
    {
        var headline = Headline(ResultFormat.ToMarkdown(SampleResults.Result(jobs: new JobTally(10, 10, 0))));

        headline.Should().NotContain("duplicate");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToMarkdown_CarriageReturnsInACell_AreEscapedSoTheRowHoldsTogether()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal) { ["BELLHOP_BENCH_HOST"] = "vm\rone" };
        var details = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["crlf"] = "line one\r\nline two",
            ["cr"] = "line one\rline two",
            ["a\r\nkey"] = "value",
        };

        var markdown = ResultFormat.ToMarkdown(SampleResults.Result(machine: SampleResults.Machine(environment), details: details));

        markdown.Should().NotContain("\r");
        markdown.Should().Contain("| crlf | line one line two |\n");
        markdown.Should().Contain("| cr | line one line two |\n");
        markdown.Should().Contain("| a key | value |\n");
        markdown.Should().Contain("| Environment | BELLHOP_BENCH_HOST=vm one |\n");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void HeadlineAndMessage_ClockDisagreement_GiveItAsTheReasonForNoValue()
    {
        var reason = new ClockOffset(TimeSpan.FromMilliseconds(12.5), TimeSpan.FromMilliseconds(1)).Disagreement!;
        var result = SampleResults.Result(value: null) with { NoValueReason = reason };

        result.Verdict.Should().Be(Verdict.Incomplete);
        Headline(ResultFormat.ToMarkdown(result)).Should().EndWith(", bound < 2 ms. No value: " + reason + ".");
        ResultFormat.FailureMessage(result).Should().StartWith("NFR-5-postgres-enqueue is incomplete, so it is no result: " + reason + " (p50 enqueue latency n/a ms");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void HeadlineAndMessage_LateScheduling_GiveItAsTheReasonForNoValue()
    {
        var reason = ScheduleLeads.LateScheduling([TimeSpan.FromMilliseconds(5), TimeSpan.Zero], warmUp: 0)!;
        var result = SampleResults.Result(value: null) with { NoValueReason = reason };

        Headline(ResultFormat.ToMarkdown(result)).Should().EndWith(" No value: " + reason + ".");
        ResultFormat.FailureMessage(result).Should().Contain("so it is no result: " + reason + " (");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void FailureMessage_NoValueReasonAndMissingJobs_GivesBothReasons()
    {
        var reason = ScheduleLeads.LateScheduling([TimeSpan.Zero], warmUp: 0)!;
        var result = SampleResults.Result(value: null, jobs: new JobTally(10, 9, 0)) with { NoValueReason = reason };

        ResultFormat.FailureMessage(result).Should().Contain("so it is no result: not every enqueued job ran; " + reason + " (");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void FailureMessage_NothingMeasuredWithNoReason_SaysNothingWasMeasured()
    {
        var result = SampleResults.Result(value: null);

        ResultFormat.FailureMessage(result).Should().Contain("so it is no result: nothing was measured (");
        Headline(ResultFormat.ToMarkdown(result)).Should().NotContain("No value:");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToMarkdown_MachineRow_GivesTheMemoryLimitAndWhereItWasRead()
    {
        var machine = SampleResults.Machine(memoryLimitBytes: 8 * SampleResults.GiB, availableMemoryBytes: 6 * SampleResults.GiB) with
        {
            MemoryLimitSource = "cgroup v2 memory.max",
        };

        var markdown = ResultFormat.ToMarkdown(SampleResults.Result(machine: machine));

        markdown.Should().Contain(", 8.0 GiB memory limit (cgroup v2 memory.max), 6.0 GiB available to the GC, ");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToJson_RecordsTheMemoryLimitAndItsSource()
    {
        var machine = SampleResults.Machine(memoryLimitBytes: 8 * SampleResults.GiB) with { MemoryLimitSource = "cgroup v2 memory.max" };

        using var json = JsonDocument.Parse(ResultFormat.ToJson(SampleResults.Result(machine: machine)));
        var recorded = json.RootElement.GetProperty("machine");

        recorded.GetProperty("memoryLimitBytes").GetInt64().Should().Be(8 * SampleResults.GiB);
        recorded.GetProperty("memoryLimitSource").GetString().Should().Be("cgroup v2 memory.max");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(null, "worker concurrency the node default")]
    [InlineData(4, "worker concurrency 4")]
    public void ToMarkdown_OptionsRow_NamesTheNodeDefaultConcurrencyRatherThanRestatingIt(int? concurrency, string expected)
    {
        const string store = "PostgreSQL, UsePostgres with LISTEN/NOTIFY";
        var result = SampleResults.Result() with { Options = new RunOptions(TimeSpan.FromMilliseconds(250), concurrency, store) };

        ResultFormat.ToMarkdown(result).Should().Contain($"| Options | PollInterval 250 ms, {expected}, store {store} |\n");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToJson_NodeDefaultConcurrency_IsNull()
    {
        var result = SampleResults.Result() with { Options = new RunOptions(TimeSpan.FromSeconds(1), WorkerConcurrency: null, "Redis") };

        using var json = JsonDocument.Parse(ResultFormat.ToJson(result));

        json.RootElement.GetProperty("options").GetProperty("workerConcurrency").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToMarkdown_AbortedMeasure_IsIncompleteAndNoResultWithTheErrorOnOneLine()
    {
        var aborted = SampleResults.Aborted(error: "TimeoutException: the probe\r\ntimed out\nInner: IOException: reset");

        var markdown = ResultFormat.ToMarkdown(aborted);

        markdown.Should().StartWith(
            "### NFR-5-postgres-enqueue: Enqueue latency, PostgreSQL\n\n" +
            "**Incomplete** on an indicative machine, not a result: the measure stopped before it had a value, so it is no result. " +
            "TimeoutException: the probe timed out Inner: IOException: reset\n\n");
        markdown.Should().Contain("| Requirement | NFR-5 |\n").And.Contain("| Mode | full |\n").And.Contain("| Machine | indicative: ");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToMarkdown_AbortedMeasureInShortModeOnTheReferenceMachine_SaysItIsNotAResult()
    {
        var aborted = SampleResults.Aborted(machine: SampleResults.ReferenceMachine()) with { Mode = BenchmarkRun.ShortModeName };

        ResultFormat.ToMarkdown(aborted).Should().Contain("**Incomplete** on the reference machine, short mode, not a result: ");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void AbortedMeasure_ServerKnown_IsRecorded()
    {
        var aborted = SampleResults.Aborted(server: new ServerInfo("PostgreSQL", "17.2", "postgres:17.2", "same host"));

        using var json = JsonDocument.Parse(ResultFormat.ToJson(aborted));

        ResultFormat.ToMarkdown(aborted).Should().Contain("| Server | PostgreSQL 17.2, image postgres:17.2, location same host |\n");
        json.RootElement.GetProperty("server").GetProperty("kind").GetString().Should().Be("PostgreSQL");
        json.RootElement.GetProperty("server").GetProperty("version").GetString().Should().Be("17.2");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void AbortedMeasure_ServerNotReached_SaysSo()
    {
        var aborted = SampleResults.Aborted(server: null);

        using var json = JsonDocument.Parse(ResultFormat.ToJson(aborted));

        ResultFormat.ToMarkdown(aborted).Should().Contain("| Server | not reached |\n");
        json.RootElement.GetProperty("server").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToJson_AbortedMeasure_RecordsAnIncompleteVerdictTheErrorAndTheMachine()
    {
        var aborted = SampleResults.Aborted(error: "OperationCanceledException: The operation was canceled.");

        using var json = JsonDocument.Parse(ResultFormat.ToJson(aborted));
        var root = json.RootElement;

        root.GetProperty("verdict").GetString().Should().Be("Incomplete");
        root.GetProperty("measureId").GetString().Should().Be("NFR-5-postgres-enqueue");
        root.GetProperty("requirement").GetString().Should().Be("NFR-5");
        root.GetProperty("mode").GetString().Should().Be("full");
        root.GetProperty("error").GetString().Should().Be("OperationCanceledException: The operation was canceled.");
        root.GetProperty("machine").GetProperty("processorCount").GetInt32().Should().Be(2);
        root.TryGetProperty("value", out _).Should().BeFalse("an aborted measure has no value to record");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void AbortedMeasureTexts_NoRecord_AreRejected()
    {
        var json = () => ResultFormat.ToJson((AbortedMeasure)null!);
        var markdown = () => ResultFormat.ToMarkdown((AbortedMeasure)null!);

        json.Should().ThrowExactly<ArgumentNullException>();
        markdown.Should().ThrowExactly<ArgumentNullException>();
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

    private static string Headline(string markdown) => markdown.Split("\n\n")[1];
}
