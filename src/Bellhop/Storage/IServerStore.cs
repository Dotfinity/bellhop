namespace Bellhop.Storage;

/// <summary>
/// A store that runs on a server it checks before it works on it, such as the Redis store: the node puts the server in
/// its startup summary and the health check reads it on every run.
/// </summary>
/// <remarks>Optional: the node and the health check look for it on the store and skip it on a store without it.</remarks>
internal interface IServerStore
{
    /// <summary>
    /// The server the store found on its current connection, such as "Valkey 8.1.4"; null until it has checked one. Never
    /// holds a connection string or a secret, as it goes into the startup summary.
    /// </summary>
    string? DescribeServer();

    /// <summary>What one health-check run reports about the server: data to show, and a reason to report Degraded.</summary>
    /// <param name="ct">The run's token, which ends at its deadline.</param>
    /// <exception cref="StoreServerRefusedException">The store reached its server and refuses it.</exception>
    Task<StoreServerReading> ReadServerAsync(CancellationToken ct);

    /// <summary>
    /// The node is about to mark itself running: from now on a server the store would refuse at startup is reported, and
    /// refused only when the store cannot work on it at all. A store no node runs keeps the startup rules.
    /// </summary>
    void NodeRunning();
}
