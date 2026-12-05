using System.Collections.Concurrent;
using System.Diagnostics;
using Bellhop.Jobs;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Listens to the "Bellhop" activity source, and to <see cref="Application"/> for the test's own spans, records every
/// span of theirs and keeps each one that ends. Listeners are process-wide, so tests read only their own jobs' spans.
/// </summary>
internal sealed class RecordingActivityListener : IDisposable
{
    /// <summary>The name of the source tests start their own application spans from.</summary>
    public const string ApplicationSource = "Bellhop.Tests.Application";

    private readonly ActivityListener _listener;

    public RecordingActivityListener()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Bellhop" or ApplicationSource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = Stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>A source of application spans, as the code that enqueues would have.</summary>
    public static ActivitySource Application { get; } = new(ApplicationSource);

    public ConcurrentQueue<Activity> Stopped { get; } = new();

    /// <summary>The ended Bellhop spans of a job, producer first, then its executions in order.</summary>
    public IReadOnlyList<Activity> Of(JobId id) =>
        [.. Stopped.Where(a => a.Source.Name == "Bellhop" && Equals(a.GetTagItem("messaging.message.id"), id.Value)).OrderBy(a => a.Kind == ActivityKind.Producer ? 0 : 1).ThenBy(a => a.GetTagItem("bellhop.job.attempt") as int? ?? 0)];

    public Activity ProducerOf(JobId id) => Of(id).Single(a => a.Kind == ActivityKind.Producer);

    public IReadOnlyList<Activity> ExecutionsOf(JobId id) => [.. Of(id).Where(a => a.Kind == ActivityKind.Consumer)];

    /// <summary>
    /// Every text a span carries, for a scan: its names, status, trace state, tags, events with their tags, links with
    /// their tags, and baggage.
    /// </summary>
    public static string TextOf(Activity span)
    {
        static IEnumerable<string?> Tags(IEnumerable<KeyValuePair<string, object?>>? tags) =>
            (tags ?? []).SelectMany(t => new[] { t.Key, Convert.ToString(t.Value, System.Globalization.CultureInfo.InvariantCulture) });

        IEnumerable<string?> texts =
        [
            span.DisplayName,
            span.OperationName,
            span.StatusDescription,
            span.TraceStateString,
            .. Tags(span.TagObjects),
            .. span.Events.SelectMany(e => Tags(e.Tags).Prepend(e.Name)),
            .. span.Links.SelectMany(l => Tags(l.Tags)),
            .. span.Baggage.SelectMany(b => new[] { b.Key, b.Value }),
        ];
        return string.Join('\n', texts);
    }

    public void Dispose() => _listener.Dispose();
}
