using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.TestSupport;

/// <summary>Scans every entry a host logs, with its exception, for the canary secrets.</summary>
public sealed class SecretScanningLoggerProvider(ConcurrentQueue<string>? findings = null) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ScanningLogger(categoryName, findings);

    public void Dispose()
    {
    }

    private sealed class ScanningLogger(string category, ConcurrentQueue<string>? findings) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var source = $"The log entry {eventId.Id} {eventId.Name} of {category}";
            SecretScan.Scan(formatter(state, exception), source, findings);
            SecretScan.Scan(exception?.ToString(), source, findings);
        }
    }
}
