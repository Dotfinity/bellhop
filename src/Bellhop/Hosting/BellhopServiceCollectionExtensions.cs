using Bellhop;
using Bellhop.Events;
using Bellhop.Execution;
using Bellhop.Health;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

#pragma warning disable IDE0130 // In the namespace it extends, so AddBellhop needs no using.
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers Bellhop with dependency injection.</summary>
public static class BellhopServiceCollectionExtensions
{
    /// <summary>
    /// Registers Bellhop and its hosted service, which starts the node when the host starts. Add the client, the
    /// worker and the jobs in <paramref name="configure"/>; with no store configured, the in-memory store is used.
    /// Registering does no I/O.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="configure">Configures Bellhop; every call on the same services configures the same Bellhop.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddBellhop(this IServiceCollection services, Action<BellhopBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var registration = Find(services) ?? Register(services);
        configure?.Invoke(new BellhopBuilder(services, registration));
        return services;
    }

    private static BellhopRegistration? Find(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(BellhopRegistration) && descriptor.ImplementationInstance is BellhopRegistration found)
            {
                return found;
            }
        }

        return null;
    }

    private static BellhopRegistration Register(IServiceCollection services)
    {
        var registration = new BellhopRegistration();
        services.AddSingleton(registration);
        services.AddSingleton(registration.Jobs);

#pragma warning disable RS0030 // The one default clock: an application's or a test's TimeProvider registration wins.
        services.TryAddSingleton(TimeProvider.System);
#pragma warning restore RS0030
        services.TryAddSingleton(_ => DefaultJobSerializer.Create());
        services.TryAddSingleton<JobPayloads>();
        services.TryAddSingleton<PayloadMasks>();
        services.TryAddSingleton<NodeStore>();
        services.TryAddSingleton<NodeIdentity>();
        services.TryAddSingleton<JobContextAccessor>();
        services.TryAddSingleton<IJobContextAccessor>(provider => provider.GetRequiredService<JobContextAccessor>());
        services.TryAddSingleton<JobCompletions>();
        services.TryAddSingleton<JobEventDispatcher>();
        services.TryAddSingleton<ContinuationReporter>();
        services.TryAddSingleton<CorrelationCapture>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INodeStartupStep, CorrelationHeaderCheck>());
        services.TryAddSingleton<HealthSignals>();
        services.TryAddSingleton<DeclaredRecurringJobs>();

        // Read through IOptionsMonitor, so a reload applies; BellhopOptions themselves are read once, at start.
        KeyedConfigurationSource<RecurringJobsConfiguration>.Register(services, RecurringJobsConfiguration.SectionPath);
        services.TryAddSingleton<RecurringOccurrences>();
        services.TryAddSingleton<RecurringMissReports>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INodeStartupStep, RecurringDefinitionCheck>());
        services.TryAddSingleton<ClockSkewMonitor>();
        services.TryAddSingleton<NodeSampler>();
        services.TryAddSingleton<ListenerFailures>();
        services.TryAddSingleton<BellhopTracing>();
        services.TryAddSingleton<QueueDepths>();
        services.AddMetrics();
        services.TryAddSingleton<BellhopMetrics>();

        // Captures the lines written during job runs. The application's logger factory creates it, so it takes no services;
        // logging itself is the host's, as for every logger Bellhop uses.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, JobLogCaptureProvider>());
        registration.AddStoreServices(services);
        services.TryAddSingleton(_ => BuildTooling.FromEntryAssembly());

        CodeOverConfiguration.Add<BellhopOptions>(
            services,
            static (configuration, options) => configuration.GetSection(BellhopOptions.SectionName).Bind(options),
            registration.OptionsInCode);

        // Ahead of the configuration binding, which CodeOverConfiguration put first, so a configured value wins over it.
        services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<BellhopOptions>>(
            new ConfigureOptions<BellhopOptions>(registration.ApplyStoreDefaults)));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<BellhopOptions>, BellhopOptionsValidator>());

        services.AddHostedService<BellhopHostedService>();
        return registration;
    }
}
