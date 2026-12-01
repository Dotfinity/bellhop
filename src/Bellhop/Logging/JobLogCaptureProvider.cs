using Microsoft.Extensions.Logging;

namespace Bellhop.Logging;

/// <summary>
/// The logging provider that files the lines written during a job's run into the job's captured log: a line goes to the
/// capture of the innermost job scope current where it is written, so a run nested inside a handler, such as an inline
/// run, files its lines to its own job. Outside a run it turns no level on and keeps nothing.
/// </summary>
/// <remarks>
/// It reads the job scope from the logger factory's scopes, so it sees every line written through the factory during
/// the run, whatever the logger. Applications filter it by its alias like any provider, e.g.
/// <c>Logging:BellhopJobLogs:LogLevel:System.Net.Http = Warning</c>. It takes no services, so the logger factory can
/// create it without resolving anything of Bellhop.
/// </remarks>
[ProviderAlias("BellhopJobLogs")]
internal sealed class JobLogCaptureProvider : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? _scopes;

    public ILogger CreateLogger(string categoryName) => new CaptureLogger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    /// <summary>The capture of the innermost job scope current in the calling flow; null outside a run or when it captures nothing.</summary>
    private JobLogCapture? FindCapture()
    {
        if (_scopes is not { } scopes)
        {
            return null;
        }

        var search = new ScopeSearch();
        scopes.ForEachScope(
            static (scope, found) =>
            {
                // Outermost first, so the last one seen is the innermost.
                if (scope is JobLogScope job)
                {
                    found.Innermost = job;
                }
            },
            search);
        return search.Innermost?.Capture;
    }

    private sealed class ScopeSearch
    {
        public JobLogScope? Innermost { get; set; }
    }

    private sealed class CaptureLogger(JobLogCaptureProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull =>
            provider._scopes?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => provider.FindCapture()?.Accepts(logLevel) ?? false;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            provider.FindCapture()?.Write(logLevel, category, state, exception, formatter);
    }
}
