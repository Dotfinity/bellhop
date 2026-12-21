using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Bellhop.Hosting;

/// <summary>
/// What AddBellhop was told, for one service collection. Every AddBellhop call on the same services adds to it, and
/// the node reads it when the host starts.
/// </summary>
/// <remarks>Not thread-safe; it is filled while services are being registered.</remarks>
internal sealed class BellhopRegistration
{
    private Func<IServiceProvider, IJobStore>? _storeFactory;
    private string? _storeDescription;
    private ServiceDescriptor? _storeService;
    private ServiceDescriptor? _indexService;
    private long? _storePayloadHardLimit;
    private readonly List<IMappedDashboard> _dashboards = [];
    private bool _dashboardsTaken;

    public JobRegistry Jobs { get; } = new();

    /// <summary>Code configuration of the options, applied over configuration in the order it was given.</summary>
    public List<Action<BellhopOptions>> OptionsInCode { get; } = [];

    public List<Action<BellhopWorkerOptions>> WorkerOptionsInCode { get; } = [];

    /// <summary>The execution middleware, in registration order.</summary>
    public List<MiddlewareRegistration> Middleware { get; } = [];

    public bool HasClient { get; set; }

    public bool HasWorker { get; set; }

    public bool HasAlerts { get; set; }

    public bool HasHttpJobs { get; set; }

    /// <summary>Whether the default named HttpClient, which HTTP jobs and webhook channels share, is registered.</summary>
    public bool HasDefaultHttpClient { get; set; }

    /// <summary>The notification rules defined in code, in the order they were added.</summary>
    public List<NotificationRule> NotificationRules { get; } = [];

    /// <summary>The notification channels defined in code, in the order they were added.</summary>
    public List<NotificationChannel> NotificationChannels { get; } = [];

    /// <summary>
    /// Whether the worker's services and startup steps are registered for a caller that drives them itself, a test
    /// harness: the node then starts none of the worker's loops.
    /// </summary>
    public bool IsDrivenByCaller { get; set; }

    /// <summary>Whether an enqueue runs its job in the enqueue call (Inline execution).</summary>
    public bool RunsJobsInline { get; set; }

    /// <summary>Whether a store was given with UseStore or UseInMemoryStore, rather than left to the in-memory default.</summary>
    public bool HasConfiguredStore => _storeFactory is not null;

    /// <summary>
    /// Registers the store as IJobStore and IJobIndex, unless the application registered them itself. The container
    /// creates the store when the node first resolves it, for the node's namespace (<see cref="BellhopOptions.Namespace"/>),
    /// and disposes it with the host.
    /// </summary>
    public void AddStoreServices(IServiceCollection services)
    {
        _storeService = ServiceDescriptor.Singleton<IJobStore>(CreateStore);
        _indexService = ServiceDescriptor.Singleton<IJobIndex>(provider => provider.GetRequiredService<IJobStore>());
        services.TryAdd(_storeService);
        services.TryAdd(_indexService);
    }

    /// <summary>
    /// Uses a store the application created and owns. An in-memory store is bound to the node's namespace, so hosts
    /// given one instance under different namespaces share it; any other instance was created for its namespace.
    /// </summary>
    public void UseStore(IServiceCollection services, IJobStore store, string description)
    {
        if (store is InMemoryJobStore inMemory)
        {
            // A factory, as the namespace is read from the options. The container disposes what a factory returns, which
            // an in-memory store is not, so the application's instance is still never disposed.
            UseStore(provider => inMemory.ForNamespace(NamespaceOf(provider)), description);
            return;
        }

        UseStore(_ => store, description);

        // The container disposes what a factory returns, so an application's store is registered as an instance,
        // which it never disposes. A store the application registered itself keeps its registrations.
        if (Replace(services, _storeService, ServiceDescriptor.Singleton(store)))
        {
            Replace(services, _indexService, ServiceDescriptor.Singleton<IJobIndex>(store));
        }
    }

    public void UseStore(Func<IServiceProvider, IJobStore> factory, string description)
    {
        if (_storeFactory is not null)
        {
            throw new InvalidOperationException(
                $"Bellhop already uses {_storeDescription}; it cannot also use {description}. Configure one store.");
        }

        _storeFactory = factory;
        _storeDescription = description;
    }

    /// <summary>
    /// Uses the store the factory creates, with its own default for <see cref="BellhopOptions.PayloadHardLimit"/>, which
    /// a store that keeps payloads in memory sets lower than the core's 1 MB.
    /// </summary>
    public void UseStore(Func<IServiceProvider, IJobStore> factory, string description, long defaultPayloadHardLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(defaultPayloadHardLimit, 1);
        UseStore(factory, description);
        _storePayloadHardLimit = defaultPayloadHardLimit;
    }

    /// <summary>
    /// Sets the configured store's defaults on the options. It runs before the configuration binding and every code
    /// configuration, so a configured value wins, and reads the store when the options are built, so the order of the
    /// registration calls does not matter.
    /// </summary>
    public void ApplyStoreDefaults(BellhopOptions options)
    {
        if (_storePayloadHardLimit is { } limit)
        {
            options.PayloadHardLimit = limit;
        }
    }

    /// <summary>
    /// Adds a dashboard the application mapped. Dashboards are mapped after the services are built, while the
    /// application is configured, so this one method is locked against the node's start.
    /// </summary>
    /// <exception cref="InvalidOperationException">The node has already started, so it would never check the dashboard.</exception>
    public void AddDashboard(IMappedDashboard dashboard)
    {
        lock (_dashboards)
        {
            if (_dashboardsTaken)
            {
                throw new InvalidOperationException(
                    "MapBellhopDashboard was called after the Bellhop node started, so the node cannot check who may use " +
                    "the dashboard. Map the dashboard before the host starts.");
            }

            _dashboards.Add(dashboard);
        }
    }

    /// <summary>The dashboards mapped so far, so that a new one can share what the host's dashboards share.</summary>
    public IReadOnlyList<IMappedDashboard> MappedDashboards()
    {
        lock (_dashboards)
        {
            return [.. _dashboards];
        }
    }

    /// <summary>The dashboards mapped so far, for the node's start; a dashboard mapped later is refused.</summary>
    public IReadOnlyList<IMappedDashboard> TakeDashboards()
    {
        lock (_dashboards)
        {
            _dashboardsTaken = true;
            return [.. _dashboards];
        }
    }

    /// <summary>Creates the configured store, or the in-memory store when none was configured.</summary>
    public IJobStore CreateStore(IServiceProvider services)
    {
        if (_storeFactory is null)
        {
            return CreateInMemoryStore(services);
        }

        return _storeFactory(services) ?? throw new InvalidOperationException(
            "The store factory given to UseStore returned null; it must return the store.");
    }

    /// <summary>A new in-memory store, bound to the node's namespace.</summary>
    public static InMemoryJobStore CreateInMemoryStore(IServiceProvider services) =>
        new InMemoryJobStore(services.GetRequiredService<TimeProvider>()).ForNamespace(NamespaceOf(services));

    private static string NamespaceOf(IServiceProvider services) =>
        services.GetRequiredService<IOptions<BellhopOptions>>().Value.Namespace;

    private static bool Replace(IServiceCollection services, ServiceDescriptor? registered, ServiceDescriptor replacement)
    {
        var index = registered is null ? -1 : services.IndexOf(registered);
        if (index >= 0)
        {
            services[index] = replacement;
        }

        return index >= 0;
    }
}
