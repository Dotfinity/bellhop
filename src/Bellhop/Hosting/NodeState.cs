namespace Bellhop.Hosting;

/// <summary>The node's lifecycle.</summary>
internal enum NodeState
{
    NotStarted = 0,
    Starting = 1,
    Running = 2,
    StartupFailed = 3,
    Stopped = 4,

    /// <summary>The host has stopped it: it claims nothing more and gives its running jobs ShutdownTimeout to finish.</summary>
    Draining = 5,
}
