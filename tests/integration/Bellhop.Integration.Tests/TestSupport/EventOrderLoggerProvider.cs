using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.TestSupport;

/// <summary>Adds the name of each event Bellhop logs to a store's event list, so a test sees logs and store calls in one order.</summary>
public sealed class EventOrderLoggerProvider(ConcurrentQueue<string> events) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith("Bellhop.", StringComparison.Ordinal) && !categoryName.StartsWith("Bellhop.Tests", StringComparison.Ordinal)
            ? new EventOrderLogger(events)
            : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public void Dispose()
    {
    }

    private sealed class EventOrderLogger(ConcurrentQueue<string> events) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name is { } name)
            {
                events.Enqueue($"log {name}");
            }
        }
    }
}
