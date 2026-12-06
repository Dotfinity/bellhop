using Bellhop.Execution;
using Bellhop.Jobs;
using Mediator;

namespace Bellhop.Docs.Snippets.Recipes;

#region mediator-bridge
public sealed class MediatorBridge(ISender sender) : IJobMiddleware
{
    public async Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next)
    {
        // Not calling next ends the execution and the job succeeds: the request's Mediator handler is the job's work.
        await sender.Send(ctx.Job, ctx.CancellationToken);
    }
}

// Bellhop registers a job type only with a handler; the bridge ends every execution before it is reached.
public sealed class SentThroughMediator<TRequest> : IJobHandler<TRequest>
    where TRequest : IJob, IBaseRequest
{
    public Task HandleAsync(TRequest job, JobContext ctx, CancellationToken ct) =>
        throw new InvalidOperationException(
            $"{typeof(TRequest).Name} is sent through Mediator; add the {nameof(MediatorBridge)} middleware for it.");
}
#endregion
