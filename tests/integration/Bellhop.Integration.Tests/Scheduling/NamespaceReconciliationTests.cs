using Bellhop.Hosting;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Scheduling.RecurringConfiguration;
using static Bellhop.Tests.Scheduling.RecurringTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// A running worker node of namespace orders declares recurring jobs "alpha" and "zeta", and the store refuses "alpha"
/// because namespace billing holds the name: recurring job names are unique across the store. The refusal holds up
/// neither "zeta", which sorts after it, nor the node: the pass stores the rest, reports the refusal as a failed
/// reconciliation naming "alpha", and adds "alpha" at a later pass once billing removed it. (A node that meets the
/// refusal while it starts fails its start, see <see cref="Hosting.NamespaceHostTests"/>.)
/// </summary>
public sealed class NamespaceReconciliationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "REQ-205")]
    public async Task APeriodicPass_WhoseDeclaredJobAnotherNamespaceHolds_StillAddsTheOthers_ReportsTheRefusal_AndAddsItOnceTheNameIsFree()
    {
        var (orders, billing) = Stores();
        await using var node = await JobNode.StartAsync(
            orders,
            worker: true,
            claims: false,
            configure: bellhop => bellhop
                .AddRecurring("alpha", "0 * * * *", new PlainJob("alpha", 1))
                .AddRecurring("zeta", "0 * * * *", new PlainJob("zeta", 1)),
            configuration: Namespace(),
            attributedJob: false);
        await node.RunHeartbeatsAsync();
        (await orders.GetRecurringJobsAsync(Ct)).Select(j => j.Name).Should().Equal("alpha", "zeta");

        // Both leave orders, as an operator's removal would, and billing takes "alpha" meanwhile.
        await orders.EditDirectlyAsync("alpha", _ => null);
        await orders.EditDirectlyAsync("zeta", _ => null);
        var held = await billing.AddDirectlyAsync(Declared("alpha", JobNode.Start, job: new PlainJob("billing", 1)));
        await node.RunHeartbeatsAsync();

        (await orders.GetRecurringJobsAsync(Ct)).Select(j => j.Name).Should().Equal(["zeta"], "the refused \"alpha\" does not hold up \"zeta\", which sorts after it");
        (await billing.GetRecurringJobsAsync(Ct)).Should().Equal([held], "billing's job is as billing left it");
        AssertRefusalReported(node);
        node.Host.Node().State.Should().Be(NodeState.Running, "a refused job does not stop a running node");

        await billing.EditDirectlyAsync("alpha", _ => null);
        await node.RunHeartbeatsAsync();

        (await orders.GetRecurringJobsAsync(Ct)).Select(j => (j.Name, j.Origin)).Should().Equal(
            [("alpha", RecurringJobOrigin.Code), ("zeta", RecurringJobOrigin.Code)], "a later pass adds \"alpha\" once billing removed it");
        node.Logged("RecurringReconciliationRecovered").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-205")]
    public async Task AReload_DeclaringAJobAnotherNamespaceHolds_StillAppliesTheOthers_ReportsTheRefusal_AndAddsItOnceTheNameIsFree()
    {
        var (orders, billing) = Stores();
        var held = await billing.AddDirectlyAsync(Declared("alpha", JobNode.Start, job: new PlainJob("billing", 1)));
        var configuration = new ReloadableConfiguration(Plain("base", "0 3 * * *"));
        await using var node = JobNode.Create(orders, worker: true, claims: false, configuration: Namespace(), attributedJob: false);
        ((IConfigurationBuilder)node.Host.Services.GetRequiredService<IConfiguration>()).Add(configuration);
        await node.Host.StartAsync(Ct);
        await node.RunHeartbeatsAsync();
        (await orders.GetRecurringJobsAsync(Ct)).Select(j => j.Name).Should().Equal("base");

        configuration.Reload(Of(Plain("base", "0 3 * * *"), Plain("alpha", "0 * * * *"), Plain("zeta", "0 * * * *")));
        await node.RunHeartbeatsAsync();

        (await orders.GetRecurringJobsAsync(Ct)).Select(j => (j.Name, j.Origin)).Should().Equal(
            [("base", RecurringJobOrigin.Configuration), ("zeta", RecurringJobOrigin.Configuration)],
            "the reload is applied though the store refused \"alpha\", which sorts before \"zeta\"");
        node.Logged("RecurringConfigurationApplied").Should().ContainSingle();
        (await billing.GetRecurringJobsAsync(Ct)).Should().Equal([held]);
        AssertRefusalReported(node);

        await billing.EditDirectlyAsync("alpha", _ => null);
        await node.RunHeartbeatsAsync();

        (await orders.GetRecurringJobsAsync(Ct)).Select(j => (j.Name, j.Origin)).Should().Equal(
            [("alpha", RecurringJobOrigin.Configuration), ("base", RecurringJobOrigin.Configuration), ("zeta", RecurringJobOrigin.Configuration)],
            "a later pass adds the configured \"alpha\" once billing removed it");
        node.Logged("RecurringReconciliationRecovered").Should().ContainSingle();
    }

    private static (InMemoryJobStore Orders, InMemoryJobStore Billing) Stores()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
        return (root.ForNamespace("orders"), root.ForNamespace("billing"));
    }

    private static Dictionary<string, string?> Namespace() => new() { ["Bellhop:Namespace"] = "orders" };

    /// <summary>The refusal is a failed reconciliation whose failure names the refused job, and not billing's namespace.</summary>
    private static void AssertRefusalReported(JobNode node)
    {
        var failed = node.Logged("RecurringReconciliationFailed").Should().ContainSingle("the failure is warned of once while it lasts").Subject;
        var aggregate = failed.Exception.Should().BeOfType<RecurringJobsLeftException>().Subject;
        aggregate.Message.Should().Contain("refused to add 1").And.Contain("\"alpha\"").And.NotContain("\"zeta\"");
        aggregate.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("\"alpha\"").And.Contain("unique across the store").And.NotContain("billing");
    }
}
