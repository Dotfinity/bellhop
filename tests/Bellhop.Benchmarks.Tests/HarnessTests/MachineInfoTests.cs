using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class MachineInfoTests
{
    private const long GiB = SampleResults.GiB;

    private const string TypicalCpuInfo = """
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

    private const string ArmCpuInfo = """
        processor	: 0
        BogoMIPS	: 50.00
        Features	: fp asimd evtstrm aes pmull sha1 sha2 crc32
        CPU implementer	: 0x41
        CPU part	: 0xd0c
        """;

    [Theory]
    [Trait("Req", "TECH-123")]
    [InlineData("github-hosted", 2, 7 * GiB, true)]
    [InlineData("github-hosted", 2, 8 * GiB, true)]
    [InlineData("github-hosted", 2, (8 * GiB) + 1, false)]
    [InlineData("github-hosted", 4, 7 * GiB, false)]
    [InlineData("github-hosted", 1, 7 * GiB, false)]
    [InlineData("self-hosted", 2, 7 * GiB, false)]
    [InlineData("GitHub-Hosted", 2, 7 * GiB, false)]
    [InlineData("", 2, 7 * GiB, false)]
    [InlineData(null, 2, 7 * GiB, false)]
    public void IsReferenceMachine_HoldsOnlyForAGithubHostedRunnerWith2ProcessorsAndAtMost8GiB(
        string? runnerEnvironment, int processorCount, long availableMemoryBytes, bool expected)
    {
        MachineInfo.IsReferenceMachine(runnerEnvironment, processorCount, availableMemoryBytes).Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ReferenceMachine_ReadsTheRunnerEnvironmentFromTheRecordedVariables()
    {
        SampleResults.ReferenceMachine().ReferenceMachine.Should().BeTrue();
        SampleResults.Machine().ReferenceMachine.Should().BeFalse("no RUNNER_ENVIRONMENT was recorded");
        (SampleResults.ReferenceMachine() with { ProcessorCount = 4 }).ReferenceMachine.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void CpuModelFromCpuInfo_TypicalText_GivesTheFirstModelNameAndSkipsTheModelNumber()
    {
        MachineInfo.CpuModelFromCpuInfo(Lines(TypicalCpuInfo)).Should().Be("AMD EPYC 7763 64-Core Processor");
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void CpuModelFromCpuInfo_NoModelNameLine_IsNull()
    {
        MachineInfo.CpuModelFromCpuInfo(Lines(ArmCpuInfo)).Should().BeNull();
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
