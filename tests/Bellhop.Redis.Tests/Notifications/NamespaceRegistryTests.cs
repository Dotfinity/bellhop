using Bellhop.Notifications;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// The register of namespaces is read back from the server, so an entry no store would record (one that is no valid
/// namespace, written by something else on the server) is passed over: a rule evaluation reads no key under it.
/// </summary>
public sealed class NamespaceRegistryTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-58")]
    public async Task ARegistryEntryThatIsNoValidNamespace_IsPassedOver_ByARuleEvaluation()
    {
        var store = Scope.CreateStore();
        await store.MigrateAsync(Ct);
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "deep"), "client", Ct);
        await Server.AdminDatabase.SetAddAsync(Scope.Prefix + "{_shared}:namespaces", "x}:{y");
        var lease = (await store.TakeNotificationLeaseAsync("a1", TimeSpan.FromDays(1), Ct))!;
        var rule = new NotificationRule { Name = "depth", Trigger = NotificationTrigger.QueueDepth, Channel = "ops", Threshold = 0 };

        var result = await store.EvaluateNotificationRuleAsync(
            lease.Token,
            new NotificationEvaluation { Rule = rule, MaxDeliveriesPerCooldown = 1000, NodeLostAfter = TimeSpan.FromMinutes(5), MaxFirings = 1000 },
            Ct);

        result!.Deliveries.Select(d => d.Subject).Should().Equal("deep");
        (await Scope.RecordedAsync()).Should().NotContain(l => l.Text.Contains("{x}", StringComparison.Ordinal), "no key under the entry was read");
    }
}
