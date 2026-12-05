namespace Bellhop.Tests.TestSupport;

/// <summary>One measurement a <see cref="RecordingMeterListener"/> received.</summary>
internal sealed record RecordedMeasurement(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags)
{
    public object? Tag(string name) => Tags.GetValueOrDefault(name);
}
