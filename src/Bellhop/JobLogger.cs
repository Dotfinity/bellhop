using System.Collections;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Bellhop;

/// <summary>A job's logger: every entry is written inside a scope that carries the job's id, name and attempt.</summary>
internal sealed class JobLogger(ILogger inner, JobLogScope scope) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull =>
        inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        using (inner.BeginScope(scope))
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}

/// <summary>The job's identity as structured scope values, which providers that read scopes attach to each entry.</summary>
internal sealed class JobLogScope(JobId jobId, string jobName, int attempt) : IReadOnlyList<KeyValuePair<string, object?>>
{
    public const string JobIdKey = "JobId";
    public const string JobNameKey = "JobName";
    public const string AttemptKey = "Attempt";

    public int Count => 3;

    public KeyValuePair<string, object?> this[int index] => index switch
    {
        0 => new(JobIdKey, jobId.Value),
        1 => new(JobNameKey, jobName),
        2 => new(AttemptKey, attempt),
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"Job {jobId.Value} ({jobName}), attempt {attempt}");
}
