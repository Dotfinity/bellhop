using Bellhop.SqlServer.Schema;
using Bellhop.Throttling;
using Microsoft.Extensions.Logging;

namespace Bellhop.SqlServer.Tests.Locking;

/// <summary>
/// A change of the controls, made in a transaction the store opens under the controls lock, is run again when SQL Server
/// chooses it as a deadlock's victim. Each deadlock here is made by a session of the test, at a higher deadlock priority:
/// it holds the row the change reads or writes, then asks for the controls lock the waiting change holds.
/// </summary>
public sealed class StoreTransactionDeadlockTests(SqlServerServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Changes => ["maintenance", "queue pause", "throttle"];

    [Theory]
    [MemberData(nameof(Changes))]
    [Trait("Req", "TECH-40")]
    public async Task AControlsChangeChosenAsADeadlocksVictim_IsRunAgain(string change)
    {
        await using var db = await server.CreateDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        await using var store = db.CreateStore(loggerFactory: loggers);
        await store.MigrateAsync(Ct);

        var (hold, call, operation) = change switch
        {
            "maintenance" => (
                "UPDATE bellhop.store_state SET maintenance_on = 1 - maintenance_on;",
                (Func<Task<bool>>)(() => store.SetMaintenanceAsync(true, Ct)),
                "maintenance change"),
            "queue pause" => (
                "INSERT INTO bellhop.queues (name, is_paused) VALUES (N'default', 0);",
                () => store.SetQueuePausedAsync("default", true, Ct),
                "queue change"),
            _ => (
                "INSERT INTO bellhop.throttles ([key], concurrency_key_max) VALUES (N'tenant', 1);",
                () => store.SetConcurrencyKeyMaxAsync("tenant", 2, Ct),
                "throttle change"),
        };

        var changed = await DeadlockVictim.OnceAsync(
            db,
            hold,
            $"EXEC sp_getapplock @Resource = N'{AppLockResource.Controls("bellhop")}', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = -1;",
            call);

        changed.Should().BeTrue("the session's row was rolled back before the change ran again");
        DeadlockVictim.Retried(logs).Should().Equal([operation]);
        var controls = await store.GetProcessingControlsAsync(Ct);
        switch (change)
        {
            case "maintenance":
                controls.MaintenanceOn.Should().BeTrue();
                break;
            case "queue pause":
                controls.Queues.Should().ContainSingle().Which.IsPaused.Should().BeTrue();
                break;
            default:
                (await store.GetThrottlesAsync(Ct)).Should().ContainSingle().Which.ConcurrencyKeyMax.Should().Be(2);
                break;
        }
    }
}
