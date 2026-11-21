using Bellhop.Execution;
using Bellhop.Jobs;
using MediatR;

namespace Bellhop.Docs.Snippets.Recipes;

#region mediatr-bridge
public sealed class MediatRBridge(ISender sender) : IJobMiddleware
{
    public async Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next)
    {
        // Not calling next ends the execution and the job succeeds: the request's MediatR handler is the job's work.
        await sender.Send(ctx.Job, ctx.CancellationToken);
    }
}

// Bellhop registers a job type only with a handler; the bridge ends every execution before it is reached.
public sealed class SentThroughMediatR<TRequest> : IJobHandler<TRequest>
    where TRequest : IJob, IBaseRequest
{
    public Task HandleAsync(TRequest job, JobContext ctx, CancellationToken ct) =>
        throw new InvalidOperationException(
            $"{typeof(TRequest).Name} is sent through MediatR; add the {nameof(MediatRBridge)} middleware for it.");
}
#endregion
