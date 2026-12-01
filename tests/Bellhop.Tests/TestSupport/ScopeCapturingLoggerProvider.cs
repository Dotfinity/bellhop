using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.TestSupport;

/// <summary>Captures entries with the values of the scopes they were written in.</summary>
public sealed class ScopeCapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public ConcurrentQueue<ScopedEntry> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new ScopeLogger(categoryName, this);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    public sealed record ScopedEntry(string Category, string Message, IReadOnlyList<KeyValuePair<string, object?>> Scope);

    private sealed class ScopeLogger(string category, ScopeCapturingLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull =>
            provider._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = new List<KeyValuePair<string, object?>>();
            provider._scopes.ForEachScope(
                (scope, collected) =>
                {
                    if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        collected.AddRange(pairs);
                    }
                },
                values);
            provider.Entries.Enqueue(new ScopedEntry(category, formatter(state, exception), values));
        }
    }
}
