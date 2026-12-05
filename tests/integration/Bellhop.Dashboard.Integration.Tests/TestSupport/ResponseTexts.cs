using System.Text.Json;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// Every text a dashboard response shows, for a scan: the body as sent and, when it is JSON, every property name and
/// string value decoded, and those of a string that is itself JSON (a payload, a parameter), so a value the response
/// escapes cannot hide from the scan.
/// </summary>
internal static class ResponseTexts
{
    public static string Of(string body)
    {
        var texts = new List<string> { body };
        Collect(body, texts);
        return string.Join('\n', texts);
    }

    private static void Collect(string text, List<string> into)
    {
        var start = text.TrimStart();
        if (start.Length == 0 || start[0] is not ('{' or '['))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            Collect(document.RootElement, into);
        }
        catch (JsonException)
        {
            // Not JSON after all: the text itself is already in the list.
        }
    }

    private static void Collect(JsonElement element, List<string> into)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    into.Add(property.Name);
                    Collect(property.Value, into);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Collect(item, into);
                }

                break;
            case JsonValueKind.String:
                var value = element.GetString()!;
                into.Add(value);
                Collect(value, into);
                break;
        }
    }
}
