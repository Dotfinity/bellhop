namespace Bellhop.Storage;

/// <summary>
/// Store calls made for an application, by the job client and the managers, whose failures are logged before they are
/// thrown on.
/// </summary>
internal static class StoreCalls
{
    /// <summary>Whether the exception is the caller's own cancellation, which is not a store failure and is not logged.</summary>
    public static bool IsCallersCancellation(Exception exception, CancellationToken ct) =>
        exception is OperationCanceledException && ct.IsCancellationRequested;

    /// <summary>
    /// Makes the call, and logs what it throws before throwing it on, unless it is the caller's cancellation or
    /// <paramref name="isRejection"/> picks it out.
    /// </summary>
    /// <param name="call">The store call.</param>
    /// <param name="logFailure">Logs a failure.</param>
    /// <param name="ct">The caller's token.</param>
    /// <param name="isRejection">Picks out what is thrown without the log entry, such as the caller's mistake; null for none.</param>
    public static async Task<T> LoggedAsync<T>(
        Func<Task<T>> call, Action<Exception> logFailure, CancellationToken ct, Func<Exception, bool>? isRejection = null)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallersCancellation(exception, ct) && isRejection?.Invoke(exception) != true)
        {
            logFailure(exception);
            throw;
        }
    }
}
