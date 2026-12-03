using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

/// <summary>Results and machines for the harness's own tests, with every field set and any of them overridable.</summary>
internal static class SampleResults
{
    public const long GiB = 1024L * 1024 * 1024;

    public static readonly DateTimeOffset StartedAt = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    public static MachineInfo Machine(
        IReadOnlyDictionary<string, string>? environment = null, int processorCount = 2, long availableMemoryBytes = 7 * GiB, long memoryLimitBytes = 7 * GiB) =>
        new()
        {
            Os = "Ubuntu 24.04.1 LTS",
            Architecture = "X64",
            ProcessorCount = processorCount,
            CpuModel = "AMD EPYC 7763 64-Core Processor",
            MemoryLimitBytes = memoryLimitBytes,
            MemoryLimitSource = "physical memory",
            AvailableMemoryBytes = availableMemoryBytes,
            Runtime = ".NET 10.0.0",
            InContainer = false,
            Environment = environment ?? new Dictionary<string, string>(StringComparer.Ordinal),
        };

    public static MachineInfo ReferenceMachine() =>
        Machine(new Dictionary<string, string>(StringComparer.Ordinal) { ["RUNNER_ENVIRONMENT"] = "github-hosted" });

    public static MeasureResult Result(
        double? value = 1.25,
        Bound? bound = null,
        JobTally? jobs = null,
        MachineInfo? machine = null,
        ServerInfo? server = null,
        Distribution? distribution = null,
        IReadOnlyDictionary<string, object>? details = null) =>
        new()
        {
            MeasureId = "NFR-5-postgres-enqueue",
            Requirement = "NFR-5",
            Title = "Enqueue latency, PostgreSQL",
            Mode = BenchmarkRun.FullModeName,
            StartedAt = StartedAt,
            EndedAt = StartedAt.AddMinutes(2),
            Statistic = "p50 enqueue latency",
            Value = value,
            Unit = "ms",
            Bound = bound ?? Bound.Below(2, "ms"),
            Distribution = distribution ?? Distribution.Of([1.0, 1.25, 1.5]),
            DistributionUnit = "ms",
            Jobs = jobs ?? new JobTally(Enqueued: 10, Executed: 10, Duplicates: 0),
            WarmUp = 5,
            Samples = 10,
            Options = new RunOptions(TimeSpan.FromSeconds(1), WorkerConcurrency: 4, "PostgreSQL, UsePostgres with LISTEN/NOTIFY"),
            Details = details ?? new Dictionary<string, object>(StringComparer.Ordinal) { ["jobs"] = 10 },
            Machine = machine ?? Machine(),
            Server = server ?? new ServerInfo("PostgreSQL", "17.2", "postgres:17.2", "same host"),
        };

    /// <summary>The record of a measure that threw, with no server unless one is given.</summary>
    public static AbortedMeasure Aborted(
        string error = "InvalidOperationException: The node ran no probe job within 60 s.",
        MachineInfo? machine = null,
        ServerInfo? server = null) =>
        new()
        {
            MeasureId = "NFR-5-postgres-enqueue",
            Requirement = "NFR-5",
            Title = "Enqueue latency, PostgreSQL",
            Mode = BenchmarkRun.FullModeName,
            StartedAt = StartedAt,
            EndedAt = StartedAt.AddMinutes(1),
            Error = error,
            Machine = machine ?? Machine(),
            Server = server,
        };
}
