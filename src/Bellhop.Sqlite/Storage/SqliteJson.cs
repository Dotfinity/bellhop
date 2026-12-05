using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;

namespace Bellhop.Sqlite.Storage;

/// <summary>
/// The JSON text the SQLite store keeps arrays and string maps in, and passes lists to statements as, which SQLite's
/// built-in JSON functions read. Written and read with <see cref="Utf8JsonWriter"/> and <see cref="JsonDocument"/>, so
/// no serializer metadata is needed.
/// </summary>
internal static class SqliteJson
{
    /// <summary>The JSON text <paramref name="write"/> writes.</summary>
    public static string Write(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>A JSON array of strings, nulls kept.</summary>
    public static string Strings(IEnumerable<string?> values) => Write(writer =>
    {
        writer.WriteStartArray();
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    });

    /// <summary>A JSON array of integers, nulls kept.</summary>
    public static string Numbers(IEnumerable<long?> values) => Write(writer =>
    {
        writer.WriteStartArray();
        foreach (var value in values)
        {
            if (value is { } number)
            {
                writer.WriteNumberValue(number);
            }
            else
            {
                writer.WriteNullValue();
            }
        }

        writer.WriteEndArray();
    });

    /// <summary>A JSON array of integers.</summary>
    public static string Numbers(IEnumerable<long> values) => Numbers(values.Select(static value => (long?)value));

    /// <summary>A JSON array of durations, as ticks.</summary>
    public static string Ticks(IEnumerable<TimeSpan> values) => Numbers(values.Select(static value => value.Ticks));

    /// <summary>A JSON object of string values, in the order given.</summary>
    public static string Map(IEnumerable<KeyValuePair<string, string>> entries) => Write(writer => WriteMap(writer, entries));

    /// <summary>Writes a JSON object of string values, in the order given.</summary>
    public static void WriteMap(Utf8JsonWriter writer, IEnumerable<KeyValuePair<string, string>> entries)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in entries)
        {
            writer.WriteString(key, value);
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads a JSON array of strings, nulls kept.</summary>
    public static string?[] ReadStrings(string json)
    {
        using var document = JsonDocument.Parse(json);
        var values = new string?[document.RootElement.GetArrayLength()];
        var i = 0;
        foreach (var element in document.RootElement.EnumerateArray())
        {
            values[i++] = element.ValueKind == JsonValueKind.Null ? null : element.GetString();
        }

        return values;
    }

    /// <summary>Reads a JSON array of strings none of which is null.</summary>
    public static string[] ReadRequiredStrings(string json) =>
        Array.ConvertAll(ReadStrings(json), static value => value ?? throw Corrupt());

    /// <summary>Reads a JSON array of integers, nulls kept.</summary>
    public static long?[] ReadNumbers(string json)
    {
        using var document = JsonDocument.Parse(json);
        var values = new long?[document.RootElement.GetArrayLength()];
        var i = 0;
        foreach (var element in document.RootElement.EnumerateArray())
        {
            values[i++] = element.ValueKind == JsonValueKind.Null ? null : element.GetInt64();
        }

        return values;
    }

    /// <summary>Reads a JSON array of integers none of which is null.</summary>
    public static long[] ReadRequiredNumbers(string json) =>
        Array.ConvertAll(ReadNumbers(json), static value => value ?? throw Corrupt());

    /// <summary>Reads a JSON array of durations, as ticks.</summary>
    public static TimeSpan[] ReadTicks(string json) =>
        Array.ConvertAll(ReadNumbers(json), static value => TimeSpan.FromTicks(value ?? throw Corrupt()));

    /// <summary>Reads a JSON object whose values are strings.</summary>
    public static FrozenDictionary<string, string> ReadMap(string json)
    {
        using var document = JsonDocument.Parse(json);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            map[property.Name] = property.Value.GetString() ?? throw Corrupt();
        }

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static InvalidOperationException Corrupt() =>
        new("A JSON column of the Bellhop SQLite store holds a null where the store writes none; the tables may have been changed by hand.");
}
