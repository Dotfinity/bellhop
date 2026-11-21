namespace Bellhop.Docs.GettingStarted;

/// <summary>The page's second snippet: the same registration split between a web API and a worker service.</summary>
internal static class SplitProcesses
{
    public static void Register(WebApplicationBuilder builder, WebApplication app, string connectionString)
    {
        #region split-processes
        // Web API: enqueue jobs and serve the dashboard, never run jobs
        builder.Services.AddBellhop(bellhop =>
        {
            bellhop.UsePostgres(connectionString);
            bellhop.AddJobsFromAssemblyContaining<Program>();
            bellhop.AddClient();
        });
        app.MapBellhopDashboard("/jobs").RequireAuthorization("Admins");

        // Worker service: run jobs, no dashboard
        builder.Services.AddBellhop(bellhop =>
        {
            bellhop.UsePostgres(connectionString);
            bellhop.AddJobsFromAssemblyContaining<SendWelcomeEmail>();
            bellhop.AddWorker(worker => worker.Queues = ["default", "reports"]);
        });
        #endregion
    }
}
