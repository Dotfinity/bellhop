using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Jobs.CorrelationIdTests;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// The core side of the dashboard's launch page: a launched job is created through the client's own path, enqueued now
/// or scheduled for an instant, and stored with the launcher's principal name as the job parameter
/// <see cref="JobParameters.LaunchedByKey"/>, which enqueue middleware sees, whether or not any middleware is registered
/// or changes the parameters.
/// </summary>
public sealed class LaunchTests
{
    private const string _launcher = "apikey:deploy-bot";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-320")]
    public void TheLaunchedByKey_IsAPublicConstant_InBellhopsParameterNamespace()
    {
        JobParameters.LaunchedByKey.Should().Be("Bellhop.LaunchedBy");
        typeof(JobParameters).GetField(nameof(JobParameters.LaunchedByKey))!.IsLiteral.Should().BeTrue("it is a const applications can switch on");
    }

    [Fact]
    [Trait("Req", "REQ-320")]
    public async Task ALaunchNow_WithoutEnqueueMiddleware_StoresTheEnqueuedJob_WithTheLauncherAsAJsonString()
    {
        var store = NewStore();
        await using var node = await StartAsync(store);

        var result = await Client(node).LaunchAsync(new PlainJob("ops@example.com", 3), at: null, _launcher, Ct);

        result.WasDuplicate.Should().BeFalse();
        var job = store.Job(result.JobId);
        job.State.Should().Be(JobState.Enqueued);
        node.Host.Services.GetRequiredService<IJobSerializer>().Deserialize(job.Payload, typeof(PlainJob)).Should().Be(new PlainJob("ops@example.com", 3));
        job.Parameters.Should().Equal(new Dictionary<string, string> { [JobParameters.LaunchedByKey] = "\"apikey:deploy-bot\"" });
    }

    [Fact]
    [Trait("Req", "REQ-320")]
    public async Task EnqueueMiddleware_ReadsTheLauncher_AndTheParameterIsStored_WhetherTheMiddlewareChangesNothingOrSetsItsOwn()
    {
        var store = NewStore();
        var reader = new LauncherReader();
        await using var node = await StartAsync(store, configure: b => b.Services.AddSingleton<IEnqueueMiddleware>(reader));

        var unchanged = await Client(node).LaunchAsync(new PlainJob("a@example.com", 1), at: null, "Zoë \"ops\" Ramírez", Ct);

        reader.Seen.Should().Equal("Zoë \"ops\" Ramírez");
        store.Job(unchanged.JobId).Parameters.Keys.Should().Equal(JobParameters.LaunchedByKey);
        Read(store.Job(unchanged.JobId), JobParameters.LaunchedByKey).Should().Be("Zoë \"ops\" Ramírez", "a middleware that changes nothing keeps it");

        var stampedStore = NewStore();
        await using var stamping = await StartAsync(
            stampedStore,
            configure: b => b.Services.AddSingleton<IEnqueueMiddleware>(reader).AddSingleton<IEnqueueMiddleware, EnqueueMiddlewareTests.TenantStamp>());
        var stamped = await Client(stamping).LaunchAsync(new PlainJob("b@example.com", 2), at: null, _launcher, Ct);

        reader.Seen.Should().Equal("Zoë \"ops\" Ramírez", _launcher);
        var job = stampedStore.Job(stamped.JobId);
        job.Parameters.Keys.Should().BeEquivalentTo([JobParameters.LaunchedByKey, "tenant"], "the middleware's parameter is stored beside the launcher's");
        Read(job, JobParameters.LaunchedByKey).Should().Be(_launcher);
    }

    [Fact]
    [Trait("Req", "REQ-320")]
    public async Task AJobCreatedAnyOtherWay_HasNoLauncher()
    {
        var store = NewStore();
        var reader = new LauncherReader();
        await using var node = await StartAsync(store, configure: b => b.Services.AddSingleton<IEnqueueMiddleware>(reader));

        var id = (await node.Client.EnqueueAsync(new PlainJob("c@example.com", 1), ct: Ct)).JobId;

        reader.Seen.Should().Equal([(string?)null], "the middleware finds no launcher");
        store.Job(id).Parameters.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-321")]
    [Trait("Req", "REQ-320")]
    public async Task ALaunchForAnInstant_SchedulesTheJobForIt_WithTheLauncher()
    {
        var store = NewStore();
        await using var node = await StartAsync(store);
        var at = JobNode.Start.AddHours(26).AddMinutes(30);

        var result = await Client(node).LaunchAsync(new PlainJob("d@example.com", 4), at, _launcher, Ct);

        var job = store.Job(result.JobId);
        (job.State, job.ScheduledAt).Should().Be((JobState.Scheduled, (DateTimeOffset?)at));
        Read(job, JobParameters.LaunchedByKey).Should().Be(_launcher);
    }

    private static JobClient Client(JobNode node) => (JobClient)node.Client;

    private static string? Read(JobInfo job, string key) => new JobParameters(null, job.Parameters).Get<string?>(key);

    /// <summary>Records the launcher each job it sees carries, null for none, and changes nothing.</summary>
    private sealed class LauncherReader : IEnqueueMiddleware
    {
        private readonly ConcurrentQueue<string?> _seen = new();

        public IReadOnlyList<string?> Seen => [.. _seen];

        public Task OnEnqueueAsync(EnqueueContext ctx, CancellationToken ct)
        {
            _seen.Enqueue(ctx.Parameters.TryGet<string>(JobParameters.LaunchedByKey, out var launcher) ? launcher : null);
            return Task.CompletedTask;
        }
    }
}
