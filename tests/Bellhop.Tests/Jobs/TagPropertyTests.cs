using System.Collections.Concurrent;
using Bellhop.Jobs;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Jobs.CorrelationIdTests;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// The tag property on the in-memory store: over random jobs given random tags by their options, their type's
/// attributes, enqueue middleware and their handlers, the jobs a paged query of the index by a tag returns, and the count
/// it gives, are exactly the jobs that carry the tag. The run is shared with PostgreSQL, see <see cref="TagPropertyRun"/>.
/// </summary>
public sealed class TagPropertyTests
{
    private const int _seeds = 20;

    [Fact]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "TECH-32")]
    public async Task OverRandomJobsAndTagSources_AQueryByATag_AndItsCount_GiveExactlyTheJobsCarryingIt()
    {
        var seen = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        await RandomCases.ForAllAsync(_seeds, async random =>
        {
            var run = new TagPropertyRun(random, seen);
            var store = NewStore();
            await using var node = await StartAsync(
                store, script: run.Script, worker: true, configure: b => b.Services.AddSingleton(run.Middleware));
            await run.RunAsync(
                node.Client,
                store,
                minJobs: 5,
                maxJobs: 25,
                ids => node.RunUntilAsync(() => ids.All(id => store.Job(id).State == JobState.Succeeded), "every job ran"));
        });

        foreach (var source in TagPropertyRun.Sources)
        {
            seen.GetValueOrDefault(source).Should().BeGreaterThan(20, $"every source is exercised; seen {string.Join(", ", seen)}");
        }
    }
}
