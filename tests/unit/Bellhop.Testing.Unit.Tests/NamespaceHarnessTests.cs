using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Testing.Tests;

/// <summary>
/// A harness whose application sets Bellhop:Namespace runs in that namespace of its own store: its drains claim there,
/// and <see cref="BellhopTestHarness.Store"/> is that namespace's store, the one the node uses.
/// </summary>
public sealed class NamespaceHarnessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<BellhopTestHarness> StartAsync(RecordingEmailSender sender, Action<BellhopBuilder>? configure = null) =>
        BellhopTestHarness.StartAsync(
            bellhop =>
            {
                bellhop.Configure(o => o.Namespace = "orders").AddJob<SendWelcomeEmail, SendWelcomeEmailHandler>();
                configure?.Invoke(bellhop);
            },
            services => services.AddSingleton<IEmailSender>(sender),
            ct: Ct);

    [Fact]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "INV-125")]
    public async Task AHarnessWithANamespace_RunsItsJobs_AndItsStoreIsTheNodesStoreHoldingThem()
    {
        var sender = new RecordingEmailSender();
        await using var harness = await StartAsync(sender);
        var userId = Guid.NewGuid();

        var id = (await harness.Client.EnqueueAsync(new SendWelcomeEmail(userId), ct: Ct)).JobId;
        await harness.RunPendingAsync(Ct);

        sender.Sent.Should().Equal(userId);
        harness.Store.Should().BeSameAs(harness.Services.GetRequiredService<IJobStore>(), "the harness's store is the one the node works in");
        harness.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(harness.Store);
        (await harness.Store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Succeeded);
        (await harness.Store.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Select(j => j.Id).Should().Equal(id);
        harness.Jobs<SendWelcomeEmail>().Should().ContainSingle().Which.Id.Should().Be(id);
        harness.Enqueued<SendWelcomeEmail>().Should().ContainSingle(job => job.UserId == userId);
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "INV-125")]
    public async Task AHarnessWithANamespace_RunsAScheduledJobWhenItsTimeComes_AndARecurringJobOnSchedule()
    {
        var sender = new RecordingEmailSender();
        var daily = Guid.NewGuid();
        await using var harness = await StartAsync(sender, b => b.AddRecurring("welcome-digest", "@every 01:00:00", new SendWelcomeEmail(daily)));
        var later = Guid.NewGuid();
        await harness.Client.ScheduleAsync(new SendWelcomeEmail(later), TimeSpan.FromMinutes(30), ct: Ct);

        await harness.AdvanceTimeAsync(TimeSpan.FromMinutes(31), Ct);

        sender.Sent.Should().Equal(later);
        await harness.AdvanceTimeAsync(TimeSpan.FromMinutes(30), Ct);
        sender.Sent.Should().Equal(later, daily);
        (await harness.Store.GetRecurringJobsAsync(null, null, Ct)).Select(j => j.Name).Should().Equal("welcome-digest");
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "INV-125")]
    public async Task AHarnessWithoutANamespace_KeepsItsStoreInTheDefaultNamespace()
    {
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop => bellhop.AddJob<SendWelcomeEmail, SendWelcomeEmailHandler>(),
            services => services.AddSingleton<IEmailSender>(new RecordingEmailSender()),
            ct: Ct);

        harness.Store.Should().BeSameAs(harness.Services.GetRequiredService<IJobStore>());
        harness.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BellhopOptions>>().Value.Namespace.Should().Be(StoreNamespace.Default);
    }
}
