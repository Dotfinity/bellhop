using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The JSON body of an operate action or a launch: one object whose properties are strings, whole numbers where the
/// action says so, any JSON value where the caller says so, or null, read with Utf8JsonReader, which needs no
/// reflection. A problem names the property and why, and never quotes what was sent.
/// </summary>
internal static class DashboardRequestBody
{
    /// <summary>The largest body an action reads: 16 KiB, far more than any action's properties need.</summary>
    public const int MaxBytes = 16 * 1024;

    public const string TooLarge = "The body is larger than 16 KiB, the most an action takes.";

    private const string _thisAction = "this action";

    /// <summary>
    /// The body, or null when it is larger than <paramref name="maxBytes"/>; what lies past the limit is not read. The
    /// buffer grows with what arrives, so a large limit costs only for a large body.
    /// </summary>
    public static async Task<byte[]?> ReadAsync(HttpRequest request, long maxBytes, CancellationToken ct)
    {
        maxBytes = Math.Min(maxBytes, Array.MaxLength);
        if (request.ContentLength > maxBytes)
        {
            return null;
        }

        using var body = new MemoryStream();
        var chunk = new byte[(int)Math.Min(MaxBytes + 1, maxBytes + 1)];
        while (true)
        {
            var read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return body.ToArray();
            }

            if (body.Length + read > maxBytes)
            {
                return null;
            }

            body.Write(chunk, 0, read);
        }
    }

    /// <summary>
    /// Reads the body's properties into <paramref name="values"/>, a null value taken as not given. Each property is
    /// one of <paramref name="properties"/>, compared ordinally, given at most once; each is a string, except that one
    /// of <paramref name="numbers"/> is a JSON number, kept as its JSON text for the action to read.
    /// </summary>
    /// <returns>Why the body is refused; null when it is read.</returns>
    public static string? FindProblem(
        ReadOnlySpan<byte> json, ImmutableArray<string> properties, ImmutableArray<string> numbers, out Dictionary<string, string> values) =>
        FindProblem(json, _thisAction, properties, numbers, [], out values, out _);

    /// <summary>
    /// Reads the body as <see cref="FindProblem(ReadOnlySpan{byte}, ImmutableArray{string}, ImmutableArray{string}, out Dictionary{string, string})"/>
    /// does, and also gives the properties the body has, those given as null included, for an action where a null
    /// value means something a property left out must not.
    /// </summary>
    /// <returns>Why the body is refused; null when it is read.</returns>
    public static string? FindProblem(
        ReadOnlySpan<byte> json,
        ImmutableArray<string> properties,
        ImmutableArray<string> numbers,
        out Dictionary<string, string> values,
        out HashSet<string> given) =>
        FindProblem(json, _thisAction, properties, numbers, [], out values, out given);

    /// <summary>
    /// Reads the body as <see cref="FindProblem(ReadOnlySpan{byte}, ImmutableArray{string}, ImmutableArray{string}, out Dictionary{string, string}, out HashSet{string})"/>
    /// does, for a body of <paramref name="subject"/>, where one of <paramref name="rawJson"/> is any JSON value, kept
    /// as its JSON text for the caller to read.
    /// </summary>
    /// <param name="json">The body.</param>
    /// <param name="subject">What the body is of, as a problem names it, such as "a launch".</param>
    /// <param name="properties">Every property the body takes.</param>
    /// <param name="numbers">The properties that are JSON numbers.</param>
    /// <param name="rawJson">The properties that are any JSON value.</param>
    /// <param name="values">Each property given with a value, by its name.</param>
    /// <param name="given">Each property the body has, those given as null included.</param>
    /// <returns>Why the body is refused; null when it is read.</returns>
    public static string? FindProblem(
        ReadOnlySpan<byte> json,
        string subject,
        ImmutableArray<string> properties,
        ImmutableArray<string> numbers,
        ImmutableArray<string> rawJson,
        out Dictionary<string, string> values,
        out HashSet<string> given)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        var notAnObject = $"The body is not a JSON object of {subject}'s properties: {string.Join(", ", properties)}.";
        given = new HashSet<string>(StringComparer.Ordinal);
        var reader = new Utf8JsonReader(json);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return notAnObject;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString() ?? string.Empty;
                if (!properties.Contains(name, StringComparer.Ordinal))
                {
                    return $"The body has a property {subject} does not take; it takes only {string.Join(", ", properties)}.";
                }

                if (!given.Add(name))
                {
                    return $"The body gives {name} more than once; give it at most once.";
                }

                reader.Read();
                if (rawJson.Contains(name, StringComparer.Ordinal))
                {
                    if (reader.TokenType != JsonTokenType.Null)
                    {
                        // A value's first token starts at its first byte, a string's at its opening quote.
                        var start = (int)reader.TokenStartIndex;
                        reader.Skip();
                        values[name] = Encoding.UTF8.GetString(json[start..(int)reader.BytesConsumed]);
                    }

                    continue;
                }

                var number = numbers.Contains(name, StringComparer.Ordinal);
                switch (reader.TokenType)
                {
                    case JsonTokenType.String when !number:
                        values[name] = reader.GetString() ?? string.Empty;
                        break;
                    case JsonTokenType.Number when number:
                        // A number's token holds no escape, so its bytes are its text.
                        values[name] = Encoding.UTF8.GetString(reader.ValueSpan);
                        break;
                    case JsonTokenType.Null:
                        break;
                    default:
                        return number ? $"The body's {name} is not a number." : $"The body's {name} is not a string.";
                }
            }

            // What follows the object is refused by the reader itself, which reads exactly one JSON value.
            return reader.TokenType == JsonTokenType.EndObject && !reader.Read() ? null : notAnObject;
        }
        catch (JsonException)
        {
            return notAnObject;
        }
        catch (InvalidOperationException)
        {
            // GetString refuses an escape that is not valid UTF-16, such as a lone surrogate.
            return notAnObject;
        }
    }
}
