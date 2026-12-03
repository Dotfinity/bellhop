using Bellhop.Jobs;
using Bellhop.Samples.MultiTenancy;
using Bellhop.Samples.MultiTenancy.Reports;
using Bellhop.Samples.MultiTenancy.Tenancy;
using Bellhop.Storage;
using Bellhop.Testing;

namespace Bellhop.Samples.Tests;

/// <summary>
/// The multi-tenancy sample's report jobs, with <see cref="TenantMiddleware"/> restoring each job's tenant from its tag.
/// </summary>
public sealed class TenantReportsTests
{
    [Fact]
    [Trait("Req", "NFR-27")]
    public async Task ReportsEnqueuedForTwoTenants_EachRunForTheTenantOfItsTag()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await BellhopTestHarness.StartAsync(bellhop => bellhop.AddTenantReports(), ct: ct);

        var acme = await EnqueueReportAsync(harness, [TenantTag.Format("acme")], ct);
        var globex = await EnqueueReportAsync(harness, [TenantTag.Format("globex")], ct);
        await harness.RunPendingAsync(ct);

        (await harness.Client.GetResultAsync<OrderReport>(acme, ct)).Should().Be(new OrderReport("acme", 3, 505.75m));
        (await harness.Client.GetResultAsync<OrderReport>(globex, ct)).Should().Be(new OrderReport("globex", 1, 42.00m));
    }

    [Theory]
    [Trait("Req", "NFR-27")]
    [InlineData("")]
    [InlineData("billing")]
    [InlineData("tenant:acme,tenant:globex")]
    [InlineData("tenant:Acme")]
    [InlineData("tenant:acme_corp")]
    public async Task AReportWithoutExactlyOneValidTenantTag_IsDeadLetteredWithoutRunning(string tags)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await BellhopTestHarness.StartAsync(bellhop => bellhop.AddTenantReports(), ct: ct);

        var id = await EnqueueReportAsync(harness, tags.Split(',', StringSplitOptions.RemoveEmptyEntries), ct);
        await harness.RunPendingAsync(ct);

        // Dead-lettered on its first attempt: a retry would find the same tags.
        var job = await harness.Client.GetAsync(id, ct);
        job!.State.Should().Be(JobState.DeadLettered);
        job.Attempt.Should().Be(1);

        // The middleware's exception ends the attempt, so the handler never ran as some tenant.
        var history = await harness.Store.GetJobHistoryAsync(id, ct);
        var deadLettered = history!.Should().ContainSingle(transition => transition.To == JobState.DeadLettered).Subject;
        deadLettered.Reason.Should().Be(JobTransitionReason.PermanentFailure);
        deadLettered.Failure!.ExceptionType.Should().Be(typeof(PermanentJobFailureException).FullName);
    }

    private static async Task<JobId> EnqueueReportAsync(BellhopTestHarness harness, string[] tags, CancellationToken ct)
    {
        var result = await harness.Client.EnqueueAsync(new ExportOrderReport(), new EnqueueOptions { Tags = tags }, ct);
        return result.JobId;
    }
}
