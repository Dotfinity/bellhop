using Bellhop.Storage;

namespace Bellhop.Docs.Snippets.Conformance;

/// <summary>
/// Stands in for the store author's own test helper, which the conformance page does not show: an empty database with
/// the store's schema in place, the store opened on it, and SQL to it. It lets the page's adapter compile; it never runs.
/// </summary>
public abstract class MyStoreDatabase : IAsyncDisposable
{
    /// <summary>The store under test, opened on the database.</summary>
    public abstract IJobStore Store { get; }

    /// <summary>Creates an empty database with the store's schema and opens the store on it with <paramref name="clock"/>.</summary>
    /// <param name="clock">The clock every store opened on the database reads.</param>
    /// <param name="ct">Cancels the creation.</param>
    /// <returns>The database.</returns>
    /// <exception cref="NotSupportedException">Always: the page only compiles against it.</exception>
    public static Task<MyStoreDatabase> CreateAsync(TimeProvider clock, CancellationToken ct) =>
        throw new NotSupportedException("The conformance page's stand-in for a store's own test database.");

    /// <summary>Opens another store on the database with connections of its own; the database disposes it.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The store.</returns>
    public abstract Task<IJobStore> OpenStoreAsync(CancellationToken ct);

    /// <summary>Runs a statement with its interpolated values as parameters.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="ct">Cancels the statement.</param>
    /// <returns>How many rows it changed.</returns>
    public abstract Task<int> ExecuteAsync(FormattableString sql, CancellationToken ct);

    /// <summary>Runs a query with its interpolated values as parameters and reads its first column.</summary>
    /// <param name="sql">The query.</param>
    /// <param name="ct">Cancels the query.</param>
    /// <returns>Each row's first column.</returns>
    public abstract Task<IReadOnlyList<string>> QueryAsync(FormattableString sql, CancellationToken ct);

    /// <summary>Drops the database.</summary>
    /// <returns>A task that completes once it is dropped.</returns>
    public abstract ValueTask DisposeAsync();
}
