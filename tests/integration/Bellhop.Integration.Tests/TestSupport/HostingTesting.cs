using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.TestSupport;

public static class HostingTesting
{
    /// <summary>
    /// A host with no default configuration sources, so only what a test adds is configured, besides the canary
    /// secrets. Everything it logs is scanned for them.
    /// </summary>
    /// <param name="findings">Where the scan records what it finds; the suite's findings when null.</param>
    public static HostApplicationBuilder Builder(
        IDictionary<string, string?>? configuration = null,
        string? environment = null,
        ConcurrentQueue<string>? findings = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true, EnvironmentName = environment });
        builder.Configuration.AddInMemoryCollection(SecretScan.CanaryConfiguration);
        if (configuration is not null)
        {
            builder.Configuration.AddInMemoryCollection(configuration);
        }

        // The scan sees every level, though the host's minimum stays Information: secrets tend to leak in Debug.
        builder.Logging.AddProvider(new SecretScanningLoggerProvider(findings));
        builder.Logging.AddFilter<SecretScanningLoggerProvider>(null, LogLevel.Trace);
        return builder;
    }

    public static IHost Build(Action<BellhopBuilder>? configure = null, IDictionary<string, string?>? configuration = null)
    {
        var builder = Builder(configuration);
        builder.Services.AddBellhop(configure);
        return builder.Build();
    }

    /// <summary>Runs the options validation the host runs on start, through the contract that host calls.</summary>
    public static async Task ValidateOnStartAsync(this IHost host)
    {
#if NET11_0_OR_GREATER
        await host.Services.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(TestContext.Current.CancellationToken);
#else
        host.Services.GetRequiredService<IStartupValidator>().Validate();
        await Task.CompletedTask;
#endif
    }

    internal static BellhopHostedService Node(this IHost host) =>
        host.Services.GetServices<IHostedService>().OfType<BellhopHostedService>().Single();

    internal static bool WorkerIsRunning(this IHost host) =>
        host.Services.GetService<BellhopWorker>()?.IsRunning ?? false;
}
