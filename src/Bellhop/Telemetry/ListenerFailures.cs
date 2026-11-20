using Bellhop.Logging;
using Microsoft.Extensions.Logging;

namespace Bellhop.Telemetry;

/// <summary>
/// Reports an exception that an application's activity or meter listener threw into Bellhop's code: the BCL passes them
/// on, and a span or a measurement must never fail a job, a claim or an enqueue. The first is a warning, the rest Debug.
/// </summary>
internal sealed class ListenerFailures(ILogger<ListenerFailures> logger)
{
    private int _warned;

    public void Report(string instrument, Exception exception)
    {
        if (Interlocked.Exchange(ref _warned, 1) == 0)
        {
            BellhopLog.TelemetryListenerFailed(logger, instrument, exception);
        }
        else
        {
            BellhopLog.TelemetryListenerStillFailing(logger, instrument, exception);
        }
    }
}
