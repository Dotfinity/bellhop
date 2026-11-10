namespace Bellhop;

/// <summary>The node's lifecycle.</summary>
internal enum NodeState
{
    NotStarted,
    Starting,
    Running,
    StartupFailed,
    Stopped,
}
