using System.Text.Json;
using Bellhop.Nodes;

namespace Bellhop.Dashboard;

/// <summary>
/// The nodes page's JSON: of a page of node records, every node that sent a heartbeat or took a sample in the last 24
/// hours, ordered by id, with its heartbeat, its latest sample and its history in five-minute steps, and where the next
/// page starts.
/// </summary>
/// <remarks>
/// <para>
/// Only nodes with the worker send heartbeats, so a node with a record, or whose samples give a concurrency, is a worker
/// node, its heartbeat shown alive, lost (past NodeLostAfter) or stopped. A node given samples but no record is listed
/// from its samples alone, with no heartbeat, concurrency or utilisation, since it runs no job.
/// </para>
/// <para>
/// The history holds one point per five-minute step that has samples: the mean of each figure over the step's samples,
/// at the time of the last of them, so no point is placed before the window began. A day of 15-second samples is 5,760
/// per node; 288 points keep the answer small enough to send each interval.
/// </para>
/// </remarks>
internal static class NodesJson
{
    /// <summary>How far back the history reaches.</summary>
    public static readonly TimeSpan History = TimeSpan.FromHours(24);

    /// <summary>The length of the history's steps.</summary>
    public static readonly TimeSpan Step = TimeSpan.FromMinutes(5);

    /// <param name="writer">Where the JSON goes.</param>
    /// <param name="records">The node records of the dashboard's namespace.</param>
    /// <param name="samples">The samples of the last <see cref="History"/>, ordered by node and then by time.</param>
    /// <param name="now">The dashboard node's time, by which the window was taken.</param>
    /// <param name="storeNow">The store's time, by which heartbeats are judged.</param>
    /// <param name="nodeLostAfter">How long a node may go without a heartbeat before it is lost.</param>
    /// <param name="sampleInterval">How often nodes take samples.</param>
    /// <param name="next">The node id the next page starts after; null on the last page.</param>
    public static void Write(
        Utf8JsonWriter writer,
        IReadOnlyList<NodeRecord> records,
        IReadOnlyList<NodeSample> samples,
        DateTimeOffset now,
        DateTimeOffset storeNow,
        TimeSpan nodeLostAfter,
        TimeSpan sampleInterval,
        string? next)
    {
        var byNode = new SortedDictionary<string, (NodeRecord? Record, List<NodeSample> Samples)>(StringComparer.Ordinal);
        // Node ids are new at each start and records are kept, so only a heartbeat within the window, by the store's
        // clock, lists a record: otherwise every node that ever ran would stay on the page.
        foreach (var record in records.Where(record => record.LastHeartbeatAt >= storeNow - History))
        {
            byNode[record.Node] = (record, []);
        }

        foreach (var sample in samples)
        {
            if (!byNode.TryGetValue(sample.Node, out var node))
            {
                node = (null, []);
                byNode[sample.Node] = node;
            }

            node.Samples.Add(sample);
        }

        writer.WriteStartObject();
        writer.WriteString("at", now.ToUniversalTime());
        writer.WriteNumber("sampleIntervalSeconds", sampleInterval.TotalSeconds);
        writer.WriteNumber("historySeconds", History.TotalSeconds);
        writer.WriteNumber("stepSeconds", Step.TotalSeconds);
        writer.WriteStartArray("nodes");
        foreach (var (id, (record, nodeSamples)) in byNode)
        {
            writer.WriteStartObject();
            writer.WriteString("node", id);
            var latest = nodeSamples.Count == 0 ? null : nodeSamples.MaxBy(sample => sample.TakenAt);
            writer.WriteBoolean("worker", record is not null || latest?.Concurrency is not null);
            WriteHeartbeat(writer, record, storeNow, nodeLostAfter);
            WriteLatest(writer, latest);
            WriteHistory(writer, nodeSamples);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        if (next is null)
        {
            writer.WriteNull("next");
        }
        else
        {
            writer.WriteString("next", next);
        }

        writer.WriteEndObject();
    }

    private static void WriteHeartbeat(Utf8JsonWriter writer, NodeRecord? record, DateTimeOffset storeNow, TimeSpan nodeLostAfter)
    {
        if (record is null)
        {
            writer.WriteNull("heartbeat");
            return;
        }

        writer.WriteStartObject("heartbeat");
        writer.WriteString("lastAt", record.LastHeartbeatAt.ToUniversalTime());
        writer.WriteString(
            "state",
            record.StoppedAt is not null ? "stopped" : record.IsAliveAt(storeNow, nodeLostAfter) ? "alive" : "lost");
        writer.WriteEndObject();
    }

    private static void WriteLatest(Utf8JsonWriter writer, NodeSample? latest)
    {
        if (latest is null)
        {
            writer.WriteNull("latest");
            return;
        }

        writer.WriteStartObject("latest");
        writer.WriteString("takenAt", latest.TakenAt.ToUniversalTime());
        writer.WriteNumber("cpu", latest.Cpu);
        writer.WriteNumber("workingSet", latest.WorkingSet);
        writer.WriteNumber("gcHeap", latest.GcHeap);
        writer.WriteNumber("threadPoolQueue", latest.ThreadPoolQueue);
        writer.WriteNumber("inFlight", latest.InFlight);
        WriteOptional(writer, "concurrency", latest.Concurrency);
        WriteOptional(writer, "workerUtilisation", latest.WorkerUtilisation);
        writer.WriteEndObject();
    }

    private static void WriteHistory(Utf8JsonWriter writer, List<NodeSample> samples)
    {
        writer.WriteStartArray("history");
        foreach (var step in samples.GroupBy(sample => sample.TakenAt.UtcTicks / Step.Ticks).OrderBy(step => step.Key))
        {
            var utilisations = step.Where(sample => sample.WorkerUtilisation is not null).Select(sample => sample.WorkerUtilisation!.Value).ToList();
            writer.WriteStartObject();
            writer.WriteString("at", step.Max(sample => sample.TakenAt).ToUniversalTime());
            writer.WriteNumber("cpu", step.Average(sample => sample.Cpu));
            writer.WriteNumber("workingSet", step.Average(sample => (double)sample.WorkingSet));
            writer.WriteNumber("gcHeap", step.Average(sample => (double)sample.GcHeap));
            writer.WriteNumber("threadPoolQueue", step.Average(sample => (double)sample.ThreadPoolQueue));
            writer.WriteNumber("inFlight", step.Average(sample => (double)sample.InFlight));
            WriteOptional(writer, "workerUtilisation", utilisations.Count == 0 ? (double?)null : utilisations.Average());
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, double? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, int? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }
}
