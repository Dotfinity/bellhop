namespace Bellhop.Scheduling;

/// <summary>
/// A recurring pass, or the application of a reloaded configuration, that did all it could and left some jobs behind:
/// every other job was reconciled first, and each inner exception names a schedule that could not be evaluated or a job
/// the store refused to add.
/// </summary>
/// <remarks>
/// An <see cref="AggregateException"/>, as it was before it had a type of its own, so callers that catch or log one see
/// no change; the heartbeat duty tells it from any other failure of the pass, which may reconcile nothing.
/// </remarks>
internal sealed class RecurringJobsLeftException(string message, IEnumerable<Exception> innerExceptions)
    : AggregateException(message, innerExceptions);
