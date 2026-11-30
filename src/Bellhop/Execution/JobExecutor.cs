using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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
    IOptions<BellhopOptions> options,
    ILoggerFactory loggers,
    ILogger<JobExecutor> logger)
{
    // Lazy, so a job type's filter is asked once even when its first executions start together. An answer is kept only
    // once the filters returned one.
    private readonly ConcurrentDictionary<JobRegistration, Lazy<Type[]>> _middleware = new();

    /// <summary>Runs the job's middleware and handler once.</summary>
    /// <param name="store">The store the job was claimed from, which the tags the handler adds are written to.</param>
    /// <param name="claimed">The claimed job, with the lease token its tag writes present.</param>
    /// <param name="traceContext">The trace context the job's context exposes: its execution's span, when there is one.</param>
    /// <param name="reportProgress">Takes each progress report the handler makes through its context.</param>
    /// <param name="ct">The token the handler is given.</param>
    /// <returns>Why the execution failed, which is not thrown, the parameters it set, and the result it returned.</returns>
    public async Task<ExecutionOutcome> ExecuteAsync(
        IJobStore store, ClaimedJob claimed, ActivityContext traceContext, Func<double, string?, Task> reportProgress, CancellationToken ct)
    {
        var job = claimed.Job;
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
            context = CreateContext(
                job, registration, traceContext, reportProgress, (tag, token) => store.AddJobTagAsync(job.Id, claimed.LeaseToken, tag, token));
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
        StoredResult? result = null;
        try
        {
            var payload = payloads.Read(registration, job.Payload);
            var execution = new JobExecutionContext(context, registration.JobType, payload, scope.ServiceProvider, ct);
            Task? handled = null;
            JobExecutionDelegate pipeline = ctx => handled = RunHandlerAsync(registration, ctx);

            var middleware = MiddlewareFor(registration);
            for (var i = middleware.Length - 1; i >= 0; i--)
            {
                pipeline = Wrap(middleware[i], pipeline);
            }

            await pipeline(execution).ConfigureAwait(false);
            if (handled is null)
            {
                BellhopLog.HandlerNotCalled(logger, job.Id, job.Name);
            }
            else if (registration is { ResultGetter: { } getter, ResultType: { } resultType } && handled.IsCompletedSuccessfully)
            {
                // Before the scope is disposed: the result may use the run's scoped services.
                result = SerializeResult(job, getter, resultType, handled);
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

        return new ExecutionOutcome(failure, context.Parameters.TakeChanges(), failure is null ? result : null);
    }

    /// <summary>
    /// The handler's result as a store keeps it: serialized, or only the mark that it was larger than
    /// <see cref="BellhopOptions.ResultSizeLimit"/>; null, logged, when the serializer cannot write it, as the work was
    /// done and running it again would do it twice.
    /// </summary>
    private StoredResult? SerializeResult(JobInfo job, MethodInfo getter, Type resultType, Task handled)
    {
        try
        {
            var value = getter.Invoke(handled, BindingFlags.DoNotWrapExceptions, null, null, null);
            // A replaced serializer may break its contract and write null, which is read as an empty result.
            var json = (value is null ? "null" : serializer.Serialize(value, resultType)) ?? string.Empty;

            // A result no store can keep would fail the success write on every try, and the job would run again. The
            // problem gives a position, never the text.
            if (StoreText.FindProblem(json, int.MaxValue, allowBlank: false) is { } problem)
            {
                BellhopLog.JobResultNotSerialized(logger, job.Id, job.Name, $"{serializer.GetType().FullName}: {problem.TrimEnd('.')}");
                return null;
            }

            var size = (long)Encoding.UTF8.GetByteCount(json);
            return size > options.Value.ResultSizeLimit ? StoredResult.Dropped(size) : StoredResult.Of(json);
        }
        catch (Exception exception)
        {
            // Described, not attached: the serializer's message can quote the result, which is application data.
            BellhopLog.JobResultNotSerialized(logger, job.Id, job.Name, JobPayloads.Describe(exception));
            return null;
        }
    }

    private JobContext CreateContext(
        JobInfo job,
        JobRegistration registration,
        ActivityContext traceContext,
        Func<double, string?, Task> reportProgress,
        Func<string, CancellationToken, Task<bool>> storeTag)
    {
        return new JobContext(
            job.Id,
            job.Name,
            job.Attempt,
            job.MaxAttempts,
            job.CreatedAt,
            job.ScheduledAt,
            job.Queue,
            job.Tags ?? JobTags.None,
            job.ParentId,
            job.BatchId,
            job.CorrelationId,
            new JobParameters(serializer, ReadStoredParameters(job)),
            traceContext,
            new JobLogger(loggers.CreateLogger(registration.HandlerType.FullName ?? registration.HandlerType.Name), new JobLogScope(job.Id, job.Name, job.Attempt)),
            reportProgress,
            storeTag);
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
