using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Options;

/// <summary>The snippet that sets options in code, wrapped in a method that gives it its builder.</summary>
public static class OptionsInCode
{
    /// <summary>Registers Bellhop on PostgreSQL with a store option, two global options and the worker's options.</summary>
    /// <param name="builder">The application's builder.</param>
    public static void Register(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region options-in-code
        builder.Services.AddBellhop(bellhop => bellhop
            .UsePostgres(builder.Configuration.GetConnectionString("Default")!, store => store.Schema = "jobs")
            .Configure(options =>
            {
                options.RetentionSucceeded = TimeSpan.FromDays(1);
                options.MaxAttempts = 5;
            })
            .AddWorker(worker =>
            {
                worker.Concurrency = 8;
                worker.Queues = ["critical", "default"];
            }));
        #endregion
    }
}
