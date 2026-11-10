using Bellhop.Storage;

namespace Bellhop.Hosting;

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
