using System.Globalization;
using System.Runtime.InteropServices;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// The machine a measure ran on. Only the reference machine, a GitHub-hosted runner with 2 processors and a memory
/// limit of at most 8 GiB, gives a result; a run anywhere else is indicative.
/// </summary>
public sealed record MachineInfo
{
    public const long ReferenceMemoryBytes = 8L * 1024 * 1024 * 1024;

    // cgroup v1 reports "no limit" as the largest page-aligned 64-bit count, near 2^63; no real limit comes near 2^62.
    private const long _unlimitedCgroupBytes = 1L << 62;

    public required string Os { get; init; }

    public required string Architecture { get; init; }

    public required int ProcessorCount { get; init; }

    public required string CpuModel { get; init; }

    /// <summary>
    /// The memory the process may use: its container's cgroup limit when one is set, else the machine's physical memory.
    /// The reference rule compares this with <see cref="ReferenceMemoryBytes"/>.
    /// </summary>
    public required long MemoryLimitBytes { get; init; }

    /// <summary>Where <see cref="MemoryLimitBytes"/> was read, such as "cgroup v2 memory.max".</summary>
    public required string MemoryLimitSource { get; init; }

    /// <summary>
    /// The memory the GC may use, which is lower than <see cref="MemoryLimitBytes"/> in a container (75% of the limit
    /// by default), so it cannot tell an 8 GB container from a 10 GB one.
    /// </summary>
    public required long AvailableMemoryBytes { get; init; }

    public required string Runtime { get; init; }

    public required bool InContainer { get; init; }

    /// <summary>The descriptive variables that were set (<see cref="BenchmarkSettings.DescriptiveVariables"/>).</summary>
    public required IReadOnlyDictionary<string, string> Environment { get; init; }

    public bool ReferenceMachine =>
        IsReferenceMachine(Environment.TryGetValue("RUNNER_ENVIRONMENT", out var runner) ? runner : null, ProcessorCount, MemoryLimitBytes);

    /// <summary>Describes the machine this process runs on.</summary>
    public static MachineInfo Current(IReadOnlyDictionary<string, string> descriptive)
    {
        ArgumentNullException.ThrowIfNull(descriptive);
        var gcAvailable = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        var (memoryLimit, memoryLimitSource) = ReadMemoryLimit(gcAvailable);
        return new MachineInfo
        {
            Os = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            ProcessorCount = System.Environment.ProcessorCount,
            CpuModel = ReadCpuModel(),
            MemoryLimitBytes = memoryLimit,
            MemoryLimitSource = memoryLimitSource,
            AvailableMemoryBytes = gcAvailable,
            Runtime = RuntimeInformation.FrameworkDescription,
            InContainer = string.Equals(System.Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase),
            Environment = descriptive,
        };
    }

    public static bool IsReferenceMachine(string? runnerEnvironment, int processorCount, long memoryLimitBytes) =>
        runnerEnvironment == "github-hosted" && processorCount == 2 && memoryLimitBytes <= ReferenceMemoryBytes;

    /// <summary>
    /// The limit in a cgroup memory file's text (v2 memory.max, v1 memory.limit_in_bytes), in bytes; null when the
    /// text sets none: "max", v1's near-2^63 value, or anything that is not a positive whole number.
    /// </summary>
    public static long? CgroupMemoryLimit(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return long.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) && bytes > 0 && bytes < _unlimitedCgroupBytes
            ? bytes
            : null;
    }

    /// <summary>The MemTotal of /proc/meminfo's lines, in bytes, or null when there is none.</summary>
    public static long? PhysicalMemoryFromMemInfo(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        foreach (var line in lines)
        {
            if (!line.StartsWith("MemTotal:", StringComparison.Ordinal))
            {
                continue;
            }

            var value = line["MemTotal:".Length..].Trim();
            var unit = value.EndsWith(" kB", StringComparison.Ordinal);
            return long.TryParse(unit ? value[..^3].TrimEnd() : value, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) && amount > 0
                ? (unit ? amount * 1024 : amount)
                : null;
        }

        return null;
    }

    /// <summary>
    /// The memory limit and where it came from: the cgroup's limit, no higher than physical memory, when one is set;
    /// else physical memory; else, where neither could be read, the GC's figure.
    /// </summary>
    public static (long Bytes, string Source) ChooseMemoryLimit(long? cgroupLimit, string cgroupSource, long? physicalMemory, long gcAvailable)
    {
        ArgumentNullException.ThrowIfNull(cgroupSource);
        return (cgroupLimit, physicalMemory) switch
        {
            ({ } limit, { } physical) when physical < limit => (physical, "physical memory, below the " + cgroupSource + " limit"),
            ({ } limit, _) => (limit, cgroupSource),
            (null, { } physical) => (physical, "physical memory"),
            _ => (gcAvailable, "the GC's available memory"),
        };
    }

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

    private static (long Bytes, string Source) ReadMemoryLimit(long gcAvailable)
    {
        if (!OperatingSystem.IsLinux())
        {
            return ChooseMemoryLimit(null, string.Empty, null, gcAvailable);
        }

        var physical = File.Exists("/proc/meminfo") ? PhysicalMemoryFromMemInfo(File.ReadLines("/proc/meminfo")) : null;
        return File.Exists("/sys/fs/cgroup/memory.max")
            ? ChooseMemoryLimit(CgroupMemoryLimit(File.ReadAllText("/sys/fs/cgroup/memory.max")), "cgroup v2 memory.max", physical, gcAvailable)
            : File.Exists("/sys/fs/cgroup/memory/memory.limit_in_bytes")
                ? ChooseMemoryLimit(
                    CgroupMemoryLimit(File.ReadAllText("/sys/fs/cgroup/memory/memory.limit_in_bytes")), "cgroup v1 memory.limit_in_bytes", physical, gcAvailable)
                : ChooseMemoryLimit(null, string.Empty, physical, gcAvailable);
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
