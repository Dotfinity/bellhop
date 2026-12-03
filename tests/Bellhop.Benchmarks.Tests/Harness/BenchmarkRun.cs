namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// One measure's run: its settings and sizes, the clock it reads, and the end that writes its result files before it
/// asserts the verdict.
/// </summary>
public sealed class BenchmarkRun
{
    /// <summary>The <see cref="MeasureResult.Mode"/> of a run in <see cref="BenchmarkMode.Short"/>, which is never a result.</summary>
    public const string ShortModeName = "short";

    public const string FullModeName = "full";

    private BenchmarkRun(BenchmarkSettings settings, DateTimeOffset startedAt)
    {
        Settings = settings;
        Sizes = MeasureSizes.For(settings.Mode);
        StartedAt = startedAt;
        Machine = MachineInfo.Current(settings.Descriptive);
    }

    /// <summary>The measures run on the real clock, as an application does.</summary>
    public static TimeProvider Time => TimeProvider.System;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public BenchmarkSettings Settings { get; }

    public MeasureSizes Sizes { get; }

    public DateTimeOffset StartedAt { get; }

    public MachineInfo Machine { get; }

    public string ModeName => Settings.Mode == BenchmarkMode.Full ? FullModeName : ShortModeName;

    /// <summary>
    /// Reads the settings and starts the run; skips the calling test while <see cref="BenchmarkSettings.ModeVariable"/>
    /// is unset, and fails it when the variable holds anything but short or full.
    /// </summary>
    public static BenchmarkRun Begin()
    {
        var settings = BenchmarkSettings.Read(Environment.GetEnvironmentVariable, Directory.GetCurrentDirectory());
        if (settings.Mode == BenchmarkMode.Off)
        {
            Assert.Skip(
                $"The benchmarks run against real servers, so they are opt-in. Run eng/benchmark.sh, or set " +
                $"{BenchmarkSettings.ModeVariable}=short|full with {BenchmarkSettings.PostgresVariable} (an Npgsql connection string) " +
                $"and {BenchmarkSettings.RedisVariable} (a StackExchange.Redis connection string), then " +
                "dotnet test --project tests/Bellhop.Benchmarks.Tests -c Release.");
        }

        return new BenchmarkRun(settings, Time.GetUtcNow());
    }

    /// <summary>
    /// Writes the result's JSON and Markdown files and its summary to the test output, then fails the test unless the
    /// verdict is Pass.
    /// </summary>
    public async Task CompleteAsync(MeasureResult result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        var markdown = ResultFormat.ToMarkdown(result);
        Directory.CreateDirectory(Settings.ResultsDirectory);
        await File.WriteAllTextAsync(Path.Combine(Settings.ResultsDirectory, result.MeasureId + ".json"), ResultFormat.ToJson(result), ct);
        await File.WriteAllTextAsync(Path.Combine(Settings.ResultsDirectory, result.MeasureId + ".md"), markdown, ct);
        TestContext.Current.TestOutputHelper?.WriteLine(markdown);

        if (result.Verdict != Verdict.Pass)
        {
            Assert.Fail(ResultFormat.FailureMessage(result));
        }
    }
}
