using Bellhop.Jobs;

namespace Bellhop;

/// <summary>
/// The application's own source of correlation ids: when one is registered in dependency injection, a job created
/// outside any job's execution takes its correlation id from it first, before the configured header and the current
/// Activity.
/// </summary>
/// <remarks>
/// Register it as a singleton, such as one that reads the current request's id: it is resolved from the root service
/// provider on every creating call, and a disposable transient one would be kept until the host stops. It is read once
/// per call of <see cref="IJobClient"/>, so every job of one call shares the id, and it is not read for a job created
/// during an execution or for a continuation of a job that has an id, which take that job's. It is also read with no
/// current request, for a recurring job's occurrence, for IRecurringJobManager.TriggerAsync and for jobs that background
/// code creates, and must then return null rather than throw. A value that is null, empty or white space falls through to the next source; one that is not a valid
/// correlation id (1 to 128 characters with no control character and no white space at either end) falls through too,
/// with a warning that never quotes it. An exception it throws fails the call, and nothing is stored.
/// </remarks>
public interface ICorrelationIdAccessor
{
    /// <summary>Gets the correlation id for the jobs being created now, or null when there is none.</summary>
    string? CorrelationId { get; }
}
