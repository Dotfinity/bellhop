using System.Net.Http.Headers;
using Bellhop.Http;
using Bellhop.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The HTTP job snippets, wrapped in methods that give them their variables.</summary>
public static class HttpJobs
{
    /// <summary>Registers HTTP jobs, the hosts they may reach, and a named client that carries the partner API's key.</summary>
    /// <param name="builder">The application's builder.</param>
    /// <param name="apiKey">The partner API's key, from the application's secrets.</param>
    public static void Register(WebApplicationBuilder builder, string apiKey)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region http-jobs-register
        builder.Services.AddBellhop(bellhop => bellhop
            .AddWorker()
            .AddHttpJobs()
            .Configure(options => options.DestinationAllowlist = ["api.partner.example", "*.hooks.example.com"]));

        // Credentials live on the registration, never in a job's payload, and go only to the hosts it lists.
        builder.Services.AddHttpClient("partner")
            .ConfigureHttpClient(client => client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey))
            .UseForBellhopHttpJobs("api.partner.example");
        #endregion
    }

    /// <summary>Enqueues a request to the partner API that succeeds only when the body says it was accepted.</summary>
    /// <param name="jobs">The job client.</param>
    /// <param name="ct">Cancels the enqueue.</param>
    /// <returns>The enqueued job.</returns>
    public static async Task<EnqueueResult> EnqueueAsync(IJobClient jobs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        #region http-jobs-enqueue
        var sync = await jobs.EnqueueAsync(new HttpRequestJob
        {
            Method = "POST",
            Url = new Uri("https://api.partner.example/orders/sync"),
            ClientName = "partner",
            Body = """{"since": "2026-11-01"}""",
            ContentType = "application/json",
            Headers = new Dictionary<string, string> { ["X-Request-Source"] = "bellhop" },
            AcceptedStatusCodes = [200, 202],
            SuccessPredicate = new HttpSuccessPredicate { Path = "$.status", EqualTo = "accepted" },
            Timeout = TimeSpan.FromSeconds(10),
        }, ct: ct);
        #endregion

        return sync;
    }
}
