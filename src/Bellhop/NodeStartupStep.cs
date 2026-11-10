namespace Bellhop;

/// <summary>Where a startup step runs in the node's start.</summary>
internal enum NodeStartupStage
{
    /// <summary>With option validation, before the node connects to the store.</summary>
    NeedsNoStore,

    /// <summary>
    /// After the schema check and before any migration or write. The store may be one or more versions older than
    /// expected, because it is not migrated yet.
    /// </summary>
    ReadsStoredData,

    /// <summary>Last, on a worker node whose schema is accepted with no migration pending: writes recurring definitions.</summary>
    Reconcile,
}

/// <summary>
/// A check or step that runs while the node starts, at its stage's place in the order. Registered in DI; steps of
/// one stage run in registration order.
/// </summary>
internal interface INodeStartupStep
{
    NodeStartupStage Stage { get; }

    /// <summary>Runs the step. Throwing fails the host's start, with the exception's message.</summary>
    /// <param name="store">The node's store; null in <see cref="NodeStartupStage.NeedsNoStore"/>.</param>
    /// <param name="ct">Cancels the start.</param>
    Task RunAsync(IJobStore? store, CancellationToken ct);
}

/// <summary>The node's lifecycle.</summary>
internal enum NodeState
{
    NotStarted,
    Starting,
    Running,
    StartupFailed,
    Stopped,
}
