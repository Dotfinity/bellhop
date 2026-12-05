using System.Collections.Immutable;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.JobLinks;
using Bellhop.Dashboard.Views;

namespace Bellhop.Dashboard.Streaming;

/// <summary>
/// What one job's stream sends for each read of the job: a <c>job</c> event, its detail without the log, the first time
/// and whenever its bytes changed; then a <c>log</c> event the first time, with every stored line, and whenever lines
/// were added, with only those, or the log was cut. Not safe for concurrent use; a stream reads from one tick at a time.
/// </summary>
internal sealed class JobStreamUpdates(JobMasking texts, ShownJobLink? link, DashboardStoreReads reads)
{
    private static readonly ImmutableArray<byte> _jobEvent = DashboardEventStream.EventHeader("job");
    private static readonly ImmutableArray<byte> _logEvent = DashboardEventStream.EventHeader("log");

    private ReadOnlyMemory<byte>? _sentJob;
    private int _sentLines;
    private bool? _sentTruncated;

    /// <summary>
    /// The events <paramref name="view"/> calls for, in the order they are sent, and none when nothing changed; null when
    /// the dashboard cannot write what the store returned, which <see cref="DashboardStoreReads.TrySerialize"/> logged.
    /// </summary>
    public IReadOnlyList<(ImmutableArray<byte> Header, ReadOnlyMemory<byte> Data)>? Next(JobView view)
    {
        if (reads.TrySerialize(writer => JobJson.WriteDetail(writer, view, DashboardJobs.MaxChildren, texts, link, withLog: false)) is not { } job)
        {
            return null;
        }

        var lines = view.Log.Lines.Count;
        ReadOnlyMemory<byte>? log = null;
        if (_sentTruncated is null || lines != _sentLines || view.Log.Truncated != _sentTruncated)
        {
            // A store that returns fewer lines than were sent no longer holds the ones the page shows: it gets them all again.
            var from = lines < _sentLines ? 0 : _sentLines;
            log = reads.TrySerialize(writer => JobJson.WriteLogUpdate(writer, view.Log, from, texts));
            if (log is null)
            {
                return null;
            }
        }

        var events = new List<(ImmutableArray<byte>, ReadOnlyMemory<byte>)>(2);
        if (_sentJob is not { } sent || !job.Span.SequenceEqual(sent.Span))
        {
            events.Add((_jobEvent, job));
            _sentJob = job;
        }

        if (log is { } update)
        {
            events.Add((_logEvent, update));
            _sentLines = lines;
            _sentTruncated = view.Log.Truncated;
        }

        return events;
    }
}
