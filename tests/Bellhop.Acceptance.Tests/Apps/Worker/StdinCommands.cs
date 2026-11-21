using AcceptanceApps;

namespace AcceptanceWorker;

/// <summary>
/// Prints <c>ready</c> once the host has started, then answers the commands read from stdin until <c>stop</c> or the
/// end of input, which stop the application.
/// </summary>
public sealed class StdinCommands(NodeCommands commands, IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource();
        using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        {
            await started.Task.WaitAsync(stoppingToken);
        }

        await Console.Out.WriteLineAsync("ready");

        // Console reads block whatever the token says, so they run off the host's threads and a stop does not wait for one.
        var reading = Task.Run(
            async () =>
            {
                while (await Console.In.ReadLineAsync(stoppingToken) is { } line && await commands.RunAsync(line, Console.Out, stoppingToken))
                {
                }
            },
            stoppingToken);

        try
        {
            await reading.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        lifetime.StopApplication();
    }
}
