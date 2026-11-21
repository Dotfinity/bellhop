using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard;

/// <summary>
/// The JSON body of an operate action: one object whose properties are strings or null, read with Utf8JsonReader, which
/// needs no reflection. A problem names the property and why, and never quotes what was sent.
/// </summary>
internal static class DashboardRequestBody
{
    /// <summary>The largest body an action reads: 16 KiB, far more than any action's properties need.</summary>
    public const int MaxBytes = 16 * 1024;

    public const string TooLarge = "The body is larger than 16 KiB, the most an action takes.";

    /// <summary>The body, or null when it is larger than <see cref="MaxBytes"/>; what lies past the limit is not read.</summary>
    public static async Task<byte[]?> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBytes)
        {
            return null;
        }

        var buffer = new byte[MaxBytes + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await request.Body.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length += read;
        }

        return length > MaxBytes ? null : buffer[..length];
    }

    /// <summary>
    /// Reads the body's properties into <paramref name="values"/>, a null value taken as not given. Each property is
    /// one of <paramref name="properties"/>, compared ordinally, given at most once.
    /// </summary>
    /// <returns>Why the body is refused; null when it is read.</returns>
    public static string? FindProblem(ReadOnlySpan<byte> json, ImmutableArray<string> properties, out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        var notAnObject = $"The body is not a JSON object of this action's properties: {string.Join(", ", properties)}.";
        var given = new HashSet<string>(StringComparer.Ordinal);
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
                    return $"The body has a property this action does not take; it takes only {string.Join(", ", properties)}.";
                }

                if (!given.Add(name))
                {
                    return $"The body gives {name} more than once; give it at most once.";
                }

                reader.Read();
                switch (reader.TokenType)
                {
                    case JsonTokenType.String:
                        values[name] = reader.GetString() ?? string.Empty;
                        break;
                    case JsonTokenType.Null:
                        break;
                    default:
                        return $"The body's {name} is not a string.";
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
