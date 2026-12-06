using Bellhop.Docs.Snippets.Recipes;
using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Testing;
using Medallion.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Tests.Recipes;

/// <summary>
/// The lock recipes: a handler that takes a distributed lock itself, and the <c>[Lock("name")]</c> attribute with the
/// execution middleware that takes it around the handler. A run holds the lock while its work runs and releases it
/// after; a lock another process holds fails the attempt with TimeoutException, and the job is retried as usual.
/// </summary>
public sealed class LockRecipeTests
{
    // The recipe registers the middleware through a WebApplicationBuilder, which the harness has none of, so the harness
    // tests register it with the recipe's own predicate; TheRecipesRegistration_WrapsOnlyTheJobTypesWithTheAttribute runs the recipe's registration.
    private static readonly Func<Type, bool> _lockedJobTypes = jobType => jobType.IsDefined(typeof(LockAttribute), inherit: false);

    private readonly FakeDistributedLockProvider _locks = new();
    private readonly LockObservations _seen = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<BellhopTestHarness> StartAsync(Action<BellhopBuilder> configure) =>
        BellhopTestHarness.StartAsync(
            configure,
            services => services
                .AddSingleton(_locks)
                .AddSingleton<IDistributedLockProvider>(_locks)
                .AddSingleton(_seen)
                .AddSingleton<IInvoiceExporter, ObservingExporter>(),
            ct: Ct);

    private Task<BellhopTestHarness> StartWithLockMiddlewareAsync() =>
        StartAsync(bellhop => bellhop
            .AddJob<RebuildReports, ObservingReportsHandler>()
            .AddJob<UnlockedReport, ObservingUnlockedHandler>()
            .UseMiddleware<LockMiddleware>(_lockedJobTypes));

