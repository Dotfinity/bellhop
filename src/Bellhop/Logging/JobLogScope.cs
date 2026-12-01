using System.Collections;
using System.Globalization;
using Bellhop.Jobs;
using Microsoft.Extensions.Logging;

namespace Bellhop.Logging;

/// <summary>
/// The job's identity as structured scope values, which providers that read scopes attach to each entry, and the run's
/// capture of log lines, which the capture provider finds through this scope.
/// </summary>
/// <remarks>
/// A scope pushed around a whole inline run captures nothing until the execution attaches its capture, so the run's
/// claim and outcome lines stay out of every captured log, and the execution's lines carry the job's identity once.
/// </remarks>
internal sealed class JobLogScope(
    JobId jobId, string jobName, int attempt, string queue, string? correlationId, JobLogCapture? capture = null)
    : IReadOnlyList<KeyValuePair<string, object?>>
{
    public const string JobIdKey = "JobId";
    public const string JobNameKey = "JobName";
    public const string AttemptKey = "Attempt";
    public const string QueueKey = "Queue";
    public const string CorrelationIdKey = "CorrelationId";

    // Set in the execution's flow once the scope is pushed there, so it reads true exactly where the scope is current,
    // tasks the handler started included.
    private readonly AsyncLocal<bool> _pushed = new();

    private JobLogCapture? _capture = capture;

    /// <summary>The run's capture; null when capture is off for the run, or while none is attached.</summary>
    public JobLogCapture? Capture => Volatile.Read(ref _capture);

    /// <summary>Whether the calling flow already runs inside this scope, pushed by <see cref="Push"/>.</summary>
    public bool IsPushed => _pushed.Value;

    public int Count => 5;

    public KeyValuePair<string, object?> this[int index] => index switch
    {
        0 => new(JobIdKey, jobId.Value),
        1 => new(JobNameKey, jobName),
        2 => new(AttemptKey, attempt),
        3 => new(QueueKey, queue),
        4 => new(CorrelationIdKey, correlationId),
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    /// <summary>
    /// Makes this scope current for the calling flow through <paramref name="logger"/>'s factory. Call it in the
    /// execution's own async method, so the caller's flow never runs inside it.
    /// </summary>
    public IDisposable? Push(ILogger logger)
    {
        var pushed = logger.BeginScope(this);
        _pushed.Value = true;
        return pushed;
    }

    /// <summary>
    /// Leads the lines written in this scope to <paramref name="capture"/> until the returned handle is disposed, which
    /// leaves the scope capturing nothing.
    /// </summary>
    public IDisposable Attach(JobLogCapture? capture)
    {
        Volatile.Write(ref _capture, capture);
        return new Attached(this);
    }

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() =>
        correlationId is null
            ? string.Create(CultureInfo.InvariantCulture, $"Job {jobId.Value} ({jobName}), attempt {attempt}, queue {queue}")
            : string.Create(CultureInfo.InvariantCulture, $"Job {jobId.Value} ({jobName}), attempt {attempt}, queue {queue}, correlation id {correlationId}");

    private sealed class Attached(JobLogScope scope) : IDisposable
    {
        public void Dispose() => Volatile.Write(ref scope._capture, null);
    }
}
