using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Bellhop.Storage;

/// <summary>
/// The JSON text a SQL store keeps arrays and string maps in, and passes lists to its statements as: arrays of texts,
/// numbers and tick counts, and objects of text values. Written and read with <see cref="Utf8JsonWriter"/> and
/// <see cref="JsonDocument"/>, without reflection, so the stores stay trimmable.
/// </summary>
/// <remarks>
/// Each store has one instance, with the encoder it has always written with and its name for the error a hand-edited
/// row gives; the readers that never fail on a null are static.
/// </remarks>
internal sealed class StoreJson
{
    /// <summary>The empty JSON array, the tags of a job with none.</summary>
    public const string EmptyArray = "[]";

    /// <summary>The empty JSON object, the parameters of a job with none.</summary>
    public const string EmptyObject = "{}";

    private readonly string _storeName;
    private readonly JsonWriterOptions _writerOptions;

    /// <summary>Creates the store's JSON helper.</summary>
    /// <param name="storeName">The store's name in the error a null where it writes none gives, such as <c>SQLite</c>.</param>
    /// <param name="encoder">The encoder its writer escapes with; null for the default one.</param>
    public StoreJson(string storeName, JavaScriptEncoder? encoder = null)
    {
        _storeName = storeName;
        _writerOptions = new JsonWriterOptions { Encoder = encoder };
    }

    /// <summary>The JSON text <paramref name="write"/> writes, with the store's encoder.</summary>
    public string Write(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, _writerOptions))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>A JSON array of the texts, in order; a null text is written as null.</summary>
    public string Strings(IEnumerable<string?> texts) => Write(writer => WriteStrings(writer, texts));

    /// <summary>A JSON array of the numbers, in order; a null number is written as null.</summary>
    public string Numbers(IEnumerable<long?> numbers) => Write(writer =>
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

    /// <summary>A JSON array of the numbers, in order.</summary>
    public string Numbers(IEnumerable<long> numbers) => Numbers(numbers.Select(static number => (long?)number));

    /// <summary>A JSON array of the durations' tick counts, in order.</summary>
    public string Ticks(IEnumerable<TimeSpan> durations) => Write(writer => WriteTicks(writer, durations));

    /// <summary>A JSON object of the entries' text values, in the order given.</summary>
    public string Map(IEnumerable<KeyValuePair<string, string>> entries) => Write(writer => WriteMap(writer, entries));

    /// <summary>Writes a JSON array of the texts, in order; a null text is written as null.</summary>
    public static void WriteStrings(Utf8JsonWriter writer, IEnumerable<string?> texts)
    {
        writer.WriteStartArray();
        foreach (var text in texts)
        {
            writer.WriteStringValue(text);
        }

        writer.WriteEndArray();
    }

    /// <summary>Writes a JSON array of the durations' tick counts, in order.</summary>
    public static void WriteTicks(Utf8JsonWriter writer, IEnumerable<TimeSpan> durations)
    {
        writer.WriteStartArray();
        foreach (var duration in durations)
        {
            writer.WriteNumberValue(duration.Ticks);
        }

        writer.WriteEndArray();
    }

    /// <summary>Writes a JSON object of the entries' text values, in the order given.</summary>
    public static void WriteMap(Utf8JsonWriter writer, IEnumerable<KeyValuePair<string, string>> entries)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in entries)
        {
            writer.WriteString(key, value);
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads a JSON array of texts, nulls kept.</summary>
    public static string?[] ReadStrings(string json)
    {
        using var document = JsonDocument.Parse(json);
        var texts = new string?[document.RootElement.GetArrayLength()];
        var i = 0;
        foreach (var element in document.RootElement.EnumerateArray())
        {
            texts[i++] = element.GetString();
        }

        return texts;
    }

    /// <summary>Reads a JSON array of numbers, nulls kept.</summary>
    public static long?[] ReadNumbers(string json)
    {
        using var document = JsonDocument.Parse(json);
        var numbers = new long?[document.RootElement.GetArrayLength()];
        var i = 0;
        foreach (var element in document.RootElement.EnumerateArray())
        {
            numbers[i++] = element.ValueKind == JsonValueKind.Null ? null : element.GetInt64();
        }

        return numbers;
    }

    /// <summary>Reads a JSON array of texts none of which is null.</summary>
    /// <exception cref="InvalidOperationException">One is null.</exception>
    public string[] ReadRequiredStrings(string json) => Array.ConvertAll(ReadStrings(json), text => text ?? throw Corrupt());

    /// <summary>Reads a JSON array of numbers none of which is null.</summary>
    /// <exception cref="InvalidOperationException">One is null.</exception>
    public long[] ReadRequiredNumbers(string json) => Array.ConvertAll(ReadNumbers(json), number => number ?? throw Corrupt());

    /// <summary>Reads a JSON array of tick counts, as <see cref="Ticks"/> writes it.</summary>
    /// <exception cref="InvalidOperationException">One is null.</exception>
    public TimeSpan[] ReadTicks(string json) =>
        Array.ConvertAll(ReadNumbers(json), number => TimeSpan.FromTicks(number ?? throw Corrupt()));

    /// <summary>Reads a JSON object whose values are texts, as <see cref="Map"/> writes it.</summary>
    /// <exception cref="InvalidOperationException">A value is null.</exception>
    public FrozenDictionary<string, string> ReadMap(string json)
    {
        using var document = JsonDocument.Parse(json);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            map[property.Name] = property.Value.GetString() ?? throw Corrupt();
        }

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private InvalidOperationException Corrupt() =>
        new($"A JSON column of the Bellhop {_storeName} store holds a null where the store writes none; the tables may have been changed by hand.");
}
