using Bellhop.Jobs;

namespace Bellhop.MeasuredNode;

/// <summary>Holds its job, counted in <see cref="HeldJobs"/>, until its cancellation token is signalled.</summary>
public sealed class HeldJobHandler(HeldJobs held) : IJobHandler<HeldJob>
{
    public async Task HandleAsync(HeldJob job, JobContext ctx, CancellationToken ct)
    {
        held.Enter();
        try
        {
            var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (ct.Register(() => released.TrySetCanceled(ct)))
            {
                await released.Task;
            }
        }
        finally
        {
            held.Leave();
        }
    }
}
