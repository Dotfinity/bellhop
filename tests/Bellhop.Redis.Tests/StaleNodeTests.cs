using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Redis.Tests;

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
    private const string Lost = "node-lost";
    private const string Remover = "node-remover";

    [Fact]
    [Trait("Req", "REQ-515")]
    [Trait("Req", "REQ-533")]
    [Trait("Req", "REQ-124")]
    [Trait("Req", "REQ-205")]
    public async Task ANodeOlderThanAConfiguredStaleNodeAge_IsRemoved_AndNoLongerCountsAsARunningWorker_UntilItsNextHeartbeat()
    {
        var store = Scope.CreateStore(staleNodeAge: TimeSpan.FromMinutes(5));
        var job = (await store.CreateJobAsync(new NewJob("OnlyOnLost", "{}", "default"), "client", Ct)).JobId;
        await store.RecordHeartbeatAsync(new NodeHeartbeat(Lost, ["OnlyOnLost"], new Dictionary<string, string> { ["nightly"] = "hash-1" }), Ct);

        Scope.PassTime(TimeSpan.FromMinutes(4));
        await store.RecordHeartbeatAsync(new NodeHeartbeat(Remover, []), Ct);

        (await RegisteredAsync(store)).Should().BeEquivalentTo([Lost, Remover], "four minutes is within the configured five, though over the default 60 seconds");
        (await MarkUnroutableAsync(store)).Should().BeEmpty("the node with the job's handler still runs");

        Scope.PassTime(TimeSpan.FromMinutes(2));
        await store.RecordHeartbeatAsync(new NodeHeartbeat(Remover, []), Ct);

        (await RegisteredAsync(store)).Should().Equal([Remover], "the remover's heartbeat removed the node six minutes after its last");
        (await store.GetNodesAsync(Ct)).Should().ContainSingle().Which.Should().Match<NodeRecord>(
            n => n.Node == Remover && n.RecurringJobs.Count == 0, "the removed node's recurring jobs are no running node's");
        (await MarkUnroutableAsync(store)).Select(j => (j.Id, j.State)).Should().Equal((job, JobState.Unroutable));

        await store.RecordHeartbeatAsync(new NodeHeartbeat(Lost, ["OnlyOnLost"]), Ct);
        (await RegisteredAsync(store)).Should().BeEquivalentTo([Lost, Remover], "a removed node registers again with its next heartbeat");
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
        await store.RecordHeartbeatAsync(new NodeHeartbeat(Lost, []), Ct);

        // The calls themselves take real time on top of what passes here: well under the second left to the bound.
        Scope.PassTime(TimeSpan.FromSeconds(ageSeconds - 1));
        await store.RecordHeartbeatAsync(new NodeHeartbeat(Remover, []), Ct);
        (await RegisteredAsync(store)).Should().Contain(Lost, $"{ageSeconds - 1} seconds is within {ageSeconds}");
        (await store.GetNodesAsync(Ct)).Select(n => n.Node).Should().Contain(Lost);

        Scope.PassTime(TimeSpan.FromSeconds(2));
        (await store.GetNodesAsync(Ct)).Select(n => n.Node).Should().NotContain(Lost, "a read leaves out a node past the age before any heartbeat removes it");
        await store.RecordHeartbeatAsync(new NodeHeartbeat(Remover, []), Ct);
        (await RegisteredAsync(store)).Should().NotContain(Lost, $"{ageSeconds + 1} seconds is past {ageSeconds}");
    }

    [Fact]
    [Trait("Req", "REQ-515")]
    public async Task ANodeThatKeepsHeartbeatingWithinTheAge_IsNeverRemoved()
    {
        var store = Scope.CreateStore();
        for (var i = 0; i < 15; i++)
        {
            await store.RecordHeartbeatAsync(new NodeHeartbeat(Lost, []), Ct);
            Scope.PassTime(TimeSpan.FromSeconds(20));
            await store.RecordHeartbeatAsync(new NodeHeartbeat(Remover, []), Ct);

            (await RegisteredAsync(store)).Should().Contain(Lost, $"after {(i + 1) * 20} seconds of heartbeats 20 seconds apart");
        }
    }

    [Fact]
    [Trait("Req", "REQ-515")]
    [Trait("Req", "TECH-59")]
    public async Task ARemoverWhoseClockIsADayAhead_DoesNotRemoveANodeThatHeartbeatsOnTime()
    {
        var store = Scope.CreateStore();
        var ahead = Scope.CreateStore(clock: new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(1)));
        await store.RecordHeartbeatAsync(new NodeHeartbeat(Lost, []), Ct);

        await ahead.RecordHeartbeatAsync(new NodeHeartbeat(Remover, []), Ct);

        (await RegisteredAsync(store)).Should().BeEquivalentTo([Lost, Remover], "the age is measured on the server's clock");
        (await ahead.GetNodesAsync(Ct)).Select(n => n.Node).Should().BeEquivalentTo([Lost, Remover]);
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
        store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), 100, Remover, Ct);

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
