using System.Diagnostics;
using Bellhop.Tests.Jobs;

namespace Bellhop.Tests.Telemetry;

/// <summary>
/// The correlation id a job created with no parent captures from the caller's current Activity, with a listener on the
/// "Bellhop" source, so Bellhop's own producer span exists while the job is created. Apart from CorrelationIdTests
/// because a listener is process-wide, and the tests that run in parallel assume none.
/// </summary>
[Collection(typeof(TelemetryListeners))]
public sealed class CorrelationCaptureSpanTests
{
    private const string _hex32 = "^[0-9a-f]{32}$";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-168")]
    public async Task TheCapture_IsMadeBeforeBellhopsProducerSpanStarts_SoItIsNotThatSpansTrace()
    {
        using var spans = new RecordingActivityListener();
        var store = CorrelationIdTests.NewStore();
        await using var node = await CorrelationIdTests.StartAsync(store);
        Activity.Current = null;

        var id = (await node.Client.EnqueueAsync(new PlainJob("ada", 1), ct: Ct)).JobId;

        var job = store.Job(id);
        job.TraceParent.Should().NotBeNull("the listener samples the producer span, whose context the job carries");
        var producerTrace = job.TraceParent!.Split('-')[1];
        job.CorrelationId.Should().MatchRegex(_hex32).And.NotBe(producerTrace, "the caller had no Activity; Bellhop's own span is not the caller's");
    }
}
