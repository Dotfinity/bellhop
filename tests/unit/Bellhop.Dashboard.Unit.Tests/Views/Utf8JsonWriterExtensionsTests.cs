using System.Buffers;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Views;

namespace Bellhop.Dashboard.Tests.Views;

/// <summary>An optional field in the JSON API is always written: its value when it has one, otherwise null.</summary>
public sealed class Utf8JsonWriterExtensionsTests
{
    [Fact]
    [Trait("Req", "TECH-92")]
    public void AString_IsWritten_AndNoString_IsNull() =>
        Written(writer =>
        {
            writer.WriteStringOrNull("given", "a");
            writer.WriteStringOrNull("missing", (string?)null);
        }).Should().Be("""{"given":"a","missing":null}""");

    [Fact]
    [Trait("Req", "TECH-92")]
    public void ATime_IsWrittenInUtc_AndNoTime_IsNull() =>
        Written(writer =>
        {
            writer.WriteStringOrNull("given", new DateTimeOffset(2026, 12, 13, 11, 30, 0, TimeSpan.FromHours(2)));
            writer.WriteStringOrNull("missing", (DateTimeOffset?)null);
        }).Should().Be("""{"given":"2026-12-13T09:30:00+00:00","missing":null}""");

    [Fact]
    [Trait("Req", "TECH-92")]
    public void ANumber_IsWritten_AndNoNumber_IsNull() =>
        Written(writer =>
        {
            writer.WriteNumberOrNull("int", 3);
            writer.WriteNumberOrNull("long", 4_000_000_000L);
            writer.WriteNumberOrNull("double", 0.5);
            writer.WriteNumberOrNull("noInt", (int?)null);
            writer.WriteNumberOrNull("noLong", (long?)null);
            writer.WriteNumberOrNull("noDouble", (double?)null);
        }).Should().Be("""{"int":3,"long":4000000000,"double":0.5,"noInt":null,"noLong":null,"noDouble":null}""");

    private static string Written(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
