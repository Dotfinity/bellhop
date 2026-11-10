using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Bellhop;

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

    public JobRegistry Jobs { get; } = new();

    /// <summary>Code configuration of the options, applied over configuration in the order it was given.</summary>
    public List<Action<BellhopOptions>> OptionsInCode { get; } = [];

    public List<Action<BellhopWorkerOptions>> WorkerOptionsInCode { get; } = [];

    public bool HasClient { get; set; }

    public bool HasWorker { get; set; }

    /// <summary>Whether a store was given with UseStore or UseInMemoryStore, rather than left to the in-memory default.</summary>
    public bool HasConfiguredStore => _storeFactory is not null;

    /// <summary>
    /// Registers the store as IJobStore and IJobIndex, unless the application registered them itself. The container
    /// creates the store when the node first resolves it and disposes it with the host.
    /// </summary>
    public void AddStoreServices(IServiceCollection services)
    {
        _storeService = ServiceDescriptor.Singleton<IJobStore>(CreateStore);
        _indexService = ServiceDescriptor.Singleton<IJobIndex>(provider => provider.GetRequiredService<IJobStore>());
        services.TryAdd(_storeService);
        services.TryAdd(_indexService);
    }

    /// <summary>Uses a store the application created and owns.</summary>
    public void UseStore(IServiceCollection services, IJobStore store, string description)
    {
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

    /// <summary>Creates the configured store, or the in-memory store when none was configured.</summary>
    public IJobStore CreateStore(IServiceProvider services)
    {
        if (_storeFactory is null)
        {
            return new InMemoryJobStore(services.GetRequiredService<TimeProvider>());
        }

        return _storeFactory(services) ?? throw new InvalidOperationException(
            "The store factory given to UseStore returned null; it must return the store.");
    }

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
