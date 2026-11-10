using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Bellhop;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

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
        services.TryAddSingleton(_ => CreateDefaultSerializer());
        services.TryAddSingleton<JobPayloads>();
        services.TryAddSingleton<NodeStore>();
        services.TryAddSingleton<NodeIdentity>();
        services.TryAddSingleton<JobContextAccessor>();
        services.TryAddSingleton<IJobContextAccessor>(provider => provider.GetRequiredService<JobContextAccessor>());
        registration.AddStoreServices(services);
        services.TryAddSingleton(_ => BuildTooling.FromEntryAssembly());

        CodeOverConfiguration.Add<BellhopOptions>(
            services,
            static (configuration, options) => configuration.GetSection(BellhopOptions.SectionName).Bind(options),
            registration.OptionsInCode);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<BellhopOptions>, BellhopOptionsValidator>());

        services.AddHostedService<BellhopHostedService>();
        return registration;
    }

    // Trimmed and Native AOT applications turn reflection-based System.Text.Json off by default, and the trimmer then
    // removes this branch; an application that turns it back on accepts the reflection.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only reached when reflection-based serialization is enabled.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only reached when reflection-based serialization is enabled.")]
    [SuppressMessage("Performance", "CA1859", Justification = "Registered as the IJobSerializer contract.")]
    private static IJobSerializer CreateDefaultSerializer() =>
        JsonSerializer.IsReflectionEnabledByDefault
            ? new SystemTextJsonJobSerializer()
            : throw new InvalidOperationException(
                "Reflection-based System.Text.Json is disabled in this application (it is trimmed or compiled ahead of " +
                "time), so Bellhop has no default job serializer. Register one built from your JsonSerializerContext: " +
                "services.AddSingleton<IJobSerializer>(new SystemTextJsonJobSerializer(MyJsonContext.Default)).");
}
