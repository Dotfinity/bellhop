namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// One measure's run: its settings and sizes, the clock it reads, and the end that writes its result files before it
/// asserts the verdict, or an incomplete record when the measure throws.
/// </summary>
public sealed class BenchmarkRun
{
    /// <summary>The <see cref="MeasureResult.Mode"/> of a run in <see cref="BenchmarkMode.Short"/>, which is never a result.</summary>
    public const string ShortModeName = "short";

    public const string FullModeName = "full";

    private ServerInfo? _server;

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
                "dotnet test --project tests/e2e/Bellhop.Benchmarks.E2E.Tests -c Release.");
        }

        return new BenchmarkRun(settings, Time.GetUtcNow());
    }

    /// <summary>
    /// Writes a cleanup step's failure to the test output instead of throwing it, which would replace the measure's
    /// own exception or fail a run that has its result. The store clients' messages carry no connection string.
    /// </summary>
    public static void ReportCleanupFailure(string what, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(what);
        ArgumentNullException.ThrowIfNull(exception);
        TestContext.Current.TestOutputHelper?.WriteLine($"{what}: {AbortedMeasure.Describe(exception)}");
    }

    /// <summary>Notes the server the measure runs against, for the record of a run that throws; returns it.</summary>
    public ServerInfo UsingServer(ServerInfo server)
    {
        ArgumentNullException.ThrowIfNull(server);
        _server = server;
        return server;
    }

    /// <summary>
    /// Runs the measure and completes the run with its result. When the measure throws, as a probe that times out or a
    /// cancelled run does, it writes an incomplete record under <paramref name="name"/> first and then rethrows, so
    /// every measure that ran leaves a record.
    /// </summary>
    public async Task RunAsync(MeasureName name, Func<Task<MeasureResult>> measure)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(measure);
        MeasureResult result;
        try
        {
            result = await measure();
        }
        catch (Exception exception)
        {
            await WriteAbortedAsync(name, exception);
            throw;
        }

        await CompleteAsync(result, Ct);
    }

    /// <summary>
    /// Writes the result's JSON and Markdown files and its summary to the test output, then fails the test unless the
    /// verdict is Pass.
    /// </summary>
    private async Task CompleteAsync(MeasureResult result, CancellationToken ct)
    {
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

    private async Task WriteAbortedAsync(MeasureName name, Exception exception)
    {
        var aborted = new AbortedMeasure
        {
            MeasureId = name.MeasureId,
            Requirement = name.Requirement,
            Title = name.Title,
            Mode = ModeName,
            StartedAt = StartedAt,
            EndedAt = Time.GetUtcNow(),
            Error = Settings.Redact(AbortedMeasure.Describe(exception)),
            Machine = Machine,
            Server = _server,
        };
        var markdown = ResultFormat.ToMarkdown(aborted);
        TestContext.Current.TestOutputHelper?.WriteLine(markdown);
        try
        {
            // Not on the test's token, which may be the cancellation this record reports.
            Directory.CreateDirectory(Settings.ResultsDirectory);
            await File.WriteAllTextAsync(Path.Combine(Settings.ResultsDirectory, name.MeasureId + ".json"), ResultFormat.ToJson(aborted), CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(Settings.ResultsDirectory, name.MeasureId + ".md"), markdown, CancellationToken.None);
        }
        catch (Exception writeFailure) when (writeFailure is IOException or UnauthorizedAccessException)
        {
            // The measure's own exception is the one to report; the summary lists the measure as having no result.
            TestContext.Current.TestOutputHelper?.WriteLine($"The incomplete record of {name.MeasureId} could not be written: {writeFailure.Message}");
        }
    }
}
