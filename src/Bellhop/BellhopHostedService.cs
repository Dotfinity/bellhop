using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop;

/// <summary>
/// The Bellhop node, as the one hosted service AddBellhop registers. Nothing touches the store before the host starts
/// it: the store is created here, not when services are registered or the host is built.
/// </summary>
internal sealed class BellhopHostedService(
    BellhopRegistration registration,
    BuildTooling buildTooling,
    IServiceProvider services,
    ILogger<BellhopHostedService> logger) : IHostedService
{
    private BellhopWorker? _worker;

    /// <summary>The store the node works against, once it has started.</summary>
    public IJobStore? Store { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (buildTooling.Tool is { } tool)
        {
            BellhopLog.BuildToolingDetected(logger, tool);
            return;
        }

        BellhopLog.NodeStarting(logger);
        try
        {
            var problems = registration.Jobs.FindConfigurationProblems();
            if (problems.Count > 0)
            {
                throw new InvalidOperationException($"Bellhop's jobs are not registered correctly: {string.Join(" ", problems)}");
            }

            Store = services.GetRequiredService<IJobStore>();

            if (registration.HasWorker)
            {
                _worker = services.GetRequiredService<BellhopWorker>();
                await _worker.StartAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        // Only a cancellation the host asked for is not a failure; a client's timeout also surfaces as one.
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            BellhopLog.NodeStartFailed(logger, exception);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Store is null)
        {
            return;
        }

        BellhopLog.NodeStopping(logger);
        if (_worker is not null)
        {
            await _worker.StopAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
