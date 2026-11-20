namespace Bellhop.Tests.Telemetry;

/// <summary>
/// The tests that listen to the "Bellhop" activity source and meters. A listener is process-wide and changes what every
/// host in the process does (a job stores its producer span's context only while someone listens), so these tests run
/// on their own, after the tests that run in parallel.
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class TelemetryListeners;
