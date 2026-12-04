namespace AcceptanceScenarios;

/// <summary>The handlers' log lines: the test counts runs by <see cref="Ran"/>, and reads the reporter's in the job's log.</summary>
public static partial class RunLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Running job {JobId}, attempt {Attempt}, tag {Tag}.")]
    public static partial void Ran(ILogger logger, string jobId, int attempt, string tag);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Enqueued child job {ChildId} from job {JobId}.")]
    public static partial void ChildEnqueued(ILogger logger, string childId, string jobId);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Reporting progress for {Tag}.")]
    public static partial void Reporting(ILogger logger, string tag);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "A detail of {Tag} below the capture level.")]
    public static partial void Detail(ILogger logger, string tag);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "Halfway through {Tag}.")]
    public static partial void Halfway(ILogger logger, string tag);
}
