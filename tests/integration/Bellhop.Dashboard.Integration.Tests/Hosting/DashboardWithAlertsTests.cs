using Bellhop.Hosting;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Hosting;

/// <summary>
/// The alerts registration beside the dashboard: AddAlerts compiles alone and chained with the client and the worker on
/// a host that maps the dashboard, every combination starts, and only a node with the alerts takes the lease.
/// </summary>
public sealed class DashboardWithAlertsTests
{
    private static readonly Dictionary<string, string?> _rule = new()
    {
        ["Bellhop:Notifications:Rules:dead-letters:Trigger"] = "DeadLettered",
        ["Bellhop:Notifications:Rules:dead-letters:Channel"] = "ops",
    };

    public static TheoryData<bool, bool, bool> Combinations()
    {
        var data = new TheoryData<bool, bool, bool>();
        foreach (var client in new[] { false, true })
        {
            foreach (var worker in new[] { false, true })
            {
                foreach (var alerts in new[] { false, true })
                {
                    data.Add(client, worker, alerts);
                }
            }
        }

        return data;
    }

    [Theory]
    [Trait("Req", "TECH-129")]
    [Trait("Req", "REQ-52")]
    [Trait("Req", "REQ-54")]
    [Trait("Req", "REQ-59")]
    [MemberData(nameof(Combinations))]
    public async Task EveryCombinationWithTheDashboardMapped_Starts_AndOnlyANodeWithTheAlertsTakesTheLease(bool client, bool worker, bool alerts)
    {
        await using var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            bellhop =>
            {
                if (client)
                {
                    bellhop.AddClient();
                }

                if (worker)
                {
                    bellhop.AddWorker();
                }

                if (alerts)
                {
                    bellhop.AddAlerts();
                }
            },
            recordingStore: false,
            configuration: _rule);

        await app.StartAsync();

        app.State.Should().Be(NodeState.Running);
        app.Logged("NothingRegistered").Should().BeEmpty("the dashboard is mapped");
        app.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should()
            .Contain($"alerts {(alerts ? "yes (1 notification rule)" : "no")}, dashboard yes");
        var store = app.App.Services.GetRequiredService<IJobStore>();
        if (alerts)
        {
            await Eventually.Async(() => store.GetNotificationLeaseAsync(TestContext.Current.CancellationToken).Result is not null, "the alerts node took the lease");
        }
        else
        {
            (await store.GetNotificationLeaseAsync(TestContext.Current.CancellationToken)).Should().BeNull();
            app.Logs.Entries.Where(e => e.EventId.Id is >= 1035 and <= 1044).Should().BeEmpty("a node without the alerts runs no notification check");
        }
    }
}
