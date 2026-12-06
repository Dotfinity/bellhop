using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// The Redis node registry lets a node go once its last heartbeat is older than StaleNodeAge by the server's clock: any
/// node's heartbeat removes it, reads leave it out, and it no longer counts as a running worker for the Unroutable sweep
/// or the recurring jobs it reported. StaleNodeAge is three heartbeat intervals (LeaseDuration, 60 seconds unless that is
/// configured) unless it is configured itself, and must be positive. Time passes through the scope's clock offset, which
/// moves the store's time as the server's would, so no test waits a minute.
/// </summary>
/// <remarks>
/// A registration holds no node state: the heartbeat script reads none, so a node that is starting, running or draining
/// is kept or removed by its last heartbeat alone, as these tests show for any node.
/// </remarks>
public sealed class StaleNodeTests(RedisServer server) : RedisTest(server)
{
    private const string _lost = "node-lost";
    private const string _remover = "node-remover";

    [Fact]
    [Trait("Req", "REQ-515")]
    [Trait("Req", "REQ-533")]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-205")]
    public async Task ANodeOlderThanAConfiguredStaleNodeAge_IsRemoved_AndNoLongerCountsAsARunningWorker_UntilItsNextHeartbeat()
    {
        var store = Scope.CreateStore(staleNodeAge: TimeSpan.FromMinutes(5));
        var job = (await store.CreateJobAsync(new NewJob("OnlyOnLost", "{}", "default"), "client", Ct)).JobId;
        await store.RecordHeartbeatAsync(new NodeHeartbeat(_lost, ["OnlyOnLost"], new Dictionary<string, string> { ["nightly"] = "hash-1" }), Ct);

        Scope.PassTime(TimeSpan.FromMinutes(4));
        await store.RecordHeartbeatAsync(new NodeHeartbeat(_remover, []), Ct);

        (await RegisteredAsync(store)).Should().BeEquivalentTo([_lost, _remover], "four minutes is within the configured five, though over the default 60 seconds");
        (await MarkUnroutableAsync(store)).Should().BeEmpty("the node with the job's handler still runs");

        Scope.PassTime(TimeSpan.FromMinutes(2));
        await store.RecordHeartbeatAsync(new NodeHeartbeat(_remover, []), Ct);

        (await RegisteredAsync(store)).Should().Equal([_remover], "the remover's heartbeat removed the node six minutes after its last");
        (await store.GetNodesAsync(Ct)).Should().ContainSingle().Which.Should().Match<NodeRecord>(
            n => n.Node == _remover && n.RecurringJobs.Count == 0, "the removed node's recurring jobs are no running node's");
        (await MarkUnroutableAsync(store)).Select(j => (j.Id, j.State)).Should().Equal((job, JobState.Unroutable));

        await store.RecordHeartbeatAsync(new NodeHeartbeat(_lost, ["OnlyOnLost"]), Ct);
        (await RegisteredAsync(store)).Should().BeEquivalentTo([_lost, _remover], "a removed node registers again with its next heartbeat");
    }

    [Theory]
    [Trait("Req", "REQ-533")]
    [Trait("Req", "REQ-515")]
    [InlineData(null, 60)]
    [InlineData(30, 30)]
    public async Task WithStaleNodeAgeNotConfigured_ANodeIsKeptUpToThreeHeartbeatIntervals_AndRemovedPastThem(int? leaseSeconds, int ageSeconds)
    {
        var bellhop = leaseSeconds is { } lease ? new BellhopOptions { LeaseDuration = TimeSpan.FromSeconds(lease) } : null;
        var store = Scope.CreateStore(bellhop: bellhop);
        await store.RecordHeartbeatAsync(new NodeHeartbeat(_lost, []), Ct);
        var age = TimeSpan.FromSeconds(ageSeconds);
        var end = RedisText.Time((long)(await Server.AdminDatabase.SortedSetScoreAsync(store.Keys.Nodes, _lost))!.Value) + age;

        // A second inside the age, then a second past it, so both sides of its end are checked whenever the calls are quick.
        Scope.PassTime(age - TimeSpan.FromSeconds(1));
        var removal = await BracketAsync(store, () => store.RecordHeartbeatAsync(new NodeHeartbeat(_remover, []), Ct));
        KeptUntil(await RegisteredAsync(store), end, removal, "a heartbeat removes the nodes past the age, and only those");
        IReadOnlyList<NodeRecord> nodes = [];
        var read = await BracketAsync(store, async () => nodes = await store.GetNodesAsync(Ct));
        KeptUntil(nodes.Select(n => n.Node), end, read, "a read leaves out the nodes past the age, and only those");

        Scope.PassTime(TimeSpan.FromSeconds(2));
        read = await BracketAsync(store, async () => nodes = await store.GetNodesAsync(Ct));
        KeptUntil(nodes.Select(n => n.Node), end, read, "a read leaves out a node past the age before any heartbeat removes it");
        removal = await BracketAsync(store, () => store.RecordHeartbeatAsync(new NodeHeartbeat(_remover, []), Ct));
        KeptUntil(await RegisteredAsync(store), end, removal, "a heartbeat removes the nodes past the age");
    }

