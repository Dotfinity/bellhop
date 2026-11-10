using System.Diagnostics.CodeAnalysis;

namespace Bellhop.Execution;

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
