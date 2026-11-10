using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop;

/// <summary>
/// Runs one execution of a claimed job: a dependency-injection scope of its own, the handler resolved in it, the job
/// read from its payload and the handler called with a <see cref="JobContext"/> that the context accessor exposes.
/// </summary>
/// <remarks>
/// Only <see cref="IServiceProvider"/> and its scopes are used, so any container with an IServiceProviderFactory works.
/// The scope is created asynchronous and disposed when the execution ends, whether the handler returned or threw.
/// </remarks>
internal sealed class JobExecutor(
    IServiceScopeFactory scopes,
    JobRegistry jobs,
    JobPayloads payloads,
    JobContextAccessor accessor,
    ILoggerFactory loggers,
    ILogger<JobExecutor> logger)
{
    /// <summary>Runs the job's handler once.</summary>
    /// <returns>Null when the handler returned; otherwise why the execution failed, which is not thrown.</returns>
    public async Task<Exception?> ExecuteAsync(JobInfo job, CancellationToken ct)
    {
        if (!jobs.TryResolve(job.Name, out var registration))
        {
            return new InvalidOperationException(
                $"The store returned job {job.Id} for a claim, but this node has no handler for its name; the claim asked only for names it has.");
        }

        var metadata = jobs.GetMetadata(registration);
        var context = new JobContext(
            job.Id,
            job.Name,
            job.Attempt,
            metadata.MaxAttempts ?? JobContext.DefaultMaxAttempts,
            job.CreatedAt,
            job.ScheduledAt,
            job.Queue,
            JobContext.EmptyTags,
            parentId: null,
            batchId: null,
            correlationId: null,
            traceContext: default,
            new JobLogger(loggers.CreateLogger(registration.HandlerType.FullName ?? registration.HandlerType.Name), new JobLogScope(job.Id, job.Name, job.Attempt)),
            JobContext.DropProgress);

        // Entered before the scope exists, so services the handler's constructor resolves already see the context.
        using var current = accessor.Enter(context);
        var scope = scopes.CreateAsyncScope();
        Exception? failure = null;
        try
        {
            var handler = scope.ServiceProvider.GetRequiredService(registration.HandlerServiceType);
            var payload = payloads.Read(registration, job.Payload);
            var running = registration.HandleMethod.Invoke(handler, BindingFlags.DoNotWrapExceptions, null, [payload, context, ct], null) as Task
                ?? throw new InvalidOperationException($"The handler {registration.HandlerType.FullName} returned no task from HandleAsync.");
            await running.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        try
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The handler's outcome stands; a service that fails to dispose is the application's to fix.
            BellhopLog.ExecutionScopeDisposalFailed(logger, job.Id, job.Name, exception);
        }

        return failure;
    }
}
