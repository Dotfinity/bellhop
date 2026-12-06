using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class BenchmarkSettingsTests
{
    private const string _canary = "canary-74";
    private const string _postgresConnection = "Host=bench-db;Username=bench;Password=" + _canary;
    private const string _redisConnection = "bench-redis:6379,password=" + _canary;

    private static readonly string _currentDirectory = Path.Combine(Path.GetTempPath(), "bellhop-bench-cwd");

    public static TheoryData<string> DescriptiveVariableNames => [.. BenchmarkSettings.DescriptiveVariables];

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(null, BenchmarkMode.Off)]
    [InlineData("", BenchmarkMode.Off)]
    [InlineData("   ", BenchmarkMode.Off)]
    [InlineData("short", BenchmarkMode.Short)]
    [InlineData("full", BenchmarkMode.Full)]
    [InlineData(" short ", BenchmarkMode.Short)]
    [InlineData("full\n", BenchmarkMode.Full)]
    public void ParseMode_UnsetBlankShortOrFull_GivesTheMode(string? value, BenchmarkMode expected)
    {
        BenchmarkSettings.ParseMode(value).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData("Short")]
    [InlineData("FULL")]
    [InlineData("off")]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("short,full")]
    public void ParseMode_AnyOtherValue_IsRejectedNamingTheVariableAndTheValue(string value)
    {
        var act = () => BenchmarkSettings.ParseMode(value);

        act.Should().ThrowExactly<InvalidOperationException>()
            .Which.Message.Should().Contain(BenchmarkSettings.ModeVariable).And.Contain($"\"{value}\"");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Read_NothingSet_IsOffWithTheDefaultResultsDirectoryAndNoDescription()
    {
        var settings = Read([]);

        settings.Mode.Should().Be(BenchmarkMode.Off);
        settings.ResultsDirectory.Should().Be(Path.Combine(_currentDirectory, BenchmarkSettings.DefaultResultsDirectory));
        settings.Descriptive.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Read_BadMode_IsRejectedNamingTheVariable()
    {
        var act = () => Read(new() { [BenchmarkSettings.ModeVariable] = "fast" });

        act.Should().ThrowExactly<InvalidOperationException>().WithMessage($"*{BenchmarkSettings.ModeVariable}*");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData("short", BenchmarkMode.Short)]
    [InlineData("full", BenchmarkMode.Full)]
    public void Read_ModeSet_ReadsIt(string value, BenchmarkMode expected)
    {
        Read(new() { [BenchmarkSettings.ModeVariable] = value }).Mode.Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData("")]
    [InlineData("  ")]
    public void Read_BlankResultsVariable_UsesTheDefaultDirectory(string value)
    {
        var settings = Read(new() { [BenchmarkSettings.ResultsVariable] = value });

        settings.ResultsDirectory.Should().Be(Path.Combine(_currentDirectory, BenchmarkSettings.DefaultResultsDirectory));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Read_ResultsVariableSet_UsesItAsGiven()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bench-out");

        Read(new() { [BenchmarkSettings.ResultsVariable] = directory }).ResultsDirectory.Should().Be(directory);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [MemberData(nameof(DescriptiveVariableNames))]
    public void Read_DescriptiveVariableSet_RecordsItVerbatim(string name)
    {
        var settings = Read(new() { [name] = " value of " + name });

        settings.Descriptive.Should().Equal(new Dictionary<string, string> { [name] = " value of " + name });
        settings.Describe(name).Should().Be(" value of " + name);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Read_DescriptiveVariables_RecordsOnlyThoseSetAndNoOtherVariable()
    {
        var settings = Read(new()
        {
            ["BELLHOP_BENCH_HOST"] = "ci runner",
            ["BELLHOP_BENCH_COMMIT"] = "",
            ["RUNNER_ENVIRONMENT"] = "github-hosted",
            ["HOME"] = "/home/runner",
            [BenchmarkSettings.ModeVariable] = "short",
            [BenchmarkSettings.PostgresVariable] = _postgresConnection,
            [BenchmarkSettings.RedisVariable] = _redisConnection,
            [BenchmarkSettings.ResultsVariable] = "out",
        });

        settings.Descriptive.Should().Equal(new Dictionary<string, string>
        {
            ["BELLHOP_BENCH_HOST"] = "ci runner",
            ["RUNNER_ENVIRONMENT"] = "github-hosted",
        });
        settings.Describe("BELLHOP_BENCH_COMMIT").Should().BeNull();
        settings.Describe(BenchmarkSettings.PostgresVariable).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Read_DescriptiveVariables_AreKeptInOrdinalOrder()
    {
        var settings = Read(BenchmarkSettings.DescriptiveVariables.Reverse().ToDictionary(name => name, string? (name) => name.ToLowerInvariant()));

        settings.Descriptive.Keys.Should().Equal(BenchmarkSettings.DescriptiveVariables.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void RequireServers_BothSet_GiveTheirConnectionStrings()
    {
        var settings = Read(new()
        {
            [BenchmarkSettings.PostgresVariable] = _postgresConnection,
            [BenchmarkSettings.RedisVariable] = _redisConnection,
        });

        settings.RequirePostgres().Should().Be(_postgresConnection);
        settings.RequireRedis().Should().Be(_redisConnection);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void RequirePostgres_Unset_IsRejectedNamingTheVariableAndNotTheOtherConnectionString(string? value)
    {
        var settings = Read(new()
        {
            [BenchmarkSettings.PostgresVariable] = value,
            [BenchmarkSettings.RedisVariable] = _redisConnection,
        });

        var act = settings.RequirePostgres;

        var message = act.Should().ThrowExactly<InvalidOperationException>().Which.Message;
        message.Should().Contain(BenchmarkSettings.PostgresVariable).And.NotContain(_canary).And.NotContain(_redisConnection);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void RequireRedis_Unset_IsRejectedNamingTheVariableAndNotTheOtherConnectionString(string? value)
    {
        var settings = Read(new()
        {
            [BenchmarkSettings.PostgresVariable] = _postgresConnection,
            [BenchmarkSettings.RedisVariable] = value,
        });

        var act = settings.RequireRedis;

        var message = act.Should().ThrowExactly<InvalidOperationException>().Which.Message;
        message.Should().Contain(BenchmarkSettings.RedisVariable).And.NotContain(_canary).And.NotContain(_postgresConnection);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ToString_DoesNotPrintTheConnectionStrings()
    {
        var settings = Read(new()
        {
            [BenchmarkSettings.PostgresVariable] = _postgresConnection,
            [BenchmarkSettings.RedisVariable] = _redisConnection,
        });

#pragma warning disable MA0150 // The check holds for whatever ToString the settings have.
        settings.ToString().Should().NotContain(_canary);
#pragma warning restore MA0150
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData("Failed to connect with " + _postgresConnection + ".", "Failed to connect with ***.")]
    [InlineData("Failed to connect with " + _redisConnection + ".", "Failed to connect with ***.")]
    [InlineData("password authentication failed: " + _canary, "password authentication failed: ***")]
    [InlineData("Username=bench;Host=bench-db;Password=" + _canary, "Username=bench;Host=bench-db;Password=***")]
    [InlineData(_canary + " and " + _canary, "*** and ***")]
    public void Redact_ConnectionStringOrPasswordInTheText_IsReplaced(string text, string expected)
    {
        var settings = Read(new()
        {
            [BenchmarkSettings.PostgresVariable] = _postgresConnection,
            [BenchmarkSettings.RedisVariable] = _redisConnection,
        });

        settings.Redact(text).Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Redact_EachServersPassword_IsReplacedOnItsOwn()
    {
        var settings = Read(new()
        {
            [BenchmarkSettings.PostgresVariable] = "Host=bench-db;Username=bench;Password=pg-secret",
            [BenchmarkSettings.RedisVariable] = "bench-redis:6379,password=redis-secret",
        });

        settings.Redact("pg-secret, then redis-secret").Should().Be("***, then ***");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Redact_NoSecretInTheText_LeavesItAsItIs()
    {
        var settings = Read(new()
        {
            [BenchmarkSettings.PostgresVariable] = _postgresConnection,
            [BenchmarkSettings.RedisVariable] = _redisConnection,
        });

        settings.Redact("Timed out after 60 s.").Should().Be("Timed out after 60 s.");
        settings.Redact(string.Empty).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Redact_NoServersSet_LeavesTheTextAsItIs()
    {
        var settings = Read([]);

        settings.Redact("Password=" + _canary).Should().Be("Password=" + _canary);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Redact_UnparseableConnectionString_IsStillReplacedWhole()
    {
        const string unparseable = "Host=bench-db;Not A Keyword=1;Password=" + _canary;
        var settings = Read(new() { [BenchmarkSettings.PostgresVariable] = unparseable });

        settings.Redact("Bad connection string: " + unparseable).Should().Be("Bad connection string: ***");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Redact_NoText_IsRejected()
    {
        var act = () => Read([]).Redact(null!);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("text");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Read_NullArguments_AreRejected()
    {
        var noVariables = () => BenchmarkSettings.Read(null!, _currentDirectory);
        var noDirectory = () => BenchmarkSettings.Read(_ => null, null!);

        noVariables.Should().ThrowExactly<ArgumentNullException>().WithParameterName("variable");
        noDirectory.Should().ThrowExactly<ArgumentNullException>().WithParameterName("currentDirectory");
    }

    private static BenchmarkSettings Read(Dictionary<string, string?> variables) =>
        BenchmarkSettings.Read(name => variables.GetValueOrDefault(name), _currentDirectory);
}
