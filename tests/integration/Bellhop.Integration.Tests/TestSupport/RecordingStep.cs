using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>A startup step that records that it ran, and fails when given a failure.</summary>
internal sealed class RecordingStep(NodeStartupStage stage, ConcurrentQueue<string> events, Exception? failure = null) : INodeStartupStep
{
    public NodeStartupStage Stage => stage;

    public Task RunAsync(IJobStore? store, CancellationToken ct)
    {
        events.Enqueue($"step {stage}");
        return failure is null ? Task.CompletedTask : Task.FromException(failure);
    }
}
