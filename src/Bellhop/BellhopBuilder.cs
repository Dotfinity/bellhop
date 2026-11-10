using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Bellhop;

/// <summary>
/// Configures Bellhop inside <c>AddBellhop</c>: the store, the options, the client, the worker and the jobs.
/// Registering does no I/O; the store is first used when the host starts.
/// </summary>
/// <remarks>
/// Every <c>AddBellhop</c> call on the same services configures the same Bellhop, so modules can each add their jobs.
/// Not thread-safe; configure Bellhop while services are being registered.
/// </remarks>
public sealed class BellhopBuilder
{
    private readonly BellhopRegistration _registration;

    internal BellhopBuilder(IServiceCollection services, BellhopRegistration registration)
    {
        Services = services;
        _registration = registration;
    }

    /// <summary>The services Bellhop is registered in, for store packages and extensions.</summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Sets options in code. They are applied after the <c>Bellhop</c> configuration section is bound, so a value
    /// set here wins over configuration, whichever was added first.
    /// </summary>
    /// <param name="configure">Sets the options.</param>
    /// <returns>This builder.</returns>
    public BellhopBuilder Configure(Action<BellhopOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _registration.OptionsInCode.Add(configure);
        return this;
    }

    /// <summary>
    /// Uses the store the factory creates. The factory runs when the host starts, never while services are
    /// registered. Bellhop uses one store: configuring a second one throws.
    /// </summary>
    /// <param name="factory">Creates the store from the application's services.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public BellhopBuilder UseStore(Func<IServiceProvider, IJobStore> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _registration.UseStore(factory, "a store from a factory");
        return this;
    }

    /// <summary>
    /// Uses the given store. Nodes share an <see cref="InMemoryJobStore"/> by being given the same instance. The
    /// application owns the instance and disposes it. Bellhop uses one store: configuring a second one throws.
    /// </summary>
    /// <param name="store">The store.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public BellhopBuilder UseStore(IJobStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _registration.UseStore(_ => store, $"the store instance {store.GetType().FullName}");
        return this;
    }

    /// <summary>
    /// Uses a new <see cref="InMemoryJobStore"/>, which is also what Bellhop uses when no store is configured. Its
    /// contents last as long as the host.
    /// </summary>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public BellhopBuilder UseInMemoryStore()
    {
        _registration.UseStore(
            static services => new InMemoryJobStore(services.GetRequiredService<TimeProvider>()), "the in-memory store");
        return this;
    }

    /// <summary>
    /// Registers <see cref="IJobClient"/> for application code. A node with the client only creates jobs; it never
    /// runs them. Calling it again changes nothing.
    /// </summary>
    /// <returns>This builder.</returns>
    public BellhopBuilder AddClient()
    {
        _registration.HasClient = true;
        Services.TryAddSingleton<IJobClient, JobClient>();
        return this;
    }

    /// <summary>
    /// Registers the worker, which runs jobs from its queues and the background duties, and the client, because
    /// handlers enqueue jobs. The worker options are read from the <c>Bellhop:Worker</c> configuration section; values
    /// set by <paramref name="configure"/> win over it. Calling it again adds to the same worker's configuration.
    /// </summary>
    /// <param name="configure">Sets the worker options in code, or null for configuration and defaults only.</param>
    /// <returns>This builder.</returns>
    public BellhopBuilder AddWorker(Action<BellhopWorkerOptions>? configure = null)
    {
        if (!_registration.HasWorker)
        {
            _registration.HasWorker = true;
            var inCode = _registration.WorkerOptionsInCode;
            Services.AddOptions<BellhopWorkerOptions>().ValidateOnStart();
            Services.AddSingleton<IConfigureOptions<BellhopWorkerOptions>>(services =>
                new CodeOverConfiguration<BellhopWorkerOptions>(
                    services.GetService<IConfiguration>(),
                    static (configuration, options) => configuration.GetSection(BellhopWorkerOptions.SectionName).Bind(options),
                    inCode));
            Services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<BellhopWorkerOptions>, BellhopWorkerOptionsValidator>());
            Services.TryAddSingleton<BellhopWorker>();
        }

        if (configure is not null)
        {
            _registration.WorkerOptionsInCode.Add(configure);
        }

        return AddClient();
    }
}
