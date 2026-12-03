using System.Runtime.InteropServices;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// The machine a measure ran on. Only the reference machine, a GitHub-hosted runner with 2 processors and at most
/// 8 GiB, gives a result; a run anywhere else is indicative.
/// </summary>
public sealed record MachineInfo
{
    public const long ReferenceMemoryBytes = 8L * 1024 * 1024 * 1024;

    public required string Os { get; init; }

    public required string Architecture { get; init; }

    public required int ProcessorCount { get; init; }

    public required string CpuModel { get; init; }

    /// <summary>The memory available to the process, as the GC sees it, which a container limit lowers.</summary>
    public required long AvailableMemoryBytes { get; init; }

    public required string Runtime { get; init; }

    public required bool InContainer { get; init; }

    /// <summary>The descriptive variables that were set (<see cref="BenchmarkSettings.DescriptiveVariables"/>).</summary>
    public required IReadOnlyDictionary<string, string> Environment { get; init; }

    public bool ReferenceMachine =>
        IsReferenceMachine(Environment.TryGetValue("RUNNER_ENVIRONMENT", out var runner) ? runner : null, ProcessorCount, AvailableMemoryBytes);

    /// <summary>Describes the machine this process runs on.</summary>
    public static MachineInfo Current(IReadOnlyDictionary<string, string> descriptive)
    {
        ArgumentNullException.ThrowIfNull(descriptive);
        return new MachineInfo
        {
            Os = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            ProcessorCount = System.Environment.ProcessorCount,
            CpuModel = ReadCpuModel(),
            AvailableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            Runtime = RuntimeInformation.FrameworkDescription,
            InContainer = string.Equals(System.Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase),
            Environment = descriptive,
        };
    }

    public static bool IsReferenceMachine(string? runnerEnvironment, int processorCount, long availableMemoryBytes) =>
        runnerEnvironment == "github-hosted" && processorCount == 2 && availableMemoryBytes <= ReferenceMemoryBytes;

    /// <summary>The first "model name" of /proc/cpuinfo's lines, or null when there is none.</summary>
    public static string? CpuModelFromCpuInfo(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        foreach (var line in lines)
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && line[..colon].Trim() == "model name")
            {
                return line[(colon + 1)..].Trim();
            }
        }

        return null;
    }

    private static string ReadCpuModel()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
        {
            return CpuModelFromCpuInfo(File.ReadLines("/proc/cpuinfo")) ?? "unknown";
        }

        if (OperatingSystem.IsWindows() && System.Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") is { Length: > 0 } identifier)
        {
            return identifier;
        }

        return "unknown";
    }
}
