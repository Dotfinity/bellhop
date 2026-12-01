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
/// <see cref="JobContext"/> that the context accessor exposes, inside a log scope that carries the job's identity and
/// leads the lines written during the run to its captured log.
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
    PayloadMasks masks,
    BellhopRegistration bellhop,
    JobContextAccessor accessor,
    IOptions<BellhopOptions> options,
    ILoggerFactory loggers,
    TimeProvider time,
    ILogger<JobExecutor> logger)
{
    // Lazy, so a job type's filter is asked once even when its first executions start together. An answer is kept only
    // once the filters returned one.
    private readonly ConcurrentDictionary<JobRegistration, Lazy<Type[]>> _middleware = new();

    /// <summary>Runs the job's middleware and handler once.</summary>
    /// <param name="store">The store the job was claimed from, which the tags the handler adds are written to.</param>
    /// <param name="claimed">The claimed job, with the lease token its tag and progress writes present.</param>
    /// <param name="traceContext">The trace context the job's context exposes: its execution's span, when there is one.</param>
    /// <param name="runScope">
    /// The job's log scope the caller already pushed around the whole run, which the execution attaches its capture to
    /// instead of pushing a scope of its own; null to push its own.
    /// </param>
    /// <param name="ct">The token the handler is given, which its progress writes use too.</param>
    /// <returns>Why the execution failed, which is not thrown, the parameters it set, and the result it returned.</returns>
    public async Task<ExecutionOutcome> ExecuteAsync(
        IJobStore store, ClaimedJob claimed, ActivityContext traceContext, JobLogScope? runScope, CancellationToken ct)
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
        ProgressWriter progress;
        JobLogCapture? capture;
        IDisposable? logScopeEntry;
        SensitiveValueMasker? masker = null;
        try
        {
            masker = MaskerFor(registration, job);
            progress = new ProgressWriter(store, job.Id, claimed.LeaseToken, masker, logger, ct);
            capture = CaptureFor(store, claimed, registration, masker);
            var logScope = runScope ?? new JobLogScope(job.Id, job.Name, job.Attempt, job.Queue, job.CorrelationId, capture);
            var handlerLogger = loggers.CreateLogger(registration.HandlerType.FullName ?? registration.HandlerType.Name);
            context = CreateContext(
                job,
                traceContext,
                new JobLogger(handlerLogger, logScope),
                progress.ReportAsync,
                (tag, token) => store.AddJobTagAsync(job.Id, claimed.LeaseToken, tag, token));

            // One scope for the whole execution, so every line written during it, through any logger of the factory and
            // from tasks the handler starts, carries the job's identity and reaches its capture. The caller's, when it
            // pushed one, so no line carries the identity twice.
            logScopeEntry = runScope is null ? logScope.Push(handlerLogger) : runScope.Attach(capture);
        }
        catch (Exception exception)
        {
            // Returned, not thrown, so the node holds the slot until the lease ends, as for any failed execution.
            return new ExecutionOutcome(exception, Parameters: null, Masker: masker);
        }

        using var logScoped = logScopeEntry;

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

        // A report the handler did not await would otherwise race the outcome's write. Before the capture closes, so what
        // Bellhop logs about the last write is kept in the job's log.
        await progress.CloseAsync().ConfigureAwait(false);

        // Before the outcome is written, so a job's log holds every line its run kept once its attempt has ended.
        if (capture is not null)
        {
            await capture.CloseAsync().ConfigureAwait(false);
        }

        return new ExecutionOutcome(failure, context.Parameters.TakeChanges(), failure is null ? result : null, masker);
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

    /// <summary>
    /// The masker of the stored payload's [Sensitive] values, which the run's captured lines, progress messages and
    /// failure are masked by before they are stored; null when there is none.
    /// </summary>
    /// <remarks>
    /// Also null when the type's metadata or the payload cannot be read: no value can be told apart, so those texts are
    /// stored as they are, and the dashboard shows a notice in their place.
    /// </remarks>
    private SensitiveValueMasker? MaskerFor(JobRegistration registration, JobInfo job)
    {
        var mask = masks.For(registration.JobType);
        return mask.IsEmpty ? null : mask.MaskerFor(job.Payload);
    }

    /// <summary>
    /// The run's capture of log lines, which masks the [Sensitive] values of the stored payload by
    /// <paramref name="masker"/>; null when capture is off globally or for the job's type.
    /// </summary>
    private JobLogCapture? CaptureFor(IJobStore store, ClaimedJob claimed, JobRegistration registration, SensitiveValueMasker? masker)
    {
        var settings = options.Value;
        if (settings.CapturedLogLevel == LogLevel.None || jobs.GetMetadata(registration).CaptureLogs == false)
        {
            return null;
        }

        var job = claimed.Job;
        return new JobLogCapture(
            store, job.Id, claimed.LeaseToken, job.Attempt, settings.CapturedLogLevel, settings.CapturedLogLimit, masker, time, logger);
    }

    private JobContext CreateContext(
        JobInfo job,
        ActivityContext traceContext,
        ILogger jobLogger,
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
            jobLogger,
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
