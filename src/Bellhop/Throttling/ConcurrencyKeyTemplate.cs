using System.Text;
using System.Text.Json;

namespace Bellhop.Throttling;

/// <summary>
/// A concurrency key with <c>{Name}</c> placeholders, filled at enqueue from the serialized job's top-level properties.
/// Braces are never escaped: one outside a well-formed placeholder makes the key invalid.
/// </summary>
internal static class ConcurrencyKeyTemplate
{
    /// <summary>Whether the key has a placeholder to fill.</summary>
    public static bool HasPlaceholder(string key) => key.Contains('{', StringComparison.Ordinal);

    /// <summary>
    /// Why the key is not a well-formed template, or null when it is; a key without braces is one with no placeholder.
    /// It quotes nothing of the key, which may hold control characters.
    /// </summary>
    public static string? FindProblem(string key)
    {
        var at = 0;
        while (at < key.Length)
        {
            var open = IndexOfBrace(key, at);
            if (open < 0)
            {
                return null;
            }

            if (key[open] == '}')
            {
                return $"It has a '}}' at position {open} that closes no placeholder.";
            }

            var close = IndexOfBrace(key, open + 1);
            if (close < 0 || key[close] == '{')
            {
                return $"The placeholder that opens at position {open} is not closed.";
            }

            if (close == open + 1)
            {
                return $"The placeholder at position {open} names no property.";
            }

            for (var i = open + 1; i < close; i++)
            {
                if (char.IsControl(key[i]))
                {
                    return $"The placeholder at position {open} holds a control character.";
                }
            }

            at = close + 1;
        }

        return null;
    }

    /// <summary>
    /// Fills each placeholder of a well-formed template from the payload's top-level property of that name: the one
    /// whose name matches ordinally, else the only one whose name matches ignoring case, so camelCase serializers work.
    /// A string gives its value, a number its JSON text, and true or false their names.
    /// </summary>
    /// <param name="template">A template <see cref="FindProblem"/> accepts.</param>
    /// <param name="payload">The serialized job.</param>
    /// <param name="filled">The key; empty when it could not be filled.</param>
    /// <returns>Why it could not be filled, or null when it was.</returns>
    public static string? TryFill(string template, string payload, out string filled)
    {
        filled = string.Empty;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return "The job is not serialized as a JSON document Bellhop can read, so it has no property to fill a placeholder from.";
        }

        using var parsed = document;
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return "The job is not serialized as a JSON object, so it has no property to fill a placeholder from.";
        }

        var key = new StringBuilder(template.Length);
        var at = 0;
        while (template.IndexOf('{', at) is var open and >= 0)
        {
            var close = template.IndexOf('}', open + 1);
            key.Append(template, at, open - at);
            var name = template[(open + 1)..close];
            if (Find(root, name, out var problem) is not { } value)
            {
                return problem;
            }

            key.Append(value);
            at = close + 1;
        }

        key.Append(template, at, template.Length - at);
        filled = key.ToString();
        return null;
    }

    private static int IndexOfBrace(string key, int from)
    {
        var found = key.AsSpan(from).IndexOfAny('{', '}');
        return found < 0 ? -1 : from + found;
    }

    private static string? Find(JsonElement root, string name, out string? problem)
    {
        JsonElement? match = null;
        var caseInsensitive = 0;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.Ordinal))
            {
                match = property.Value;
                caseInsensitive = 1;
                break;
            }

            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                match ??= property.Value;
                caseInsensitive++;
            }
        }

        if (match is not { } value)
        {
            problem = $"The job has no top-level property \"{name}\" to fill the placeholder {{{name}}} from.";
            return null;
        }

        if (caseInsensitive > 1)
        {
            problem = $"The job has several top-level properties named \"{name}\" ignoring case, and none exactly, so the placeholder {{{name}}} is ambiguous.";
            return null;
        }

        problem = null;
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString();
            case JsonValueKind.Number:
                return value.GetRawText();
            case JsonValueKind.True:
                return "true";
            case JsonValueKind.False:
                return "false";
            default:
                problem = $"The job's property \"{name}\" is {Describe(value.ValueKind)}, so it cannot fill the placeholder {{{name}}}; " +
                    "it must be a string, a number or a boolean.";
                return null;
        }
    }

    private static string Describe(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        _ => "not a value",
    };
}
