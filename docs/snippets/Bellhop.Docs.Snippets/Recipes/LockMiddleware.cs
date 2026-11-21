using System.Reflection;
using Bellhop.Execution;
using Medallion.Threading;

namespace Bellhop.Docs.Snippets.Recipes;

#region lock-middleware
public sealed class LockMiddleware(IDistributedLockProvider locks) : IJobMiddleware
{
    public async Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next)
    {
        var attribute = ctx.JobType.GetCustomAttribute<LockAttribute>();
        if (attribute is null)
        {
            await next(ctx);
            return;
        }

        await using var handle = await locks.AcquireLockAsync(
            attribute.Name, TimeSpan.FromSeconds(attribute.TimeoutSeconds), ctx.CancellationToken);
        await next(ctx);
    }
}
#endregion