    /// <summary>The store's times read just before and just after <paramref name="call"/>, between which it took its own.</summary>
    /// <remarks>
    /// The server's clock runs on in real time while the test passes time, so a check near the age's end derives what it
    /// expects from the time the call took, not from the time passed alone.
    /// </remarks>
    private static async Task<(DateTimeOffset Before, DateTimeOffset After)> BracketAsync(RedisJobStore store, Func<Task> call)
    {
        var before = await store.GetUtcNowAsync(Ct);
        await call();
        return (before, await store.GetUtcNowAsync(Ct));
    }

    /// <summary>
    /// <see cref="_lost"/> is among <paramref name="nodes"/> when the call came no later than <paramref name="end"/>, and not
    /// when it came after; either may hold when the call's bracket spans <paramref name="end"/>.
    /// </summary>
    private static void KeptUntil(IEnumerable<string> nodes, DateTimeOffset end, (DateTimeOffset Before, DateTimeOffset After) call, string because)
    {
        if (call.After <= end)
        {
            nodes.Should().Contain(_lost, because);
        }
        else if (call.Before > end)
        {
            nodes.Should().NotContain(_lost, because);
        }
    }

    [Fact]
    [Trait("Req", "REQ-515")]
    public async Task ANodeThatKeepsHeartbeatingWithinTheAge_IsNeverRemoved()
    {
        var store = Scope.CreateStore();
        for (var i = 0; i < 15; i++)
        {
            await store.RecordHeartbeatAsync(new NodeHeartbeat(_lost, []), Ct);
            Scope.PassTime(TimeSpan.FromSeconds(20));
            await store.RecordHeartbeatAsync(new NodeHeartbeat(_remover, []), Ct);

            (await RegisteredAsync(store)).Should().Contain(_lost, $"after {(i + 1) * 20} seconds of heartbeats 20 seconds apart");
        }
    }

    [Fact]
    [Trait("Req", "REQ-515")]
    [Trait("Req", "TECH-59")]
    public async Task ARemoverWhoseClockIsADayAhead_DoesNotRemoveANodeThatHeartbeatsOnTime()
    {
        var store = Scope.CreateStore();
        var ahead = Scope.CreateStore(clock: new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(1)));
        await store.RecordHeartbeatAsync(new NodeHeartbeat(_lost, []), Ct);

        await ahead.RecordHeartbeatAsync(new NodeHeartbeat(_remover, []), Ct);

        (await RegisteredAsync(store)).Should().BeEquivalentTo([_lost, _remover], "the age is measured on the server's clock");
        (await ahead.GetNodesAsync(Ct)).Select(n => n.Node).Should().BeEquivalentTo([_lost, _remover]);
    }

    [Theory]
    [Trait("Req", "REQ-533")]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    public async Task ANonPositiveStaleNodeAge_FailsTheStart_NamingTheOption(string age)
    {
        await Scope.RemoveGenerationAsync();
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o =>
        {
            o.KeyPrefix = Scope.Prefix;
            o.StaleNodeAge = TimeSpan.Parse(age, System.Globalization.CultureInfo.InvariantCulture);
        }).AddWorker());

        var failure = await host.TryStartAsync();

        Chain(failure).OfType<OptionsValidationException>().Should().ContainSingle()
            .Which.Message.Should().Contain("RedisStoreOptions.StaleNodeAge").And.Contain("must be positive");
        (await Scope.KeysAsync()).Should().BeEmpty("the store was never used");
    }

    private async Task<IReadOnlyList<string>> RegisteredAsync(RedisJobStore store) =>
        [.. (await Server.AdminDatabase.SortedSetRangeByRankAsync(store.Keys.Nodes)).Select(n => (string)n!)];

    private static Task<IReadOnlyList<JobInfo>> MarkUnroutableAsync(RedisJobStore store) =>
        store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), 100, _remover, Ct);

    private static IEnumerable<Exception> Chain(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            yield return e;
            if (e is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.SelectMany(Chain))
                {
                    yield return inner;
                }
            }
        }
    }
}
