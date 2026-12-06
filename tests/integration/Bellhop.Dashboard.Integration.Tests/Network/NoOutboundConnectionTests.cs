using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Bellhop.Attributes;
using Bellhop.Dashboard.Tests.Endpoints;
using Bellhop.Dashboard.Tests.Security;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Network;

/// <summary>
/// A host with the in-memory store, the worker and the dashboard, and no notification channel, HTTP job or
/// OpenTelemetry exporter, sends nothing anywhere: from its start to its stop, while it runs jobs and serves every page
/// and read of the dashboard, the runtime starts no outbound connection, request, name resolution or TLS handshake in
/// the process. A UDP datagram sent without connecting first raises none of the events heard, so such a send would pass.
/// </summary>
[Collection(typeof(NetworkListeners))]
public sealed class NoOutboundConnectionTests
{
    private const string _tick = "tick@example.com";

    [Fact]
    [Trait("Req", "NFR-39")]
    public async Task AHostWithTheInMemoryStoreTheWorkerAndTheDashboard_OpensNoOutboundConnection_WhileItRunsJobsAndServesTheDashboard()
    {
        var ct = TestContext.Current.CancellationToken;
        using var network = new OutboundNetworkListener();
        network.MarkThisFlow();

        // The control: a connection the test opens itself is heard, once, so a listener that hears nothing cannot pass.
        // Only the test's own flow counts here; anything else heard meanwhile is named in the message, and stays heard by
        // the check below should it go on.
        using (var server = new TcpListener(IPAddress.Loopback, 0))
        {
            server.Start();
            var accepting = server.AcceptTcpClientAsync(ct);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port, ct);
            using var accepted = await accepting;
        }

        var control = network.Heard;
        control.Where(e => e.OnMarkedFlow).Should().ContainSingle(
            "the listener hears the test's own connection, once; it heard:{0}{1}",
            Environment.NewLine,
            string.Join(Environment.NewLine, control)).Which.Should().Match<NetworkEvent>(e => e.Source == "System.Net.Sockets" && e.Name == "ConnectStart");
        network.Clear();

        var runs = new Runs();
        Uri testServer;
        await using (var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path),
            b => b.UseInMemoryStore()
                .AddJob<Visit, VisitHandler>()
                .AddRecurring("no-outbound-tick", "* * * * * *", new Visit(_tick))
                .AddWorker(),
            services: (s, _) => s.AddSingleton(runs),
            recordingStore: false))
        {
            await app.StartAsync();
            testServer = app.Client.BaseAddress!;
            var jobs = app.App.Services.GetRequiredService<IJobClient>();
            var ids = new List<JobId>();
            for (var i = 0; i < 5; i++)
            {
                ids.Add((await jobs.EnqueueAsync(new Visit($"visitor-{i}@example.com"), ct: ct)).JobId);
            }

            foreach (var id in ids)
            {
                (await jobs.WaitForCompletionAsync(id, TimeSpan.FromSeconds(30), ct))!.State.Should().Be(JobState.Succeeded);
            }

            await Eventually.Async(() => runs.Of(_tick) >= 2, "the recurring job has run twice");

            var routeValues = await DashboardAccessTests.SampleRouteValuesAsync(app);
            await DashboardAccessTests.StoreSampleRecurringJobAsync(app.App.Services.GetRequiredService<IJobStore>());
            var reads = DashboardAccessTests.Classify(app.DashboardEndpoints(), routeValues).Where(e => e.Method == HttpMethod.Get).ToList();
            reads.Select(r => r.Path).Should().Contain([TestApp.Path + "/api/jobs", TestApp.Path + "/api/events"], "every read is requested, the streams included");
            foreach (var read in reads)
            {
                // Disposed, so a stream ends.
                using var response = await app.GetAsync(read.Path);
                ((int)response.StatusCode).Should().Be(read.Success, read.Path);
            }

            foreach (var path in DashboardAssetTests.ServedPaths())
            {
                using var response = await app.GetAsync(path);
                response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            }
        }

        // The test's own requests to the in-memory test server go through an HttpClient, which reports each one as an
        // HTTP request; no socket carries them. Every other event fails the test, on the test's flow or off it: the host's
        // own work does not all run on the flow it was started from, as Bellhop suppresses the execution context's flow
        // for its queue-depth reads, the dashboard's overview reads and job log writes, so an unmarked event may still be
        // the host's. The flow, thread, activity and stack in the message tell the host's events from a stray one.
        var outbound = network.Heard.Where(e => !IsToTheTestServer(e, testServer)).ToList();
        outbound.Should().BeEmpty(
            "nothing is configured to be called, so the host calls nothing, but it started:{0}{1}",
            Environment.NewLine,
            string.Join(Environment.NewLine, outbound));
        network.Heard.Should().Contain(e => IsToTheTestServer(e, testServer), "the listener hears the HTTP requests the test sent");
    }

    private static bool IsToTheTestServer(NetworkEvent heard, Uri testServer) =>
        heard is { Source: "System.Net.Http", Name: "RequestStart" }
        && Equals(heard.Payload["host"], testServer.Host)
        && Equals(heard.Payload["port"], testServer.Port);

    [JobName("no-outbound-visit")]
    public sealed record Visit(string Email) : IJob;

    public sealed class VisitHandler(Runs runs) : IJobHandler<Visit>
    {
        public Task HandleAsync(Visit job, JobContext ctx, CancellationToken ct)
        {
            runs.Add(job.Email);
            return Task.CompletedTask;
        }
    }

    public sealed class Runs
    {
        private readonly ConcurrentQueue<string> _emails = new();

        public void Add(string email) => _emails.Enqueue(email);

        public int Of(string email) => _emails.Count(e => e == email);
    }
}
