using System.Diagnostics;
using Bellhop.Logging;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Jobs;

/// <summary>
/// Captures the correlation id of a job created with no parent to take one from: the first valid value of the
/// application's <see cref="ICorrelationIdAccessor"/>, the configured request header, the current Activity's trace, or
/// else a new random id of the same shape as a trace id.
/// </summary>
/// <remarks>
/// A source that yields nothing falls through to the next; one that yields an invalid value falls through with a warning
/// that names the source and the problem, never the value, which may be a client's header text. An exception thrown by
/// the accessor or the header reader propagates, so the creating call stores nothing.
/// </remarks>
internal sealed class CorrelationCapture(IServiceProvider services, IOptions<BellhopOptions> options, ILogger<CorrelationCapture> logger)
{
    /// <summary>
    /// The correlation id for the jobs of one creating call. Call it in the caller's flow before any Bellhop span starts,
    /// so the current Activity is the caller's. A configured header always has a reader: the node's start checks it.
    /// </summary>
    public string Capture()
    {
        if (services.GetService<ICorrelationIdAccessor>() is { } accessor &&
            Accept(accessor.CorrelationId, nameof(ICorrelationIdAccessor)) is { } accessed)
        {
            return accessed;
        }

        if (options.Value.CorrelationIdHeader is { } header &&
            Accept(services.GetRequiredService<IRequestHeaders>().GetValue(header), $"request header {header}") is { } fromHeader)
        {
            return fromHeader;
        }

        // A hierarchical Activity has no trace id; its root id is what its whole tree shares.
        var current = Activity.Current;
        var traced = current?.IdFormat == ActivityIdFormat.W3C ? current.TraceId.ToHexString() : current?.RootId;
        return Accept(traced, "current Activity") ?? ActivityTraceId.CreateRandom().ToHexString();
    }

    /// <summary>Whether the services can read a request header, so a configured header can be honoured.</summary>
    public static bool HasHeaderReader(IServiceProvider services) =>
        services.GetService<IServiceProviderIsService>() is { } registered
            ? registered.IsService(typeof(IRequestHeaders))
            : services.GetService<IRequestHeaders>() is not null;

    /// <summary>The value when it is a valid correlation id; null when it is missing, blank or, logged, invalid.</summary>
    private string? Accept(string? value, string source)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (NewJob.FindIdentifierProblem(value, NewJob.MaxCorrelationIdLength) is { } problem)
        {
            BellhopLog.CorrelationIdSourceRejected(logger, source, problem);
            return null;
        }

        return value;
    }
}
