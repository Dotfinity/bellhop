using System.Collections;
using System.Diagnostics;
using Bellhop.Jobs;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// The spans the OpenTelemetry SDK's in-memory exporter hands over, kept under a lock: the exporter adds them on the
/// threads that end them while the test reads them.
/// </summary>
internal sealed class ExportedSpans : ICollection<Activity>
{
    private readonly Lock _gate = new();
    private readonly List<Activity> _spans = [];

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _spans.Count;
            }
        }
    }

    public bool IsReadOnly => false;

    /// <summary>The job's producer spans, by its id.</summary>
    public IReadOnlyList<Activity> ProducersOf(JobId id) => Of(id, ActivityKind.Producer);

    /// <summary>The job's execution spans, by its id.</summary>
    public IReadOnlyList<Activity> ExecutionsOf(JobId id) => Of(id, ActivityKind.Consumer);

    public void Add(Activity item)
    {
        lock (_gate)
        {
            _spans.Add(item);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _spans.Clear();
        }
    }

    public bool Contains(Activity item)
    {
        lock (_gate)
        {
            return _spans.Contains(item);
        }
    }

    public void CopyTo(Activity[] array, int arrayIndex)
    {
        lock (_gate)
        {
            _spans.CopyTo(array, arrayIndex);
        }
    }

    public bool Remove(Activity item)
    {
        lock (_gate)
        {
            return _spans.Remove(item);
        }
    }

    public IEnumerator<Activity> GetEnumerator() => Snapshot().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private List<Activity> Snapshot()
    {
        lock (_gate)
        {
            return [.. _spans];
        }
    }

    private List<Activity> Of(JobId id, ActivityKind kind) =>
        [.. Snapshot().Where(a => a.Source.Name == "Bellhop" && a.Kind == kind && Equals(a.GetTagItem("messaging.message.id"), id.Value))];
}
