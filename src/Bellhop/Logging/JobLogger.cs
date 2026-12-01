using Microsoft.Extensions.Logging;

namespace Bellhop.Logging;

/// <summary>
/// A job's logger: every entry is written inside the scope that carries the job's identity. Inside its execution the
/// scope is already current; elsewhere, such as in a callback that does not flow the execution context, it is pushed
/// for the entry.
/// </summary>
internal sealed class JobLogger(ILogger inner, JobLogScope scope) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull =>
        inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (scope.IsPushed)
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
            return;
        }

        using (inner.BeginScope(scope))
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
