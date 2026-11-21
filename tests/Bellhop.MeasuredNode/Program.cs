using System.Globalization;
using Bellhop;
using Bellhop.MeasuredNode;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Hosts one worker node on PostgreSQL and answers one line for each line read from stdin, starting with the command:
//   running -> "running <the number of held jobs' handlers running now>"
//   heap    -> "heap <the GC heap after full blocking compacting collections> <the working set>", in bytes
//   stop    -> stops the host and exits 0, as stdin closing does
// It prints "ready" once the host has started. The connection string comes from the environment, never the command
// line, so it shows in no process list; options come from the command line, such as --Bellhop:Worker:Concurrency=10.
const string ConnectionVariable = "BELLHOP_MEASURED_NODE_CONNECTION";

var connectionString = Environment.GetEnvironmentVariable(ConnectionVariable);
if (string.IsNullOrWhiteSpace(connectionString))
{
    await Console.Error.WriteLineAsync($"Set {ConnectionVariable} to the connection string of the node's database.");
    return 2;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddSingleton<HeldJobs>();
builder.Services.AddBellhop(bellhop => bellhop.UsePostgres(connectionString).AddWorker().AddJob<HeldJob, HeldJobHandler>());

using var host = builder.Build();
await host.StartAsync();
var held = host.Services.GetRequiredService<HeldJobs>();
Console.WriteLine("ready");

while (await Console.In.ReadLineAsync() is { } line && line.Trim() != "stop")
{
    switch (line.Trim())
    {
        case "running":
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"running {held.Running}"));
            break;
        case "heap":
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"heap {GC.GetTotalMemory(false)} {Environment.WorkingSet}"));
            break;
        default:
            await Console.Error.WriteLineAsync($"Unknown command \"{line}\"; the commands are running, heap and stop.");
            break;
    }
}

await host.StopAsync();
return 0;
