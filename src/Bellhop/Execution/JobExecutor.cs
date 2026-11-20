using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Execution;

/// <summary>
/// Runs one execution of a claimed job: a dependency-injection scope of its own, the job read from its payload, the
/// execution middleware registered for its type and then its handler, all resolved in that scope, with a
/// <see cref="JobContext"/> that the context accessor exposes.
/// </summary>
/// <remarks>
/// Only <see cref="IServiceProvider"/> and its scopes are used, so any container with an IServiceProviderFactory works.
/// The scope is created asynchronous and disposed when the execution ends, whether the handler returned or threw.
/// </remarks>
internal sealed class JobExecutor(
    IServiceScopeFactory scopes,
    JobRegistry jobs,
    JobPayloads payloads,
    IJobSerializer serializer,
    BellhopRegistration bellhop,
    JobContextAccessor accessor,
    ILoggerFactory loggers,
    ILogger<JobExecutor> logger)
{
    // Lazy, so a job type's filter is asked once even when its first executions start together. An answer is kept only
    // once the filters returned one.
    private readonly ConcurrentDictionary<JobRegistration, Lazy<Type[]>> _middleware = new();

    /// <summary>Runs the job's middleware and handler once, exposing the trace context stored on the job.</summary>
    /// <param name="job">The claimed job.</param>
    /// <param name="reportProgress">Takes each progress report the handler makes through its context.</param>
    /// <param name="ct">The token the handler is given.</param>
    /// <returns>Why the execution failed, which is not thrown, and the parameters it set.</returns>
    public Task<ExecutionOutcome> ExecuteAsync(JobInfo job, Func<double, string?, Task> reportProgress, CancellationToken ct) =>
        ExecuteAsync(job, ReadTraceContext(job), reportProgress, ct);

    /// <summary>Runs the job's middleware and handler once.</summary>
    /// <param name="job">The claimed job.</param>
    /// <param name="traceContext">The trace context the job's context exposes: its execution's span, when there is one.</param>
    /// <param name="reportProgress">Takes each progress report the handler makes through its context.</param>
    /// <param name="ct">The token the handler is given.</param>
    /// <returns>Why the execution failed, which is not thrown, and the parameters it set.</returns>
    public async Task<ExecutionOutcome> ExecuteAsync(
        JobInfo job, ActivityContext traceContext, Func<double, string?, Task> reportProgress, CancellationToken ct)
    {
        if (!jobs.TryResolve(job.Name, out var registration))
        {
            return new ExecutionOutcome(
                new InvalidOperationException(
                    $"The store returned job {job.Id} for a claim, but this node has no handler for its name; the claim asked only for names it has."),
                Parameters: null);
        }

        JobContext context;
        try
        {
            context = CreateContext(job, registration, traceContext, reportProgress);
        }
        catch (Exception exception)
        {
            // Returned, not thrown, so the node holds the slot until the lease ends, as for any failed execution.
            return new ExecutionOutcome(exception, Parameters: null);
        }

        // Entered before the scope exists, so services the handler's constructor resolves already see the context.
        using var current = accessor.Enter(context);
        var scope = scopes.CreateAsyncScope();
        Exception? failure = null;
        try
        {
            var payload = payloads.Read(registration, job.Payload);
            var execution = new JobExecutionContext(context, registration.JobType, payload, scope.ServiceProvider, ct);
            var handlerCalled = false;
            JobExecutionDelegate pipeline = ctx =>
            {
                handlerCalled = true;
                return RunHandlerAsync(registration, ctx);
            };

            var middleware = MiddlewareFor(registration);
            for (var i = middleware.Length - 1; i >= 0; i--)
            {
                pipeline = Wrap(middleware[i], pipeline);
            }

            await pipeline(execution).ConfigureAwait(false);
            if (!handlerCalled)
            {
                BellhopLog.HandlerNotCalled(logger, job.Id, job.Name);
            }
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

        return new ExecutionOutcome(failure, context.Parameters.TakeChanges());
    }

    private JobContext CreateContext(
        JobInfo job, JobRegistration registration, ActivityContext traceContext, Func<double, string?, Task> reportProgress)
    {
        return new JobContext(
            job.Id,
            job.Name,
            job.Attempt,
            job.MaxAttempts,
            job.CreatedAt,
            job.ScheduledAt,
            job.Queue,
            JobContext.EmptyTags,
            job.ParentId,
            batchId: null,
            correlationId: null,
            new JobParameters(serializer, ReadStoredParameters(job)),
            traceContext,
            new JobLogger(loggers.CreateLogger(registration.HandlerType.FullName ?? registration.HandlerType.Name), new JobLogScope(job.Id, job.Name, job.Attempt)),
            reportProgress);
    }

    // Another writer may have stored entries no store can keep. Kept, they would be written back with any parameter the
    // run sets, and the store would refuse that success write every time.
    private IReadOnlyDictionary<string, string> ReadStoredParameters(JobInfo job)
    {
        if (job.Parameters is not { } stored)
        {
            return JobParameters.None;
        }

        var valid = new Dictionary<string, string>(StringComparer.Ordinal);
        var dropped = 0;
        foreach (var (key, value) in stored)
        {
            if (key is null || value is null || JobParameters.FindKeyProblem(key) is not null || JobParameters.FindValueProblem(value) is not null)
            {
                dropped++;
                continue;
            }

            valid[key] = value;
        }

        if (dropped > 0)
        {
            BellhopLog.StoredParametersInvalid(logger, job.Id, dropped);
        }

        return valid;
    }

    private static Task RunHandlerAsync(JobRegistration registration, JobExecutionContext ctx)
    {
        var handler = ctx.Services.GetRequiredService(registration.HandlerServiceType);
        return registration.HandleMethod.Invoke(handler, BindingFlags.DoNotWrapExceptions, null, [ctx.Job, ctx.Context, ctx.CancellationToken], null) as Task
            ?? throw new InvalidOperationException($"The handler {registration.HandlerType.FullName} returned no task from HandleAsync.");
    }

    // Resolved when the execution reaches it, so a middleware that cannot be created fails through the ones around it.
    private static JobExecutionDelegate Wrap(Type middlewareType, JobExecutionDelegate next) =>
        ctx =>
        {
            var middleware = (IJobMiddleware)ctx.Services.GetRequiredService(middlewareType);
            return middleware.InvokeAsync(ctx, next)
                ?? throw new InvalidOperationException($"The execution middleware {middlewareType.FullName} returned no task from InvokeAsync.");
        };

    private Type[] MiddlewareFor(JobRegistration registration)
    {
        var filtered = _middleware.GetOrAdd(
            registration,
            r => new Lazy<Type[]>(() => [.. bellhop.Middleware.Where(m => m.AppliesTo?.Invoke(r.JobType) ?? true).Select(m => m.Type)]));
        try
        {
            return filtered.Value;
        }
        catch
        {
            // A Lazy keeps the exception, so without this one failure of a filter would fail every later execution.
            _middleware.TryRemove(new KeyValuePair<JobRegistration, Lazy<Type[]>>(registration, filtered));
            throw;
        }
    }

    /// <summary>The trace context stored on the job; the default, logged, when another writer stored an invalid one.</summary>
    public ActivityContext ReadTraceContext(JobInfo job)
    {
        if (job.TraceParent is null)
        {
            return default;
        }

        if (TraceContextText.TryParse(job.TraceParent, job.TraceState, out var context))
        {
            return context;
        }

        BellhopLog.StoredTraceContextInvalid(logger, job.Id);
        return default;
    }
}
