using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// A web application with the dashboard at <see cref="TestApp.Path"/> unless it is not mapped, on a fake clock the test
/// moves and an in-memory store on that clock, read through a <see cref="PublishedRulesStore"/> so a test can fail the
/// send test request or change the deliveries read. Two apps may share the clock and the store, as a dashboard node and
/// an alerts node share a real store.
/// </summary>
internal sealed class NotificationApp : IAsyncDisposable
{
    public const string Notifications = TestApp.Path + "/api/notifications";
    public const string Test = Notifications + "/test";

    public static readonly DateTimeOffset Start = new(2026, 11, 21, 9, 0, 0, TimeSpan.Zero);

    private NotificationApp(TestApp app, FakeTimeProvider clock, InMemoryJobStore memory, PublishedRulesStore store)
    {
        App = app;
        Clock = clock;
        Memory = memory;
        Store = store;
    }

    public TestApp App { get; }

    public FakeTimeProvider Clock { get; }

    public InMemoryJobStore Memory { get; }

    /// <summary>The store as the node uses it.</summary>
    public PublishedRulesStore Store { get; }

    /// <summary>This node's id, which a test delivery its dashboard requests records.</summary>
    public string NodeId => App.App.Services.GetRequiredService<NodeIdentity>().Id;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Builds and starts the app. The dashboard is mapped unless <paramref name="mapped"/> is false, open in Development
    /// unless <paramref name="protect"/> protects it; <paramref name="shared"/> is another app whose clock and store this
    /// one uses.
    /// </summary>
    public static async Task<NotificationApp> StartAsync(
        Action<BellhopBuilder>? bellhop = null,
        string environment = "Development",
        Func<BellhopDashboardConventionBuilder, BellhopDashboardConventionBuilder>? protect = null,
        bool mapped = true,
        NotificationApp? shared = null)
    {
        var clock = shared?.Clock ?? new FakeTimeProvider(Start);
        var memory = shared?.Memory ?? new InMemoryJobStore(clock);
        var store = shared?.Store ?? new PublishedRulesStore(memory);
        var app = TestApp.Create(
            environment,
            mapped ? a => (protect ?? (d => d))(a.MapBellhopDashboard(TestApp.Path)) : null,
            b =>
            {
                b.UseStore(store);
                bellhop?.Invoke(b);
            },
            // Before AddBellhop, which only adds a clock when none is registered.
            (services, _) => services.AddSingleton<TimeProvider>(clock),
            recordingStore: false);
        await app.StartAsync();
        return new NotificationApp(app, clock, memory, store);
    }

    public static string Body(string rule) => JsonSerializer.Serialize(new Dictionary<string, string> { ["rule"] = rule });

    public Task<HttpResponseMessage> PostTestAsync(string body, Principal? principal = null) =>
        App.SendAsync(HttpMethod.Post, Test, principal, body: body);

    /// <summary>Sends test for <paramref name="rule"/>, expects 202, and gives the answer's delivery.</summary>
    public async Task<JsonElement> RequestTestAsync(string rule, Principal? principal = null)
    {
        using var response = await PostTestAsync(Body(rule), principal);
        var answer = await Json.ReadAsync(response, HttpStatusCode.Accepted);
        answer.EnumerateObject().Select(p => p.Name).Should().Equal(["delivery"]);
        return answer.GetProperty("delivery");
    }

    public async Task<JsonElement> NotificationsAsync(Principal? principal = null)
    {
        using var response = await App.GetAsync(Notifications, principal);
        return await Json.ReadAsync(response);
    }

    /// <summary>The delivery of that id in <c>deliveries</c>; null when it is not listed.</summary>
    public async Task<JsonElement?> ListedAsync(long id)
    {
        var listed = (await NotificationsAsync()).GetProperty("deliveries").EnumerateArray().Where(d => d.GetProperty("id").GetInt64() == id).ToList();
        return listed.Count == 0 ? null : listed[0];
    }

    /// <summary>
    /// Moves the shared clock on a second at a time, giving the nodes' loops a moment of real time after each step,
    /// until <paramref name="condition"/> holds; the loops' timers may not exist yet when the clock is first moved.
    /// </summary>
    public async Task RunUntilAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5, Ct);
        }
    }

    public ValueTask DisposeAsync() => App.DisposeAsync();
}
