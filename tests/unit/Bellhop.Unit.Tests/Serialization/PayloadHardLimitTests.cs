using Bellhop.Jobs;
using Bellhop.Serialization;

namespace Bellhop.Tests.Serialization;

/// <summary>
/// The hard limit on a payload about to be stored: one within it is written with its size in UTF-8 bytes, and one larger
/// is refused, while the plain write applies no limit.
/// </summary>
public sealed class PayloadHardLimitTests
{
    private static readonly JobRegistration _registration = new JobRegistry().Register(typeof(PlainJob), typeof(NoopHandler<PlainJob>));

    [Fact]
    [Trait("Req", "REQ-148")]
    public void WriteWithin_APayloadAtTheLimit_ReturnsItWithItsSize()
    {
        var payloads = new JobPayloads(new SystemTextJsonJobSerializer());
        var job = new PlainJob("ada", 1);
        var expected = payloads.Write(_registration, job);
        var size = System.Text.Encoding.UTF8.GetByteCount(expected);

        var (payload, written) = payloads.WriteWithin(_registration, job, size);

        payload.Should().Be(expected);
        written.Should().Be(size);
    }

    [Fact]
    [Trait("Req", "REQ-148")]
    public void WriteWithin_APayloadAboveTheLimit_IsRefused_ThoughThePlainWriteTakesIt()
    {
        var payloads = new JobPayloads(new SystemTextJsonJobSerializer());
        var job = new PlainJob("ada", 1);
        var size = System.Text.Encoding.UTF8.GetByteCount(payloads.Write(_registration, job));

        var write = () => payloads.WriteWithin(_registration, job, size - 1);

        var refused = write.Should().Throw<JobPayloadTooLargeException>().Which;
        (refused.JobName, refused.Size, refused.Limit).Should().Be(((string?)"PlainJob", (long)size, (long)(size - 1)));
    }
}
