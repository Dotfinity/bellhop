namespace Bellhop.Hosting;

/// <summary>Where a startup step runs in the node's start.</summary>
internal enum NodeStartupStage
{
    /// <summary>With option validation, before the node connects to the store.</summary>
    NeedsNoStore = 0,

    /// <summary>
    /// After the schema check and before any migration or write. The store may be one or more versions older than
    /// expected, because it is not migrated yet.
    /// </summary>
    ReadsStoredData = 1,

    /// <summary>Last, on a worker node whose schema is accepted with no migration pending: writes recurring definitions.</summary>
    Reconcile = 2,
}
