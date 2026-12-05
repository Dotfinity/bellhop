using Bellhop.Hosting;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Tests.Scheduling.RecurringConfiguration;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// A node whose configuration defines recurring jobs that are not valid, or take a name already used, does not start,
/// with a message that names the job and the problem; nothing is stored.
/// </summary>
public sealed class ConfiguredRecurringStartupTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, bool, string> InvalidEntries()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var (entry, problem) in new[]
        {
            ("an invalid schedule", "has an invalid schedule"),
            ("Local without a zone", "has invalid options"),
            ("Local with a zone that is not IANA", "Mars/Olympus_Mons"),
            ("an unknown setting", "\"Overlap\", which Bellhop does not read"),
            ("a job that is not registered", "which is not the job name or alias of a job type registered on this node"),
            ("an end before the start", "is before the ActiveFrom"),
        })
        {
            data.Add(entry, true, problem);
            data.Add(entry, false, problem);
        }

        return data;
    }

    [Theory]
    [Trait("Req", "REQ-210")]
    [Trait("Req", "REQ-232")]
    [MemberData(nameof(InvalidEntries))]
    public async Task AnEntryThatIsNotValid_FailsTheStart_NamingTheJobAndTheProblem_AndStoresNothing(string entry, bool worker, string problem)
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));
        var settings = Of(Plain("valid-job", "0 3 * * *"), entry switch
        {
            "an invalid schedule" => Plain("nightly-export", "0 3 * *"),
            "Local without a zone" => Plain("nightly-export", "0 3 * * *", ("TimeMode", "Local")),
            "Local with a zone that is not IANA" => Plain("nightly-export", "0 3 * * *", ("TimeMode", "Local"), ("TimeZone", "Mars/Olympus_Mons")),
            "an unknown setting" => Plain("nightly-export", "0 3 * * *", ("Overlap", "Queue")),
            "a job that is not registered" => Entry("nightly-export", ("Job", "SendInvoice"), ("Schedule", "0 3 * * *")),
            _ => Plain("nightly-export", "0 3 * * *", ("ActiveFrom", "2026-12-02T00:00:00Z"), ("ActiveUntil", "2026-12-01T00:00:00Z")),
        });
        await using var node = JobNode.Create(store, worker: worker, claims: false, configuration: settings);

        var failure = await StartFailsAsync(node);

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().StartWith("Bellhop's recurring jobs are not declared correctly: ")
            .And.Contain("The recurring job \"nightly-export\" in configuration section Bellhop:RecurringJobs ")
            .And.Contain(problem)
            .And.NotContain("valid-job", "only the entry with the problem is named");
        node.Host.Node().State.Should().Be(NodeState.StartupFailed);
        (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Should().BeEmpty("the check runs before the store is touched");
    }

    [Fact]
    [Trait("Req", "REQ-210")]
    public async Task SeveralEntriesThatAreNotValid_AreAllNamedInTheOneFailure()
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));
        await using var node = JobNode.Create(store, worker: true, claims: false, configuration: Of(Plain("first", "0 3 * *"), Entry("second", ("Job", "PlainJob"))));

        var failure = await StartFailsAsync(node);

        failure.Message.Should().Contain("\"first\"").And.Contain("\"second\"").And.Contain("has no Schedule");
    }

    [Theory]
    [Trait("Req", "REQ-236")]
    [Trait("Req", "REQ-232")]
    [InlineData(RecurringJobState.Active)]
    [InlineData(RecurringJobState.Paused)]
    public async Task AnEntryWithTheNameOfAStoredRuntimeJob_FailsTheStart_SayingItIsAlreadyDefinedAtRuntime_AndLeavesTheJob(RecurringJobState state)
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));
        var runtime = await store.AddDirectlyAsync(Declared("nightly-export", _storeNow) with { Origin = RecurringJobOrigin.Runtime, State = state, DefinitionHash = null });
        await using var node = JobNode.Create(store, worker: true, claims: false, configuration: Plain("nightly-export", "0 3 * * *"));

        var failure = await StartFailsAsync(node);

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().Contain("\"nightly-export\"").And.Contain("already defined at runtime");
        node.Host.Node().State.Should().Be(NodeState.StartupFailed);
        (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Should().Equal([runtime], "the runtime job is left as it is, and nothing is created");
    }

    [Fact]
    [Trait("Req", "REQ-210")]
    [Trait("Req", "INV-209")]
    public async Task AnEntryWithTheNameOfAJobDeclaredInCode_FailsTheStart_SayingANameIsDeclaredInOnePlace()
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));
        await using var node = JobNode.Create(
            store,
            worker: true,
            claims: false,
            configure: b => b.AddRecurring<PlainJob>("digest", Cron.Daily(6)),
            configuration: Plain("digest", "0 7 * * *"));

        var failure = await StartFailsAsync(node);

        failure.Message.Should().StartWith("Bellhop's recurring jobs are not declared correctly: ")
            .And.Contain("\"digest\" is declared both in code and in configuration section Bellhop:RecurringJobs");
        (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-210")]
    [Trait("Req", "REQ-236")]
    [Trait("Req", "REQ-232")]
    public async Task ValidEntries_PassTheChecks_AndTheNodeRunsWithThemStored()
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));
        await using var node = JobNode.Create(
            store,
            worker: true,
            claims: false,
            configuration: Of(Plain("berlin-nightly", "0 3 * * *", ("TimeMode", "Local"), ("TimeZone", "Europe/Berlin")), Plain("hourly-sync", "@every 01:00:00")));

        await node.Host.StartAsync(Ct);

        node.Host.Node().State.Should().Be(NodeState.Running);
        var stored = await ((IJobStore)store).GetRecurringJobsAsync(Ct);
        stored.Where(j => j.Origin == RecurringJobOrigin.Configuration).Select(j => j.Name).Should().BeEquivalentTo(["berlin-nightly", "hourly-sync"]);
        stored.Single(j => j.Name == "berlin-nightly").NextRunAt.Should().Be(At(2026, 11, 11, 2), "03:00 in Berlin, from the store's clock");
    }

    private static async Task<Exception> StartFailsAsync(JobNode node)
    {
        try
        {
            await node.Host.StartAsync(Ct);
        }
        catch (Exception exception)
        {
            return exception;
        }

        throw new InvalidOperationException("The host's start was expected to fail, but it succeeded.");
    }
}
