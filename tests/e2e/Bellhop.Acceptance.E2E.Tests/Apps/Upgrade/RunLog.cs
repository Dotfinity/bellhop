using Microsoft.Extensions.Logging;

namespace AcceptanceUpgrade;

/// <summary>The line every handler logs as its run starts, which the test counts runs by.</summary>
public static partial class RunLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Running job {JobId}, attempt {Attempt}, tag {Tag}.")]
    public static partial void Ran(ILogger logger, string jobId, int attempt, string tag);
}
