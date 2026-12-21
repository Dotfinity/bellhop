using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// A web application with the dashboard at <see cref="TestApp.Path"/>, on a fake clock the test moves and an in-memory
/// store on that clock, observed so a test can count and fail the reads the dashboard makes. Two apps may share the
/// clock and the store, as a web API and a worker service share a real store.
/// </summary>
internal sealed class OverviewApp : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);

    /// <summary>How long a wait for the stream's next event runs the clock on, in real time, before the test fails.</summary>
    private static readonly TimeSpan _runTimeout = TimeSpan.FromSeconds(30);

    private OverviewApp(TestApp app, FakeTimeProvider clock, InMemoryJobStore memory, ObservedStore store)
    {
        App = app;
        Clock = clock;
        Memory = memory;
        Store = store;
    }

    public TestApp App { get; }

    public FakeTimeProvider Clock { get; }

    /// <summary>The store itself, for the test's own writes, which the observer does not count.</summary>
    public InMemoryJobStore Memory { get; }

    /// <summary>The store as the node uses it.</summary>
    public ObservedStore Store { get; }

    public BellhopOptions Options => App.App.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;

    public TimeSpan PollInterval => Options.PollInterval;

    /// <summary>
    /// Builds and starts the app. The dashboard is mapped unless <paramref name="mapped"/> is false, open in
    /// Development unless <paramref name="protect"/> protects it; <paramref name="shared"/> is another app whose clock
    /// and store this one uses, and <paramref name="clock"/> a fake clock of the test's own, such as one that records
    /// the waits started on it. <paramref name="wrapStore"/> puts a store of the test's around the observed one, for the node.
    /// </summary>
    public static async Task<OverviewApp> StartAsync(
        Action<BellhopBuilder>? bellhop = null,
        Action<BellhopOptions>? options = null,
        bool mapped = true,
        Func<BellhopDashboardConventionBuilder, BellhopDashboardConventionBuilder>? protect = null,
        string environment = "Development",
        Action<WebApplication>? pipeline = null,
        OverviewApp? shared = null,
        FakeTimeProvider? clock = null,
        Func<IJobStore, IJobStore>? wrapStore = null)
    {
        clock = shared?.Clock ?? clock ?? new FakeTimeProvider(Start);
        var memory = shared?.Memory ?? new InMemoryJobStore(clock);
        var store = shared?.Store ?? new ObservedStore(memory);
        var app = TestApp.Create(
            environment,
            mapped ? a => (protect ?? (d => d))(a.MapBellhopDashboard(TestApp.Path)) : null,
            b =>
            {
                b.UseStore(wrapStore?.Invoke(store) ?? store);
                bellhop?.Invoke(b);
            },
            (services, _) =>
            {
                // Before AddBellhop, which only adds a clock when none is registered.
                services.AddSingleton<TimeProvider>(clock);
                if (options is not null)
                {
                    services.Configure(options);
                }
            },
            pipeline,
            recordingStore: false);
        await app.StartAsync();
        return new OverviewApp(app, clock, memory, store);
    }

    /// <summary>
    /// Leaves the node's own metrics samples out of a test: they come a day apart, the longest NodeSampleInterval, so none
    /// of the node's waits is taken for a stream's 15 s one by a test that counts the waits its clock started.
    /// </summary>
    public static void NoSamples(BellhopOptions options) => options.NodeSampleInterval = TimeSpan.FromDays(1);

    public Task<HttpResponseMessage> GetOverviewAsync(Principal? principal = null) => App.GetAsync(TestApp.Path + "/api/overview", principal);

    /// <summary>A fresh overview: the clock moves on by PollInterval first, so the read is not the one cached.</summary>
    public async Task<JsonElement> FreshOverviewAsync()
    {
        Clock.Advance(PollInterval);
        return await OverviewAsync();
    }

    /// <summary>The overview as GET answers it now, from the cache within PollInterval of the last read.</summary>
    public async Task<JsonElement> OverviewAsync()
    {
        var response = await GetOverviewAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return await Json.ReadAsync(response);
    }

    public Task<EventStream> OpenStreamAsync(Principal? principal = null) => App.OpenStreamAsync(principal: principal);

    /// <summary>
    /// Runs the clock on by <paramref name="step"/> at a time until the stream sends its next overview event, as time
    /// would pass for an open page, and returns it.
    /// </summary>
    public async Task<JsonElement> RunUntilNextOverviewAsync(EventStream stream, TimeSpan? step = null)
    {
        var next = stream.NextOverviewAsync();
        var deadline = DateTime.UtcNow + _runTimeout;
        while (!next.IsCompleted)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"No overview event arrived within {_runTimeout} while the clock ran on.");
            }

            Clock.Advance(step ?? PollInterval);
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }

        return await next;
    }

    /// <summary>Each state's count in an overview, by the JSON API's names: the state's name in camel case.</summary>
    public static Dictionary<JobState, long> Counts(JsonElement overview)
    {
        var counts = overview.GetProperty("counts");
        counts.EnumerateObject().Should().HaveCount(Enum.GetValues<JobState>().Length, "every state is present, and nothing else");
        return Enum.GetValues<JobState>().ToDictionary(s => s, s => counts.GetProperty(char.ToLowerInvariant(s.ToString()[0]) + s.ToString()[1..]).GetInt64());
    }

    public Task<JobId> InStateAsync(JobState state) => MemoryJobs.InStateAsync(Memory, state, Clock.Advance);

    public ValueTask DisposeAsync() => App.DisposeAsync();
}
