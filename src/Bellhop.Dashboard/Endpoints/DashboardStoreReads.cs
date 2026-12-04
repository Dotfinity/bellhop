using System.Text.Json;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// How the JSON API's reads use the store: only for a request, never in the background, so a dashboard nobody views
/// adds no store load. Every read shares one failure streak, so an outage is logged once however many pages fail.
/// </summary>
/// <remarks>
/// A store that cannot be read answers 503, and a read the dashboard cannot show answers 500. Either exception goes
/// only to the log: a store's can name the database, its host or a query, which a viewer has no business seeing.
/// </remarks>
internal sealed class DashboardStoreReads(string path, NodeStore node, TimeProvider time, ILogger logger, CancellationToken stopping)
{
    /// <summary>The 500 detail.</summary>
    public const string WriteFailed = "The dashboard could not show what the store returned; see the server's log.";

    /// <summary>The 503 detail while the host shuts down.</summary>
    public const string Stopping = "The host is stopping.";

    /// <summary>The 503 detail while the node is not running.</summary>
    public const string NotRunning = "The Bellhop node is not running.";

    private readonly string _display = DashboardPath.Display(path);
    private readonly Lock _gate = new();

    // Requests read concurrently, so the streak is shared under the lock.
    private readonly FailureStreak _failures = new(time);

    /// <summary>Signalled when the host starts to stop.</summary>
    public CancellationToken HostStopping => stopping;

    /// <summary>
    /// Serves a request from the store, under a token cancelled when the client goes or the host stops: 503 when the
    /// node is not running, a read fails or the host stops; no answer when the client went.
    /// </summary>
    public async Task ServeAsync(HttpContext context, Func<IJobStore, CancellationToken, Task> serve)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        try
        {
            await serve(CurrentStore(), reading.Token).ConfigureAwait(false);
        }
        catch (StoreUnavailableException exception)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status503ServiceUnavailable, exception.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went: nobody is left to answer.
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Not a store failure, so not logged as one.
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status503ServiceUnavailable, Stopping).ConfigureAwait(false);
        }
    }

    /// <summary>The running node's store, for a read that outlasts <see cref="ServeAsync"/>'s, such as a stream's.</summary>
    /// <exception cref="StoreUnavailableException">The node is not running.</exception>
    public IJobStore CurrentStore() => node.Current ?? throw new StoreUnavailableException(NotRunning, null);

    /// <summary>
    /// Answers with the JSON <paramref name="write"/> produces, or 500 when it throws, as it does for a value from a
    /// third-party store or a newer node that this dashboard has no name for.
    /// </summary>
    public async Task RespondAsync(HttpContext context, Action<Utf8JsonWriter> write, int statusCode = StatusCodes.Status200OK)
    {
        if (TrySerialize(write) is not { } json)
        {
            await WriteFailedAsync(context).ConfigureAwait(false);
            return;
        }

        await DashboardResponses.JsonAsync(context, json, statusCode).ConfigureAwait(false);
    }

    /// <summary>The JSON <paramref name="write"/> produces; null, logged, when it throws, as <see cref="RespondAsync"/> says.</summary>
    public ReadOnlyMemory<byte>? TrySerialize(Action<Utf8JsonWriter> write)
    {
        try
        {
            return DashboardResponses.Serialize(write);
        }
        catch (Exception exception)
        {
            DashboardLog.JobsWriteFailed(logger, _display, exception);
            return null;
        }
    }

    /// <summary>The 500 a read the dashboard cannot show answers, once <see cref="TrySerialize"/> has logged why.</summary>
    public static Task WriteFailedAsync(HttpContext context) =>
        DashboardResponses.ProblemAsync(context, StatusCodes.Status500InternalServerError, WriteFailed);

    /// <exception cref="StoreUnavailableException">The store could not be read; the failure is logged.</exception>
    public async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        T value;
        try
        {
            value = await read(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Failed(exception);
            throw new StoreUnavailableException("The store could not be read.", exception);
        }

        Succeeded();
        return value;
    }

    private void Failed(Exception exception)
    {
        bool warn;
        int failedReads;
        lock (_gate)
        {
            warn = _failures.Failed();
            failedReads = _failures.Count;
        }

        if (warn)
        {
            DashboardLog.JobsReadFailed(logger, _display, failedReads, exception);
        }
        else
        {
            DashboardLog.JobsReadStillFailing(logger, _display, failedReads, exception);
        }
    }

    private void Succeeded()
    {
        int failedReads;
        lock (_gate)
        {
            failedReads = _failures.Succeeded();
        }

        if (failedReads > 0)
        {
            DashboardLog.JobsReadRecovered(logger, _display, failedReads);
        }
    }
}
