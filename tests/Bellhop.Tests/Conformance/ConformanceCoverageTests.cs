using System.Collections.Concurrent;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// The conformance suite as a whole: run test by test on the in-memory store, it passes, and between its tests it calls
/// every member of the store contract.
/// </summary>
public sealed class ConformanceCoverageTests
{
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-32")]
    public async Task EverySuiteTest_PassesOnTheInMemoryStore_AndTheSuiteCallsEveryStoreMember()
    {
        var calls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        var outcomes = await ConformanceRun.RunAsync(ConformanceRun.Suites, inner => new CallCountingJobStore(inner, calls));

        foreach (var skipped in outcomes.Where(o => o.Verdict == ConformanceVerdict.Skipped))
        {
            TestContext.Current.SendDiagnosticMessage(skipped.ToString());
        }

        ConformanceRun.Suites.Should().NotBeEmpty().And.OnlyContain(s => ConformanceRun.TestsOf(s).Count > 0, "every area suite has tests");
        outcomes.Where(o => o.Verdict == ConformanceVerdict.Failed).Select(o => o.ToString()).Should()
            .BeEmpty("every suite test passes on the in-memory store, decorated or not");
        var members = typeof(IJobStore).GetMethods().Concat(typeof(IJobIndex).GetMethods()).Select(m => m.Name).Distinct(StringComparer.Ordinal);
        members.Except(calls.Keys, StringComparer.Ordinal).Should()
            .BeEmpty("at least one test of the suite calls each member of the store contract, so its documented rules are checked");
    }
}
