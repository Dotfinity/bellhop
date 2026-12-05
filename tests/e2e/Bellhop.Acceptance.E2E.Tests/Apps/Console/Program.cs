using AcceptanceApps;
using Bellhop;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// A console app that runs a Bellhop node while it has work to do: it builds a Generic Host, since the node is a hosted
// service, starts it, answers the commands of NodeCommands read from stdin on its own main thread, and stops
// the host at "stop" or the end of input, as a tool that runs to completion would.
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

using var host = builder.Build();

// Resolved before the start, so the telemetry listeners see the node's first spans and measurements.
var commands = host.Services.GetRequiredService<NodeCommands>();
await host.StartAsync();
Console.WriteLine("ready");

while (await Console.In.ReadLineAsync() is { } line && await commands.RunAsync(line, Console.Out, CancellationToken.None))
{
}

await host.StopAsync();
