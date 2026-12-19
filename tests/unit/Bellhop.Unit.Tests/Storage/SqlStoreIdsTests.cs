using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>The SQL stores' job and batch ids: a row id as 19 digits, read back only from exactly that form.</summary>
public sealed class SqlStoreIdsTests
{
    [Theory]
    [InlineData(0L, "0000000000000000000")]
    [InlineData(42L, "0000000000000000042")]
    [InlineData(long.MaxValue, "9223372036854775807")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    public void AnId_IsWrittenAs19Digits_AndReadBack(long id, string text)
    {
        SqlStoreIds.ToJobId(id).Value.Should().Be(text);
        SqlStoreIds.ToBatchId(id).Should().Be(text);

        SqlStoreIds.TryParse(new JobId(text), out var jobRow).Should().BeTrue();
        jobRow.Should().Be(id);
        SqlStoreIds.TryParseBatch(text, out var batchRow).Should().BeTrue();
        batchRow.Should().Be(id);
        SqlStoreIds.ToId(new JobId(text)).Should().Be(id);
    }

    [Theory]
    [InlineData("42")]
    [InlineData("000000000000000004a")]
    [InlineData("00000000000000000042")]
    [InlineData("9999999999999999999")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-42")]
    public void AnIdNotInTheStoresForm_IsNotParsed(string text)
    {
        SqlStoreIds.TryParse(new JobId(text), out var jobRow).Should().BeFalse();
        jobRow.Should().Be(0);
        SqlStoreIds.TryParseBatch(text, out var batchRow).Should().BeFalse();
        batchRow.Should().Be(0);
        FluentActions.Invoking(() => SqlStoreIds.ToId(new JobId(text)))
            .Should().Throw<InvalidOperationException>().WithMessage($"The job id {text} is not one this store writes.");
    }
}
