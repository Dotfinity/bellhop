using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.TestSupport;

/// <param name="State">The entry's structured values by name, as a [LoggerMessage] event gives them; null for an entry without them.</param>
public sealed record LogEntry(
    string Category,
    LogLevel Level,
    EventId EventId,
    string Message,
    Exception? Exception,
    IReadOnlyDictionary<string, object?>? State = null)
{
    /// <summary>The structured value named <paramref name="name"/>; null when the entry has none.</summary>
    public object? Value(string name) => State?.GetValueOrDefault(name);
}
