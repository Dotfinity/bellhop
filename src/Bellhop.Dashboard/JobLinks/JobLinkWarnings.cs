using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.JobLinks;

/// <summary>
/// The level a dashboard logs a job link it cannot show at: Warning the first time for a job type, event and reason,
/// and again at most once per <see cref="RepeatedWarningInterval"/>, Debug in between. A link is computed on every view
/// and poll of a job's page, so the same cause would otherwise flood the log.
/// </summary>
/// <remarks>
/// Its keys are bounded: the job types this node registers, two events and a few fixed reasons. Thread-safe: requests
/// log concurrently.
/// </remarks>
internal sealed class JobLinkWarnings(TimeProvider time)
{
    public static readonly TimeSpan RepeatedWarningInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<(Type JobType, int EventId, string Reason), DateTimeOffset> _lastWarnings = [];

    public LogLevel LevelFor(Type jobType, int eventId, string reason)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (_lastWarnings.TryGetValue((jobType, eventId, reason), out var last) && now - last < RepeatedWarningInterval)
            {
                return LogLevel.Debug;
            }

            _lastWarnings[(jobType, eventId, reason)] = now;
            return LogLevel.Warning;
        }
    }
}
