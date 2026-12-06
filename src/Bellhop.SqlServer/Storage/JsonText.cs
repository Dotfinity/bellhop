using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Bellhop.SqlServer.Storage;

/// <summary>
/// The JSON the store keeps in nvarchar(max) columns, where PostgreSQL keeps arrays and jsonb, and passes as parameters
/// that <c>OPENJSON</c> reads: arrays of texts and of tick counts, and objects of text values. Written and read without
/// reflection, so the store stays trimmable.
/// </summary>
internal static class JsonText
{
    /// <summary>The empty JSON array, the tags of a job with none.</summary>
    public const string EmptyArray = "[]";

    /// <summary>The empty JSON object, the parameters of a job with none.</summary>
    public const string EmptyObject = "{}";

    // Only what JSON requires is escaped: the text is never put into HTML, and OPENJSON reads either form.
    private static readonly JsonWriterOptions _writerOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A JSON array of the texts, in order.</summary>
    public static string Array(IEnumerable<string> texts) => Write(writer => WriteArray(writer, texts));

    /// <summary>A JSON array of the durations' tick counts, in order.</summary>
    public static string Ticks(IEnumerable<TimeSpan> durations) => Write(writer => WriteTicks(writer, durations));

    /// <summary>A JSON array of the numbers, in order.</summary>
    public static string Numbers(IEnumerable<long> numbers) => Write(writer =>
    {
        writer.WriteStartArray();
        foreach (var number in numbers)
        {
            writer.WriteNumberValue(number);
        }

        writer.WriteEndArray();
    });

    /// <summary>A JSON array of the numbers, in order; a null number is written as null.</summary>
    public static string NullableNumbers(IEnumerable<long?> numbers) => Write(writer =>
    {
        writer.WriteStartArray();
        foreach (var number in numbers)
        {
            if (number is { } value)
            {
                writer.WriteNumberValue(value);
            }
            else
            {
                writer.WriteNullValue();
            }
        }

        writer.WriteEndArray();
    });

    /// <summary>A JSON object of the entries' text values.</summary>
    public static string Object(IEnumerable<KeyValuePair<string, string>> entries) => Write(writer => WriteObject(writer, entries));

    /// <summary>Writes JSON with the store's options and returns it as text.</summary>
    public static string Write(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, _writerOptions))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Writes a JSON array of the texts, in order; a null text is written as null.</summary>
    public static void WriteArray(Utf8JsonWriter writer, IEnumerable<string?> texts)
    {
        writer.WriteStartArray();
        foreach (var text in texts)
        {
            writer.WriteStringValue(text);
        }

        writer.WriteEndArray();
    }

    public static void WriteTicks(Utf8JsonWriter writer, IEnumerable<TimeSpan> durations)
    {
        writer.WriteStartArray();
        foreach (var duration in durations)
        {
            writer.WriteNumberValue(duration.Ticks);
        }

        writer.WriteEndArray();
    }

    public static void WriteObject(Utf8JsonWriter writer, IEnumerable<KeyValuePair<string, string>> entries)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in entries)
        {
            writer.WriteString(key, value);
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads a JSON array of texts, as <see cref="Array"/> writes it.</summary>
    public static string[] ReadArray(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var texts = new string[root.GetArrayLength()];
        var i = 0;
        foreach (var element in root.EnumerateArray())
        {
            texts[i++] = element.GetString()!;
        }

        return texts;
    }

    /// <summary>Reads a JSON array of texts some of which may be null.</summary>
    public static string?[] ReadNullableArray(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var texts = new string?[root.GetArrayLength()];
        var i = 0;
        foreach (var element in root.EnumerateArray())
        {
            texts[i++] = element.GetString();
        }

        return texts;
    }

    /// <summary>Reads a JSON array of tick counts, as <see cref="Ticks"/> writes it.</summary>
    public static TimeSpan[] ReadTicks(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var durations = new TimeSpan[root.GetArrayLength()];
        var i = 0;
        foreach (var element in root.EnumerateArray())
        {
            durations[i++] = TimeSpan.FromTicks(element.GetInt64());
        }

        return durations;
    }

    /// <summary>Reads a JSON array of numbers some of which may be null, as <see cref="NullableNumbers"/> writes it.</summary>
    public static long?[] ReadNumbers(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var numbers = new long?[root.GetArrayLength()];
        var i = 0;
        foreach (var element in root.EnumerateArray())
        {
            numbers[i++] = element.ValueKind == JsonValueKind.Null ? null : element.GetInt64();
        }

        return numbers;
    }

    /// <summary>Reads a JSON object whose values are texts, as <see cref="Object"/> writes it.</summary>
    public static FrozenDictionary<string, string> ReadObject(string json)
    {
        using var document = JsonDocument.Parse(json);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            map[property.Name] = property.Value.GetString()!;
        }

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
