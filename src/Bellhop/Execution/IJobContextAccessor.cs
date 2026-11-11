using Bellhop.Jobs;

namespace Bellhop.Execution;

/// <summary>
/// Gives services the context of the job execution they are running in, such as a service a handler depends on.
/// Registered as a singleton by AddBellhop.
/// </summary>
/// <remarks>
/// The context flows with the execution's async calls, as an AsyncLocal value does, and each Bellhop instance in a
/// process sees only its own executions.
/// </remarks>
public interface IJobContextAccessor
{
    /// <summary>Gets the context of the execution the caller runs in, or null outside any execution.</summary>
    JobContext? JobContext { get; }
}
