using Bellhop.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The timeout snippets that set a timeout per enqueue and per node, wrapped in methods that give them their variables.</summary>
public static class Timeouts
{
    /// <summary>Enqueues a rebuild with a timeout longer than its type's.</summary>
    /// <param name="jobs">The job client.</param>
    /// <param name="ct">Cancels the enqueue.</param>
    /// <returns>A task that completes once the job is enqueued.</returns>
    public static async Task EnqueueWithTimeoutAsync(IJobClient jobs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        #region timeout-per-enqueue
        await jobs.EnqueueAsync(new RebuildSearchIndex(), new EnqueueOptions { Timeout = TimeSpan.FromHours(2) }, ct);
        #endregion
    }

    /// <summary>Registers Bellhop with a default job timeout.</summary>
    /// <param name="builder">The application's builder.</param>
    public static void ConfigureDefault(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region timeout-default
        builder.Services.AddBellhop(bellhop => bellhop.Configure(options => options.DefaultJobTimeout = TimeSpan.FromMinutes(30)));
        #endregion
    }
}
