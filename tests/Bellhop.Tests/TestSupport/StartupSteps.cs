using System.Collections.Concurrent;
using Bellhop.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.TestSupport;

internal static class StartupSteps
{
    public static void AddStep(this IServiceCollection services, NodeStartupStage stage, ConcurrentQueue<string> events, Exception? failure = null) =>
        services.AddSingleton<INodeStartupStep>(new RecordingStep(stage, events, failure));

    public static void AddStepInEveryStage(this IServiceCollection services, ConcurrentQueue<string> events)
    {
        foreach (var stage in Enum.GetValues<NodeStartupStage>())
        {
            services.AddStep(stage, events);
        }
    }
}
