using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;

namespace AcceptanceApps;

/// <summary>
/// Counts the spans Bellhop's ActivitySource ends, by operation name, and the measurements its Meter records, by
/// instrument, with the BCL's own listeners: what an exporter such as OpenTelemetry's would receive.
/// </summary>
public sealed class TelemetryCounts : IDisposable
{
    private const string _source = "Bellhop";

    private readonly ConcurrentDictionary<string, int> _spans = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _measurements = new(StringComparer.Ordinal);
    private readonly ActivityListener _activities;
    private readonly MeterListener _meters;

    public TelemetryCounts()
    {
        _activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == _source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => Count(_spans, activity.OperationName),
        };
        ActivitySource.AddActivityListener(_activities);

        _meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == _source)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        _meters.SetMeasurementEventCallback<long>((instrument, _, _, _) => Count(_measurements, instrument.Name));
        _meters.SetMeasurementEventCallback<int>((instrument, _, _, _) => Count(_measurements, instrument.Name));
        _meters.SetMeasurementEventCallback<double>((instrument, _, _, _) => Count(_measurements, instrument.Name));
        _meters.Start();
    }

    /// <summary>The counts so far, as one line of JSON; the observable gauges are read first.</summary>
    public string Read()
    {
        _meters.RecordObservableInstruments();
        return JsonSerializer.Serialize(new Dictionary<string, IDictionary<string, int>>
        {
            ["spans"] = new SortedDictionary<string, int>(_spans, StringComparer.Ordinal),
            ["measurements"] = new SortedDictionary<string, int>(_measurements, StringComparer.Ordinal),
        });
    }

    public void Dispose()
    {
        _activities.Dispose();
        _meters.Dispose();
    }

    private static void Count(ConcurrentDictionary<string, int> counts, string name) => counts.AddOrUpdate(name, 1, (_, count) => count + 1);
}
