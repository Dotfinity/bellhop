using System.Diagnostics.CodeAnalysis;

namespace Bellhop;

/// <summary>
/// Runs code around the handler of every execution, or of the job types it is registered for, such as logging,
/// tenancy, locks or metrics. Register it with <see cref="BellhopBuilder.UseMiddleware{TMiddleware}()"/>.
/// </summary>
/// <remarks>
/// <para>
/// Middleware is resolved from the execution's dependency-injection scope each time an execution reaches it, so it
/// shares scoped services with the handler; it runs in registration order, the first registered outermost.
/// </para>
/// <para>
/// An exception it throws, or lets through from <c>next</c>, fails the execution as one thrown by the handler does. A
/// middleware that returns without calling <c>next</c> ends the execution without running the handler, and the job is
/// then marked succeeded; throw to fail it instead.
/// </para>
/// </remarks>
public interface IJobMiddleware
{
    /// <summary>Runs this middleware's part of one execution.</summary>
    /// <param name="ctx">The execution.</param>
    /// <param name="next">Runs the rest of the pipeline: the next middleware, or the handler after the last one.</param>
    /// <returns>A task that completes when this middleware's part is done.</returns>
    [SuppressMessage("Naming", "CA1716", Justification = "The specification names the parameter next, as ASP.NET Core's middleware does.")]
    Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next);
}

/// <summary>Runs the rest of an execution's pipeline.</summary>
/// <param name="ctx">The execution.</param>
/// <returns>A task that completes when the rest of the pipeline is done.</returns>
[SuppressMessage("Naming", "CA1711", Justification = "The specification names it, after ASP.NET Core's RequestDelegate.")]
public delegate Task JobExecutionDelegate(JobExecutionContext ctx);

/// <summary>One execution of a job, as execution middleware sees it.</summary>
public sealed class JobExecutionContext
{
    internal JobExecutionContext(JobContext context, Type jobType, object job, IServiceProvider services, CancellationToken cancellationToken)
    {
        Context = context;
        JobType = jobType;
        Job = job;
        Services = services;
        CancellationToken = cancellationToken;
    }

    /// <summary>Gets the context the handler receives.</summary>
    public JobContext Context { get; }

    /// <summary>Gets the job's per-job parameters, the same instance the handler reads through its context.</summary>
    public JobParameters Parameters => Context.Parameters;

    /// <summary>Gets the registered job type, the one middleware is filtered by.</summary>
    public Type JobType { get; }

    /// <summary>Gets the job, read from its stored payload.</summary>
    public object Job { get; }

    /// <summary>Gets the services of the execution's dependency-injection scope, which the handler is resolved from.</summary>
    public IServiceProvider Services { get; }

    /// <summary>Gets the token the handler receives.</summary>
    public CancellationToken CancellationToken { get; }
}
