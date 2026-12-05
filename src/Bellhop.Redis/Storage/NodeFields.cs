namespace Bellhop.Redis.Storage;

/// <summary>The fields of a worker node's hash, as docs/redis-key-layout.md lays them out.</summary>
internal static class NodeFields
{
    /// <summary>The node's last heartbeat, in microseconds since the Unix epoch.</summary>
    public const string Heartbeat = "heartbeat";

    /// <summary>The job names the node has handlers for, packed.</summary>
    public const string Names = "names";

    /// <summary>The node's recurring jobs, packed as name and hash pairs.</summary>
    public const string Recurring = "recurring";

    /// <summary>When the node stopped cleanly; missing until it does, and again after its next heartbeat.</summary>
    public const string Stopped = "stopped";
}
