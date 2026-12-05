using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Enables every instrument of the "Bellhop" meters of one host, told apart from other hosts' by the host's
/// IMeterFactory (the meter's scope), and records each measurement. Listeners are process-wide, so the scope keeps a
/// test from reading another host's measurements.
/// </summary>
internal sealed class RecordingMeterListener : IDisposable
{
    private readonly MeterListener _listener = new();

    /// <param name="scope">The host's IMeterFactory, whose meters are listened to; null for every Bellhop meter.</param>
    public RecordingMeterListener(object? scope)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Bellhop" && (scope is null || ReferenceEquals(instrument.Meter.Scope, scope)))
            {
                Instruments[instrument.Name] = instrument;
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.Start();
    }

    /// <summary>The instruments listened to, by name.</summary>
    public ConcurrentDictionary<string, Instrument> Instruments { get; } = new();

    public ConcurrentQueue<RecordedMeasurement> Measurements { get; } = new();

    /// <summary>Collects the observable gauges once, as an exporter would; their readings are added to <see cref="Measurements"/>.</summary>
    public IReadOnlyList<RecordedMeasurement> Collect()
    {
        var before = Measurements.Count;
        _listener.RecordObservableInstruments();
        return [.. Measurements.Skip(before)];
    }

    public IReadOnlyList<RecordedMeasurement> Of(string instrument) => [.. Measurements.Where(m => m.Instrument == instrument)];

    /// <summary>The sum of a counter's measurements whose tags match.</summary>
    public double Sum(string instrument, Func<RecordedMeasurement, bool>? where = null) =>
        Of(instrument).Where(m => where?.Invoke(m) ?? true).Sum(m => m.Value);

    public void Dispose() => _listener.Dispose();

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copied = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, tag) in tags)
        {
            copied[key] = tag;
        }

        Measurements.Enqueue(new RecordedMeasurement(instrument.Name, value, copied));
    }
}
