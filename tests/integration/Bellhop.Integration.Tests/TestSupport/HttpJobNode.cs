using System.Text.Json;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A <see cref="JobNode"/> with HTTP jobs, whose requests reach a recording transport instead of the network, and whose
/// name resolution the test controls. The <see cref="Recorded"/> registration and, unless asked otherwise, the default
/// <see cref="HttpRequestJob.DefaultClientName"/> one both end in <see cref="Transport"/>.
/// </summary>
internal sealed class HttpJobNode : IAsyncDisposable
{
    /// <summary>The named HttpClient registration whose primary handler is <see cref="Transport"/>.</summary>
    public const string Recorded = "rec";

    /// <summary>A job timeout no test reaches, for jobs whose attempts wait on real I/O while the fake clock runs on.</summary>
    public static readonly EnqueueOptions Patient = new() { Timeout = TimeSpan.FromDays(30) };

    private HttpJobNode(JobNode node, RecordingHttpHandler transport, FakeHostResolver resolver)
    {
        Node = node;
        Transport = transport;
        Resolver = resolver;
    }

    public JobNode Node { get; }

    public RecordingHttpHandler Transport { get; }

    public FakeHostResolver Resolver { get; }

    /// <summary>The store behind the node, without its observation.</summary>
    public IJobStore Store => Node.Store.Inner;

    public IJobClient Client => Node.Client;

    /// <param name="allowlist">The node's DestinationAllowlist; left as configured (empty by default) when null.</param>
    /// <param name="store">The store; an in-memory one whose clock follows the node's, so retries come due, when null.</param>
    /// <param name="recordDefaultClient">False leaves the default registration as AddHttpJobs makes it, sending to the network.</param>
    public static async Task<HttpJobNode> StartAsync(
        IReadOnlyList<string>? allowlist = null,
        int? maxRedirects = null,
        IJobStore? store = null,
        bool worker = true,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null,
        DateTimeOffset? clock = null,
        bool recordDefaultClient = true,
        RecordingHttpHandler? transport = null,
        FakeHostResolver? resolver = null)
    {
        transport ??= new RecordingHttpHandler();
        resolver ??= new FakeHostResolver();
        FollowingClock? following = null;
        if (store is null)
        {
            following = new FollowingClock();
            store = new InMemoryJobStore(following);
        }

        var node = JobNode.Create(
            store,
            worker: worker,
            configuration: configuration,
            clock: clock,
            configure: b =>
            {
                b.AddHttpJobs();
                if (allowlist is not null || maxRedirects is not null)
                {
                    b.Configure(o =>
                    {
                        o.DestinationAllowlist = allowlist ?? o.DestinationAllowlist;
                        o.MaxRedirects = maxRedirects ?? o.MaxRedirects;
                    });
                }

                b.Services.Replace(ServiceDescriptor.Singleton<IHostResolver>(resolver));
                // The opt-in removes the factory's logging; added back, it shows the opt-in's header redaction still holds.
                b.Services.AddHttpClient(Recorded).ConfigurePrimaryHttpMessageHandler(() => transport).UseForBellhopHttpJobs().AddDefaultLogger();
                if (recordDefaultClient)
                {
                    b.Services.AddHttpClient(HttpRequestJob.DefaultClientName).ConfigurePrimaryHttpMessageHandler(() => transport);
                }

                configure?.Invoke(b);
            });
        if (following is not null)
        {
            following.Source = node.Clock;
        }

        await node.Host.StartAsync(TestContext.Current.CancellationToken);
        return new HttpJobNode(node, transport, resolver);
    }

    public async Task<JobId> EnqueueAsync(HttpRequestJob job, EnqueueOptions? options = null) =>
        (await Client.EnqueueAsync(job, options, TestContext.Current.CancellationToken)).JobId;

    /// <summary>Enqueues the job and runs it until it is in <paramref name="until"/>, as <see cref="RunUntilAsync(JobId, JobState)"/> does.</summary>
    public async Task<JobId> RunAsync(HttpRequestJob job, JobState until, EnqueueOptions? options = null)
    {
        var id = await EnqueueAsync(job, options);
        await RunUntilAsync(id, until);
        return id;
    }

    /// <summary>Moves the node's clock on, while no attempt of the job runs, until it is in <paramref name="state"/>.</summary>
    public Task RunUntilAsync(JobId id, JobState state) => RunUntilAsync([id], () => Job(id).State == state, $"job {id} is {state}");

    /// <summary>
    /// Moves the node's clock on a PollInterval at a time until the condition holds, and not while one of the jobs is
    /// processing, except for at most one PollInterval after an attempt starts.
    /// </summary>
    /// <remarks>
    /// An attempt's timeouts, the job's and its request's, run on this clock. Moved while the attempt does real work, the
    /// clock would let a slow attempt time out: a few hundred milliseconds of real time are enough polls to move it past
    /// the request's 30 seconds.
    /// </remarks>
    public Task RunUntilAsync(IReadOnlyCollection<JobId> ids, Func<bool> condition, string what) =>
        Eventually.Async(condition, what, () =>
        {
            if (!ids.Any(id => Job(id).State == JobState.Processing))
            {
                Node.Clock.Advance(Node.PollInterval);
            }
        });

    /// <summary>
    /// Moves the node's clock on a PollInterval at a time until the condition holds, also while an attempt runs, for a
    /// test that waits for an attempt's timeout to pass or for the node's cancellation watch to read a request.
    /// </summary>
    public Task RunUntilAsync(Func<bool> condition, string what) =>
        Eventually.Async(condition, what, () => Node.Clock.Advance(Node.PollInterval));

    /// <summary>Reads the job synchronously, for conditions that poll the store.</summary>
    public JobInfo Job(JobId id) =>
        Store.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult() ?? throw new InvalidOperationException($"The store has no job {id}.");

    public IReadOnlyList<JobTransition> History(JobId id) =>
        Store.GetJobHistoryAsync(id, CancellationToken.None).GetAwaiter().GetResult() ?? throw new InvalidOperationException($"The store has no job {id}.");

    /// <summary>The transition that ended the job's latest attempt, which holds its failure.</summary>
    public JobTransition LastTransition(JobId id) => History(id)[^1];

    /// <summary>The response the job's latest failed attempt kept; null when none did.</summary>
    public HttpJobResponse? FailedResponse(JobId id) =>
        Job(id).Parameters.TryGetValue(HttpRequestJob.FailedResponseParameter, out var json) ? JsonSerializer.Deserialize<HttpJobResponse>(json) : null;

    public ValueTask DisposeAsync() => Node.DisposeAsync();
}
