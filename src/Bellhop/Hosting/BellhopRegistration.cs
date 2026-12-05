using System.Runtime.CompilerServices;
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
    private IJobStore? _storeInstance;
    private Func<IServiceProvider, IJobStore, bool, IJobStore>? _decorate;
    private string? _decorationDescription;

    // Each wrapper the decoration created, with the store it wraps; a wrapper's entry lives as long as the wrapper.
    private readonly ConditionalWeakTable<IJobStore, IJobStore> _wrapped = [];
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
        _storeInstance = store;
        RegisterStoreInstance(services);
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
    /// Wraps the store the node uses, whichever is configured and in either order of the calls: <paramref name="decorate"/>
    /// gets the services, the store, and whether the wrapper owns the store and so disposes it. It owns a store Bellhop
    /// created; an instance the application gave to UseStore stays the application's.
    /// </summary>
    /// <exception cref="InvalidOperationException">The store is already wrapped.</exception>
    public void DecorateStore(
        IServiceCollection services, Func<IServiceProvider, IJobStore, bool, IJobStore> decorate, string description)
    {
        if (_decorate is not null)
        {
            throw new InvalidOperationException(
                $"Bellhop already wraps its store with {_decorationDescription}; it cannot also wrap it with {description}. " +
                "Configure one.");
        }

        _decorate = decorate;
        _decorationDescription = description;
        if (_storeInstance is not null)
        {
            RegisterStoreInstance(services);
        }
    }

    /// <summary>
    /// Refuses the store the node resolved when the store is to be wrapped and <paramref name="store"/> is no wrapper
    /// the decoration created: the application registered IJobStore itself, so Bellhop never created the store, and the
    /// wrapper would silently be left out.
    /// </summary>
    /// <exception cref="InvalidOperationException">The decoration was not applied to <paramref name="store"/>.</exception>
    public void RequireDecorated(IJobStore store)
    {
        if (_decorate is not null && !_wrapped.TryGetValue(store, out _))
        {
            throw new InvalidOperationException(
                $"Bellhop is configured to wrap its store with {_decorationDescription}, but the IJobStore service is " +
                $"{store.GetType().FullName}, which the application registered in its services itself, so Bellhop never " +
                "created the store and could not wrap it. Give the store to UseStore instead of registering IJobStore.");
        }
    }

    /// <summary>Whether <paramref name="store"/> is a wrapper the decoration created around an in-memory store.</summary>
    public bool WrapsInMemoryStore(IJobStore store) => _wrapped.TryGetValue(store, out var inner) && inner is InMemoryJobStore;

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
        var store = _storeFactory is null
            ? CreateInMemoryStore(services)
            : _storeFactory(services) ?? throw new InvalidOperationException(
                "The store factory given to UseStore returned null; it must return the store.");
        return _decorate is null ? store : Decorate(services, store, ownsStore: true);
    }

    /// <summary>A new in-memory store, bound to the node's namespace.</summary>
    public static InMemoryJobStore CreateInMemoryStore(IServiceProvider services) =>
        new InMemoryJobStore(services.GetRequiredService<TimeProvider>()).ForNamespace(NamespaceOf(services));

    /// <summary>
    /// Registers the application's store instance as IJobStore and IJobIndex, as itself or wrapped, unless the
    /// application registered them itself.
    /// </summary>
    private void RegisterStoreInstance(IServiceCollection services)
    {
        var store = _storeInstance!;

        // The container disposes what a factory returns, so an application's store is registered as an instance, which
        // it never disposes; a wrapper, which it does dispose, leaves the instance to the application.
        var storeService = _decorate is null
            ? ServiceDescriptor.Singleton(store)
            : ServiceDescriptor.Singleton<IJobStore>(provider => Decorate(provider, store, ownsStore: false));
        var indexService = _decorate is null
            ? ServiceDescriptor.Singleton<IJobIndex>(store)
            : ServiceDescriptor.Singleton<IJobIndex>(provider => provider.GetRequiredService<IJobStore>());
        if (Replace(services, _storeService, storeService))
        {
            _storeService = storeService;
            Replace(services, _indexService, indexService);
            _indexService = indexService;
        }
    }

    /// <summary>
    /// Wraps <paramref name="store"/>; when the wrapper cannot be created, a store it would have owned is disposed, as
    /// nothing else ever would.
    /// </summary>
    private IJobStore Decorate(IServiceProvider services, IJobStore store, bool ownsStore)
    {
        try
        {
            var wrapper = _decorate!(services, store, ownsStore) ?? throw new InvalidOperationException(
                $"Bellhop could not wrap its store with {_decorationDescription}: the wrapper's factory returned null.");
            _wrapped.AddOrUpdate(wrapper, store);
            return wrapper;
        }
        catch when (ownsStore)
        {
            switch (store)
            {
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
                case IAsyncDisposable asyncDisposable:
                    // A store that is only async-disposable; the factory that failed runs synchronously.
#pragma warning disable VSTHRD002 // The factory that failed runs synchronously.
                    asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
                    break;
            }

            throw;
        }
    }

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
