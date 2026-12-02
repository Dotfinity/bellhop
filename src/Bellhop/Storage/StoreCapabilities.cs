namespace Bellhop.Storage;

/// <summary>
/// What a store can do beyond the operations every store has, as <see cref="IJobStore.GetCapabilitiesAsync"/> reports
/// it. Bellhop reads it before relying on any of them, never the store's type.
/// </summary>
[Flags]
public enum StoreCapabilities
{
    /// <summary>None of the optional capabilities.</summary>
    None = 0,

    /// <summary>A job can be created inside the application's own database transaction (<see cref="EnqueueOptions.Transaction"/>).</summary>
    TransactionalEnqueue = 1,

    /// <summary>The store wakes idle workers when work arrives, so they need not wait for the next poll.</summary>
    /// <remarks>
    /// A store that does not see the commit of the application's own transaction, such as a SQL store with Redis
    /// notifications, may not wake them for a job created inside one: the next poll finds that job.
    /// </remarks>
    PushNotifications = 2,

    /// <summary>The store keeps the results of jobs that produce one.</summary>
    ResultStorage = 4,

    /// <summary>
    /// The store keeps jobs, recurring jobs and nodes per namespace, and was created for the namespace
    /// <see cref="BellhopOptions.Namespace"/> names. A node with another namespace than the default refuses to start on a
    /// store without it.
    /// </summary>
    Namespaces = 8,
}