    private static async Task<JobFailure?> LastFailureAsync(BellhopTestHarness harness, JobId id) =>
        (await harness.Store.GetJobHistoryAsync(id, Ct))!.Last(transition => transition.To == JobState.Failed).Failure;

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-28")]
    [Trait("Req", "TECH-51")]
    public async Task AJobWithTheLockAttribute_RunsWhileHoldingItsLock_AndReleasesItAfter()
    {
        await using var harness = await StartWithLockMiddlewareAsync();

        await harness.Client.EnqueueAsync(new RebuildReports(), ct: Ct);
        await harness.RunPendingAsync(Ct);

        _seen.Runs.Should().Equal(("rebuild-reports", true));
        _locks.Requests.Should().Equal(("reports", TimeSpan.FromSeconds(30)));
        _locks.IsHeld("reports").Should().BeFalse("the lock is released once the handler has run");
        harness.Jobs<RebuildReports>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-28")]
    [Trait("Req", "TECH-51")]
    public async Task AJobWithTheLockAttribute_WhoseLockIsHeldElsewhere_FailsWithTimeoutException_AndIsRetried_WithoutRunning()
    {
        await using var harness = await StartWithLockMiddlewareAsync();
        using var elsewhere = _locks.HoldElsewhere("reports");

        var id = (await harness.Client.EnqueueAsync(new RebuildReports(), ct: Ct)).JobId;
        await harness.RunPendingAsync(Ct);

        _seen.Runs.Should().BeEmpty("the handler never runs without its lock");
        var job = harness.Jobs<RebuildReports>().Should().ContainSingle().Subject;
        job.State.Should().Be(JobState.Failed);
        job.RetryAt.Should().NotBeNull("a lock not taken in time fails the attempt, which is retried with the job's backoff");
        (await LastFailureAsync(harness, id))!.ExceptionType.Should().Be(typeof(TimeoutException).FullName);
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-28")]
    [Trait("Req", "TECH-51")]
    public async Task AJobWithTheLockAttribute_WhoseLockIsFreedBeforeItsRetry_RunsAtTheRetry()
    {
        await using var harness = await StartWithLockMiddlewareAsync();
        var elsewhere = _locks.HoldElsewhere("reports");
        await harness.Client.EnqueueAsync(new RebuildReports(), ct: Ct);
        await harness.RunPendingAsync(Ct);

        elsewhere.Dispose();
        await harness.AdvanceTimeAsync(TimeSpan.FromMinutes(1), Ct);

        _seen.Runs.Should().Equal(("rebuild-reports", true));
        harness.Jobs<RebuildReports>().Should().ContainSingle().Which.Should().Match<JobInfo>(job => job.State == JobState.Succeeded && job.Attempt == 2);
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-28")]
    public async Task AJobWithoutTheLockAttribute_IsNotWrapped_AndTakesNoLock()
    {
        await using var harness = await StartWithLockMiddlewareAsync();

        await harness.Client.EnqueueAsync(new UnlockedReport(), ct: Ct);
        await harness.RunPendingAsync(Ct);

        _seen.Runs.Should().Equal(("unlocked-report", false));
        _locks.Requests.Should().BeEmpty();
        harness.Jobs<UnlockedReport>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-28")]
    [Trait("Req", "TECH-51")]
    public async Task TheRecipesRegistration_WrapsOnlyTheJobTypesWithTheAttribute()
    {
        var host = TestWebHost.Create(bellhop: b => b
            .AddJob<RebuildReports, ObservingReportsHandler>()
            .AddJob<UnlockedReport, ObservingUnlockedHandler>()
            .AddWorker());
        host.Builder.Services.AddSingleton(_locks).AddSingleton<IDistributedLockProvider>(_locks).AddSingleton(_seen);
        LockRegistration.Register(host.Builder);
        await using var app = host.Builder.Build();
        await app.StartAsync(Ct);
        var client = app.Services.GetRequiredService<IJobClient>();

        // One after the other: the worker runs jobs side by side, and the unlocked one would see the other's lock.
        var locked = (await client.EnqueueAsync(new RebuildReports(), ct: Ct)).JobId;
        await host.RunUntilAsync(() => host.State(locked) == JobState.Succeeded, "the locked job has succeeded");
        var unlocked = (await client.EnqueueAsync(new UnlockedReport(), ct: Ct)).JobId;
        await host.RunUntilAsync(() => host.State(unlocked) == JobState.Succeeded, "the unlocked job has succeeded");

        _seen.Runs.Should().Equal(("rebuild-reports", true), ("unlocked-report", false));
        _locks.Requests.Should().Equal(("reports", TimeSpan.FromSeconds(30)));
        await app.StopAsync(Ct);
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-51")]
    public async Task TheHandlerThatTakesALock_ExportsWhileHoldingIt_AndReleasesItAfter()
    {
        await using var harness = await StartAsync(bellhop => bellhop.AddJob<ExportInvoices, ExportInvoicesHandler>());
        var day = new DateOnly(2026, 11, 19);

        await harness.Client.EnqueueAsync(new ExportInvoices(day), ct: Ct);
        await harness.RunPendingAsync(Ct);

        _seen.Runs.Should().Equal(($"export {day:yyyy-MM-dd}", true));
        _locks.Requests.Should().Equal(("invoice-export-folder", TimeSpan.FromSeconds(30)));
        _locks.IsHeld("invoice-export-folder").Should().BeFalse();
        harness.Jobs<ExportInvoices>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "NFR-29")]
    [Trait("Req", "TECH-51")]
    public async Task TheHandlerThatTakesALock_WhenAnotherProcessHoldsIt_FailsWithTimeoutException_AndExportsNothing()
    {
        await using var harness = await StartAsync(bellhop => bellhop.AddJob<ExportInvoices, ExportInvoicesHandler>());
        using var elsewhere = _locks.HoldElsewhere("invoice-export-folder");

        var id = (await harness.Client.EnqueueAsync(new ExportInvoices(new DateOnly(2026, 11, 19)), ct: Ct)).JobId;
        await harness.RunPendingAsync(Ct);

        _seen.Runs.Should().BeEmpty();
        harness.Jobs<ExportInvoices>().Should().ContainSingle().Which.Should().Match<JobInfo>(job => job.State == JobState.Failed && job.RetryAt != null);
        (await LastFailureAsync(harness, id))!.ExceptionType.Should().Be(typeof(TimeoutException).FullName);
    }
}

[Bellhop.Attributes.JobName("unlocked-report")]
public sealed record UnlockedReport : IJob;

/// <summary>What each run saw: its job, and whether the lock that job needs was held while it ran.</summary>
public sealed class LockObservations
{
    private readonly List<(string Job, bool LockHeld)> _runs = [];

    public IReadOnlyList<(string Job, bool LockHeld)> Runs
    {
        get
        {
            lock (_runs)
            {
                return [.. _runs];
            }
        }
    }

    public void Record(string job, bool lockHeld)
    {
        lock (_runs)
        {
            _runs.Add((job, lockHeld));
        }
    }
}

internal sealed class ObservingReportsHandler(FakeDistributedLockProvider locks, LockObservations seen) : IJobHandler<RebuildReports>
{
    public Task HandleAsync(RebuildReports job, JobContext ctx, CancellationToken ct)
    {
        seen.Record("rebuild-reports", locks.IsHeld("reports"));
        return Task.CompletedTask;
    }
}

internal sealed class ObservingUnlockedHandler(FakeDistributedLockProvider locks, LockObservations seen) : IJobHandler<UnlockedReport>
{
    public Task HandleAsync(UnlockedReport job, JobContext ctx, CancellationToken ct)
    {
        seen.Record("unlocked-report", locks.IsHeld("reports"));
        return Task.CompletedTask;
    }
}

internal sealed class ObservingExporter(FakeDistributedLockProvider locks, LockObservations seen) : IInvoiceExporter
{
    public Task ExportAsync(DateOnly day, CancellationToken ct)
    {
        seen.Record($"export {day:yyyy-MM-dd}", locks.IsHeld("invoice-export-folder"));
        return Task.CompletedTask;
    }
}
