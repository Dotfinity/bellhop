using Bellhop.Storage;

namespace Bellhop.RedisNotifications.Tests.TestSupport;

/// <summary>
/// A database of its own for one test, of PostgreSQL or SQL Server, with its schema migrated: each node opens a store of
/// its own on it, as a node in another process does, and the test reads it through a store no node uses. Disposing it
/// disposes the stores, then drops the database.
/// </summary>
internal abstract class SqlDatabase : IAsyncDisposable
{
    private readonly List<IJobStore> _opened = [];

    protected SqlDatabase(IJobStore truth) => Truth = truth;

    /// <summary>The store the test reads, with no Redis: what the database holds.</summary>
    public IJobStore Truth { get; }

    /// <summary>A store of <paramref name="node"/>'s own on the database.</summary>
    public IJobStore StoreOf(string node)
    {
        var store = Open(node);
        lock (_opened)
        {
            _opened.Add(store);
        }

        return store;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var store in _opened.Prepend(Truth))
            {
                if (store is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync();
                }
            }
        }
        finally
        {
            await DropAsync();
        }
    }

    protected abstract IJobStore Open(string node);

    protected abstract ValueTask DropAsync();
}
