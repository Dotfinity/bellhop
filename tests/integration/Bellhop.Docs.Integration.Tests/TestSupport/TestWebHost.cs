using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Docs.Tests.TestSupport;

/// <summary>
/// A web application builder as a snippet's caller has one, on the in-process test server, with Bellhop's clock a
/// <see cref="FakeTimeProvider"/> and its store an in-memory one: the snippet adds the rest.
/// </summary>
internal sealed class TestWebHost
{
    public static readonly DateTimeOffset Start = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private TestWebHost(WebApplicationBuilder builder, FakeTimeProvider clock, InMemoryJobStore store)
    {
        Builder = builder;
        Clock = clock;
        Store = store;
    }

    public WebApplicationBuilder Builder { get; }

    public FakeTimeProvider Clock { get; }

    public InMemoryJobStore Store { get; }

    /// <param name="environment">The host's environment; Production, as the docs' applications run.</param>
    /// <param name="bellhop">Bellhop's registration besides the store, or null to leave it all to the snippet.</param>
    public static TestWebHost Create(string environment = "Production", Action<BellhopBuilder>? bellhop = null)
    {
        var clock = new FakeTimeProvider(Start);
        var store = new InMemoryJobStore(clock);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        // No secret scan: the store is in memory and no connection string or other secret is configured to leak.
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddBellhop(b =>
        {
            b.UseStore(store);
            bellhop?.Invoke(b);
        });
        return new TestWebHost(builder, clock, store);
    }

    /// <summary>The job's state in the store now; the in-memory store answers at once.</summary>
    public JobState? State(JobId id) => Store.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult()?.State;

    /// <summary>Moves the clock on a second at a time, in real time, until the background node has done what the test waits for.</summary>
    public Task RunUntilAsync(Func<bool> condition, string what) =>
        Eventually.Async(condition, what, meanwhile: () => Clock.Advance(TimeSpan.FromSeconds(1)));
}
