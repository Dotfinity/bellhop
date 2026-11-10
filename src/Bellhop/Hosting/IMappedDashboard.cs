namespace Bellhop.Hosting;

/// <summary>
/// A dashboard the application mapped on its endpoints. It is mapped after the services are built, so it cannot be a
/// startup step in DI; the node checks it with the steps that need no store.
/// </summary>
internal interface IMappedDashboard
{
    /// <summary>Decides who may do what on the dashboard. Throwing fails the host's start, with the exception's message.</summary>
    /// <returns>How the startup summary describes the dashboard: its path and access.</returns>
    Task<string> CheckAsync(CancellationToken ct);

    /// <summary>Called just before the node is marked running: logs what the access decision grants and starts serving.</summary>
    void Open();
}
