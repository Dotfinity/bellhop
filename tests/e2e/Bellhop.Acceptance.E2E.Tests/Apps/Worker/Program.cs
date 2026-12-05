using AcceptanceApps;
using AcceptanceWorker;
using Bellhop;

// A worker service: the Generic Host runs until it is stopped, and Bellhop's node runs in it as a hosted service. The
// commands of NodeCommands arrive on stdin, read by a hosted service of the application's.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddBellhop(bellhop =>
{
    bellhop.UsePostgres(builder.Configuration.GetConnectionString("Bellhop")!);
    bellhop.AddJobsFromAssemblyContaining<Ping>();
    bellhop.AddWorker();
});
builder.Services.AddHealthChecks().AddBellhopHealthCheck();

builder.Services.AddSingleton<TelemetryCounts>();
builder.Services.AddSingleton<NodeCommands>();
builder.Services.AddHostedService<StdinCommands>();

builder.Build().Run();
