using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Microsoft.Extensions.Logging;
using static Bellhop.Storage.Conformance.Checks.JobLogStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps a job's captured log and progress: it runs the conformance suite's
/// <see cref="JobLogConformance"/>. The case after it is about how a line is counted against the limit, which every
/// store takes from the line.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class JobLogStoreTests : JobLogConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());

    [Fact]
    [Trait("Req", "INV-126")]
    public void Size_CountsTheUtf8BytesOfTheCategoryMessageExceptionAndEveryKeyAndValue_AndNothingElse()
    {
        var line = new JobLogLine
        {
            At = DateTimeOffset.MaxValue,
            Level = LogLevel.Critical,
            Category = "c",
            Message = "é",
            Properties = [new("k", "😀"), new("n", null), new("e", string.Empty)],
            Exception = "x",
            Attempt = 99,
        };
        var bare = new JobLogLine { At = DateTimeOffset.MinValue, Level = LogLevel.Trace, Category = "c", Message = string.Empty, Attempt = 1 };

        line.Size.Should().Be(1 + 2 + 1 + 4 + 1 + 1 + 1, "é is two bytes and the emoji four; a null value counts nothing; time, level and attempt count nothing");
        bare.Size.Should().Be(1);
    }
}
