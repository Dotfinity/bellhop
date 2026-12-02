using System.Collections;
using System.Reflection;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// The in-memory store under the rule-evaluation checks, on a manual clock that time passes on exactly, for every
/// namespace at once.
/// </summary>
internal sealed class MemoryEvaluationStore : EvaluationStore
{
    public MemoryEvaluationStore() => Memory = new InMemoryJobStore(Clock);

    public ManualClock Clock { get; } = new(JobNode.Start);

    public InMemoryJobStore Memory { get; }

    public override IJobStore Store => Memory;

    public override Task<IJobStore> NamespaceAsync(string namespaceName) => Task.FromResult<IJobStore>(Memory.ForNamespace(namespaceName));

    public override Task PassTimeAsync(TimeSpan time)
    {
        Clock.Now += time;
        return Task.CompletedTask;
    }

    // The store keeps a recurring job's occurrences in a private map, which no member ever shrinks.
    public override Task RemoveOccurrencesAsync(string recurringName)
    {
        var occurrences = (IDictionary)typeof(InMemoryJobStore).GetField("_occurrences", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Memory)!;
        occurrences.Contains(recurringName).Should().BeTrue("{0} has occurrences", recurringName);
        occurrences.Remove(recurringName);
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
