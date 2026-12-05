using Bellhop.Jobs;
using Bellhop.SqlServer.Tests.TestSupport;

namespace Bellhop.RedisNotifications.Tests;

/// <summary>
/// Two nodes on one SQL Server database with UseRedisNotifications through a Redis outage (see
/// <see cref="SqlOutageTests"/>), and the scenario of a Redis outage under hybrid notifications.
/// </summary>
public sealed class SqlServerOutageTests(SqlServerServer server, DedicatedRedisServer redis) : SqlOutageTests(redis), IClassFixture<DedicatedRedisServer>
{
    /// <summary>
    /// Scenario: a SQL Server store with UseRedisNotifications; Redis goes down; a job is enqueued on node A. Node B
    /// picks it up within PollInterval by polling SQL Server, and no job state was read from Redis: up to the outage the
    /// nodes sent Redis only their notification commands, during it Redis could not be read, and it came back empty.
    /// </summary>
    [Fact]
    [Trait("Req", "SCN-502")]
    [Trait("Req", "REQ-517")]
    [Trait("Req", "INV-501")]
    public async Task HybridNotificationsSurviveARedisOutage()
    {
        SkipUnlessContainer();
        await using var db = await CreateDatabaseAsync();
        using var recording = new RedisRecording(Redis);
        var prefix = NotifiedNodes.Prefix();
        var (nameA, nameB) = (prefix + "a", prefix + "b");
        await using var b = await NotifiedNodes.StartWorkerAsync(db.StoreOf("b"), NotifiedNodes.Connection(Redis, nameB), prefix);
        await using var a = await NotifiedNodes.StartClientAsync(db.StoreOf("a"), NotifiedNodes.Connection(Redis, nameA), prefix);
        await NotifiedNodes.UntilWaitingAsync(b);
        var waits = b.Store.WorkWaits;
        var warmUp = await NotifiedNodes.EnqueueAsync(a, 0);
        await NotifiedNodes.UntilSucceededAsync(db.Truth, warmUp);

        // Woken for the warm-up, B ran it and waits again, its poll's timer started.
        await NotifiedNodes.UntilWaitingAsync(b, waits);

        await Redis.StopAsync();
        JobId id;
        try
        {
            var upToTheOutage = recording.RecordedSoFar();
            upToTheOutage.Should().Contain(l => l.Name == nameA && l.Line.Command == "PUBLISH", "A published before the outage");
            upToTheOutage.Should().Contain(l => l.Name == nameB && l.Line.Command == "SUBSCRIBE", "B listened before the outage");
            NotificationCommands.Violations(upToTheOutage, n => n == nameA || n == nameB, prefix).Should().BeEmpty("no job state was read from Redis");

            id = await NotifiedNodes.EnqueueAsync(a, 1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            (await db.Truth.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, "the job is stored in SQL Server while Redis is down");

            b.Clock.Advance(b.PollInterval);

            await NotifiedNodes.UntilSucceededAsync(db.Truth, id);
        }
        finally
        {
            await Redis.StartAgainAsync();
            recording.Restarted();
        }

        (await NotifiedNodes.ClaimedByAsync(db.Truth, id)).Should().Be(b.Id, "B claimed it from SQL Server at its next poll");
        b.Host.WorkerIsRunning().Should().BeTrue();
        (await Redis.AdminServer.DatabaseSizeAsync()).Should().Be(0, "Redis came back empty, and the nodes wrote nothing to it since");
        NotificationCommands.Violations(await recording.LinesAsync(), n => n == nameA || n == nameB, prefix).Should().BeEmpty();
    }

    private protected override Task<SqlDatabase> CreateDatabaseAsync() => SqlServerDatabase.CreateAsync(server);
}
