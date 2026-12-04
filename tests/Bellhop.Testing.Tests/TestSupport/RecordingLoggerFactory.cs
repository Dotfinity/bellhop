using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Bellhop.Testing.Tests.TestSupport;

/// <summary>
/// A logger factory a test registers with the harness to see Bellhop's log: every entry, at every level, with its event
/// id and structured values.
/// </summary>
public sealed class RecordingLoggerFactory : ILoggerFactory
{
    private readonly ConcurrentQueue<Entry> _entries = new();

    public IReadOnlyList<Entry> Entries => [.. _entries];

    /// <summary>The entries with the event id <paramref name="id"/>, in the order they were logged.</summary>
    public IReadOnlyList<Entry> Logged(int id) => [.. _entries.Where(entry => entry.EventId.Id == id)];

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(_entries);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    /// <summary>One log entry: its level, event id, structured values and exception.</summary>
    public sealed record Entry(LogLevel Level, EventId EventId, IReadOnlyDictionary<string, object?> Values, Exception? Exception)
    {
        public object? Value(string name) => Values.GetValueOrDefault(name);
    }

    private sealed class RecordingLogger(ConcurrentQueue<Entry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? pairs.GroupBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.Ordinal)
                : new Dictionary<string, object?>(StringComparer.Ordinal);
            entries.Enqueue(new Entry(logLevel, eventId, values, exception));
        }
    }
}
