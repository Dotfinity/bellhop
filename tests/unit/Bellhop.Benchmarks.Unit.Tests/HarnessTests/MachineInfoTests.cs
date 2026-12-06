using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class MachineInfoTests
{
    private const long _giB = SampleResults.GiB;

    private const string _typicalCpuInfo = """
        processor	: 0
        vendor_id	: AuthenticAMD
        cpu family	: 25
        model		: 1
        model name	: AMD EPYC 7763 64-Core Processor
        stepping	: 1
        cpu MHz		: 3243.613

        processor	: 1
        vendor_id	: AuthenticAMD
        model		: 1
        model name	: AMD EPYC 9V74 80-Core Processor
        """;

    private const string _typicalMemInfo = """
        MemTotal:       16365432 kB
        MemFree:         9876543 kB
        MemAvailable:   12345678 kB
        """;

    private const string _armCpuInfo = """
        processor	: 0
        BogoMIPS	: 50.00
        Features	: fp asimd evtstrm aes pmull sha1 sha2 crc32
        CPU implementer	: 0x41
        CPU part	: 0xd0c
        """;

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData("github-hosted", 2, 7 * _giB, true)]
    [InlineData("github-hosted", 2, 8 * _giB, true)]
    [InlineData("github-hosted", 2, (8 * _giB) + 1, false)]
    [InlineData("github-hosted", 4, 7 * _giB, false)]
    [InlineData("github-hosted", 1, 7 * _giB, false)]
    [InlineData("self-hosted", 2, 7 * _giB, false)]
    [InlineData("GitHub-Hosted", 2, 7 * _giB, false)]
    [InlineData("", 2, 7 * _giB, false)]
    [InlineData(null, 2, 7 * _giB, false)]
    public void IsReferenceMachine_HoldsOnlyForAGithubHostedRunnerWith2ProcessorsAndAtMost8GiB(
        string? runnerEnvironment, int processorCount, long memoryLimitBytes, bool expected)
    {
        MachineInfo.IsReferenceMachine(runnerEnvironment, processorCount, memoryLimitBytes).Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ReferenceMachine_ReadsTheRunnerEnvironmentFromTheRecordedVariables()
    {
        SampleResults.ReferenceMachine().ReferenceMachine.Should().BeTrue();
        SampleResults.Machine().ReferenceMachine.Should().BeFalse("no RUNNER_ENVIRONMENT was recorded");
        (SampleResults.ReferenceMachine() with { ProcessorCount = 4 }).ReferenceMachine.Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(6 * _giB, 8 * _giB, true)]
    [InlineData(6 * _giB, (8 * _giB) + 1, false)]
    [InlineData(6 * _giB, 10 * _giB, false)]
    [InlineData(9 * _giB, 8 * _giB, true)]
    public void ReferenceMachine_IsJudgedOnTheMemoryLimitNotTheGcsShare(long availableMemoryBytes, long memoryLimitBytes, bool expected)
    {
        // A 10 GiB container leaves the GC 7.5 GiB by default, which alone would pass for a reference runner.
        var machine = SampleResults.ReferenceMachine() with { AvailableMemoryBytes = availableMemoryBytes, MemoryLimitBytes = memoryLimitBytes };

        machine.ReferenceMachine.Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData("8589934592", 8 * _giB)]
    [InlineData("8589934592\n", 8 * _giB)]
    [InlineData("  8589934592  ", 8 * _giB)]
    [InlineData("1", 1L)]
    [InlineData("4611686018427387903", (1L << 62) - 1)]
    public void CgroupMemoryLimit_PositiveWholeNumber_IsTheLimitInBytes(string text, long expected)
    {
        MachineInfo.CgroupMemoryLimit(text).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData("max")]
    [InlineData("max\n")]
    [InlineData("9223372036854771712")]
    [InlineData("9223372036854775807")]
    [InlineData("4611686018427387904")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("-8589934592")]
    [InlineData("+8589934592")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("8G")]
    [InlineData("8.5e9")]
    [InlineData("8 589 934 592")]
    [InlineData("8,589,934,592")]
    [InlineData("99999999999999999999")]
    [InlineData("garbage")]
    public void CgroupMemoryLimit_NoLimitOrNotAPositiveWholeNumber_IsNull(string text)
    {
        MachineInfo.CgroupMemoryLimit(text).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void CgroupMemoryLimit_NoText_IsRejected()
    {
        var act = () => MachineInfo.CgroupMemoryLimit(null!);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("text");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void PhysicalMemoryFromMemInfo_KilobytesLine_IsTheTotalInBytes()
    {
        MachineInfo.PhysicalMemoryFromMemInfo(Lines(_typicalMemInfo)).Should().Be(16_365_432L * 1024);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData("MemTotal:       8388608 kB", 8 * _giB)]
    [InlineData("MemTotal:8388608 kB", 8 * _giB)]
    [InlineData("MemTotal:       8388608   kB", 8 * _giB)]
    [InlineData("MemTotal:       8589934592", 8 * _giB)]
    public void PhysicalMemoryFromMemInfo_MemTotalWithOrWithoutTheUnit_IsTheTotalInBytes(string line, long expected)
    {
        MachineInfo.PhysicalMemoryFromMemInfo(["MemFree:         1024 kB", line]).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData("MemTotal:       0 kB")]
    [InlineData("MemTotal:       -1 kB")]
    [InlineData("MemTotal:       lots kB")]
    [InlineData("MemTotal:       8388608 MB")]
    [InlineData("MemTotal:")]
    public void PhysicalMemoryFromMemInfo_MemTotalNotAPositiveAmount_IsNull(string line)
    {
        MachineInfo.PhysicalMemoryFromMemInfo([line]).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void PhysicalMemoryFromMemInfo_NoMemTotalLine_IsNull()
    {
        MachineInfo.PhysicalMemoryFromMemInfo(["MemFree:         1024 kB", "MemAvailable:    2048 kB", " MemTotal: 4 kB"]).Should().BeNull();
        MachineInfo.PhysicalMemoryFromMemInfo([]).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void PhysicalMemoryFromMemInfo_NoLines_IsRejected()
    {
        var act = () => MachineInfo.PhysicalMemoryFromMemInfo(null!);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("lines");
    }

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData(8 * _giB, 16 * _giB, 8 * _giB, "cgroup v2 memory.max")]
    [InlineData(8 * _giB, 8 * _giB, 8 * _giB, "cgroup v2 memory.max")]
    [InlineData(16 * _giB, 8 * _giB, 8 * _giB, "physical memory, below the cgroup v2 memory.max limit")]
    public void ChooseMemoryLimit_CgroupLimitSet_IsTheLowerOfItAndPhysicalMemory(long cgroupLimit, long physical, long expectedBytes, string expectedSource)
    {
        MachineInfo.ChooseMemoryLimit(cgroupLimit, "cgroup v2 memory.max", physical, gcAvailable: 3 * _giB)
            .Should().Be((expectedBytes, expectedSource));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ChooseMemoryLimit_CgroupLimitButNoPhysicalMemory_IsTheCgroupLimit()
    {
        MachineInfo.ChooseMemoryLimit(8 * _giB, "cgroup v1 memory.limit_in_bytes", physicalMemory: null, gcAvailable: 3 * _giB)
            .Should().Be((8 * _giB, "cgroup v1 memory.limit_in_bytes"));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ChooseMemoryLimit_NoCgroupLimit_IsPhysicalMemory()
    {
        MachineInfo.ChooseMemoryLimit(cgroupLimit: null, "cgroup v2 memory.max", 16 * _giB, gcAvailable: 3 * _giB)
            .Should().Be((16 * _giB, "physical memory"));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ChooseMemoryLimit_NeitherRead_IsTheGcsAvailableMemory()
    {
        MachineInfo.ChooseMemoryLimit(cgroupLimit: null, string.Empty, physicalMemory: null, gcAvailable: 3 * _giB)
            .Should().Be((3 * _giB, "the GC's available memory"));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ChooseMemoryLimit_NoCgroupSource_IsRejected()
    {
        var act = () => MachineInfo.ChooseMemoryLimit(null, null!, null, 3 * _giB);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("cgroupSource");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void CpuModelFromCpuInfo_TypicalText_GivesTheFirstModelNameAndSkipsTheModelNumber()
    {
        MachineInfo.CpuModelFromCpuInfo(Lines(_typicalCpuInfo)).Should().Be("AMD EPYC 7763 64-Core Processor");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void CpuModelFromCpuInfo_NoModelNameLine_IsNull()
    {
        MachineInfo.CpuModelFromCpuInfo(Lines(_armCpuInfo)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void CpuModelFromCpuInfo_NoText_IsNull()
    {
        MachineInfo.CpuModelFromCpuInfo([]).Should().BeNull();
        MachineInfo.CpuModelFromCpuInfo([string.Empty]).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Current_RecordsThisMachineAndTheDescriptiveVariablesItIsGiven()
    {
        var descriptive = new Dictionary<string, string>(StringComparer.Ordinal) { ["BELLHOP_BENCH_HOST"] = "a laptop" };

        var machine = MachineInfo.Current(descriptive);

        machine.Environment.Should().BeSameAs(descriptive);
        machine.ProcessorCount.Should().Be(Environment.ProcessorCount);
        machine.AvailableMemoryBytes.Should().BePositive();
        machine.MemoryLimitBytes.Should().BePositive();
        machine.MemoryLimitSource.Should().NotBeNullOrWhiteSpace();
        machine.CpuModel.Should().NotBeNullOrWhiteSpace();
        machine.Runtime.Should().StartWith(".NET");
        machine.ReferenceMachine.Should().BeFalse("no RUNNER_ENVIRONMENT was given");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void Current_NoDescriptiveVariables_IsRejected()
    {
        var act = () => MachineInfo.Current(null!);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("descriptive");
    }

    private static string[] Lines(string text) => text.ReplaceLineEndings("\n").Split('\n');
}
