using System.Text.Json;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>One line a node logged with the console logger's JSON formatter.</summary>
/// <param name="EventId">The event id, which Bellhop keeps stable (docs/event-ids.md).</param>
/// <param name="Level">The level's name, such as Warning.</param>
/// <param name="Category">The logger's category, such as Bellhop.Nodes.ClockSkewMonitor.</param>
/// <param name="Message">The formatted message.</param>
/// <param name="State">The message's values by name, as text.</param>
internal sealed record LogLine(int EventId, string Level, string Category, string Message, IReadOnlyDictionary<string, string> State)
{
    public bool IsBellhop => Category.StartsWith("Bellhop.", StringComparison.Ordinal) && !Category.StartsWith("Bellhop.Docs.", StringComparison.Ordinal);

    /// <summary>The line as the JSON formatter wrote it, or null when it is not one of its lines.</summary>
    public static LogLine? Parse(string line)
    {
        if (!line.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var state = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty(nameof(State), out var values) && values.ValueKind == JsonValueKind.Object)
            {
                foreach (var value in values.EnumerateObject())
                {
                    state[value.Name] = value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString()! : value.Value.GetRawText();
                }
            }

            return new LogLine(
                root.GetProperty(nameof(EventId)).GetInt32(),
                root.GetProperty("LogLevel").GetString()!,
                root.GetProperty(nameof(Category)).GetString()!,
                root.TryGetProperty(nameof(Message), out var message) ? message.GetString() ?? "" : "",
                state);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Not one of the formatter's lines, though it starts with a brace: it is kept as output, not as a log line.
            return null;
        }
    }
}
