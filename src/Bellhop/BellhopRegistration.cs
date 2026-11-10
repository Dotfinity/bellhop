using Microsoft.Extensions.DependencyInjection;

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

    public JobRegistry Jobs { get; } = new();

    /// <summary>Code configuration of the options, applied over configuration in the order it was given.</summary>
    public List<Action<BellhopOptions>> OptionsInCode { get; } = [];

    public List<Action<BellhopWorkerOptions>> WorkerOptionsInCode { get; } = [];

    public bool HasClient { get; set; }

    public bool HasWorker { get; set; }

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
}
