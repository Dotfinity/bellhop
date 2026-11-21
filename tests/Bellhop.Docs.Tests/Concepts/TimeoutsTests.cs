using Bellhop.Docs.Snippets.Concepts;
using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Jobs;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Tests.Concepts;

/// <summary>
/// The concepts page's three ways to give a job a timeout, each stored with the job when it is created: the attribute,
/// the enqueue's own, which wins over it, and the node's default for every job that sets none.
/// </summary>
public sealed class TimeoutsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<BellhopTestHarness> StartAsync() =>
        BellhopTestHarness.StartAsync(bellhop => bellhop.AddJob<RebuildSearchIndex, RebuildSearchIndexHandler>(), ct: Ct);

    [Fact]
    [Trait("Req", "NFR-25")]
    public async Task TheRebuild_EnqueuedPlainly_IsStoredWithItsAttributesHour()
    {
        await using var harness = await StartAsync();

        await harness.Client.EnqueueAsync(new RebuildSearchIndex(), ct: Ct);

        harness.Jobs<RebuildSearchIndex>().Should().ContainSingle().Which.Timeout.Should().Be(TimeSpan.FromHours(1));
    }

    [Fact]
    [Trait("Req", "NFR-25")]
    public async Task TheRebuild_EnqueuedWithItsOwnTimeout_IsStoredWithTwoHours_OverItsAttributesOne()
    {
        await using var harness = await StartAsync();

        await Timeouts.EnqueueWithTimeoutAsync(harness.Client, Ct);

        harness.Jobs<RebuildSearchIndex>().Should().ContainSingle().Which.Timeout.Should().Be(TimeSpan.FromHours(2));
    }

    [Fact]
    [Trait("Req", "NFR-25")]
    public async Task TheNodesDefault_IsStoredWithAJobThatSetsNone_ButNotWithOneWhoseAttributeSetsIt()
    {
        var host = TestWebHost.Create(bellhop: b => b
            .AddJob<NightlyReport, NightlyReportHandler>()
            .AddJob<RebuildSearchIndex, RebuildSearchIndexHandler>()
            .AddClient());
        Timeouts.ConfigureDefault(host.Builder);
        await using var app = host.Builder.Build();
        await app.StartAsync(Ct);
        var client = app.Services.GetRequiredService<IJobClient>();

        var plain = (await client.EnqueueAsync(new NightlyReport(), ct: Ct)).JobId;
        var attributed = (await client.EnqueueAsync(new RebuildSearchIndex(), ct: Ct)).JobId;

        (await host.Store.GetJobAsync(plain, Ct))!.Timeout.Should().Be(TimeSpan.FromMinutes(30));
        (await host.Store.GetJobAsync(attributed, Ct))!.Timeout.Should().Be(TimeSpan.FromHours(1), "the attribute wins over the default");
        await app.StopAsync(Ct);
    }
}
