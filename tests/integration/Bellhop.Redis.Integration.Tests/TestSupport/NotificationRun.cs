using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Two worker nodes, A and B, on one store, each configured as the test says (with Redis notifications or without):
/// an in-memory store both are given, as a SQL store's nodes share their database, or a SQL store of each node's own on
/// one database. Their poll is a day away until the test moves their clocks, so only wake-ups end their waits for work.
/// </summary>
internal sealed class NotificationRun : IAsyncDisposable
{
    /// <summary>
    /// A poll interval no test waits for: a node claims before it only when woken. Each step of <see cref="DrainAsync"/>
    /// moves the clocks on by it, so the job timeout is the longest allowed: with the default five minutes, a run the thread
    /// pool had not finished when a step came timed out, and its history differed from the same run's elsewhere.
    /// </summary>
    public static IDictionary<string, string?> DayLongPoll => new Dictionary<string, string?>
    {
        ["Bellhop:PollInterval"] = "1.00:00:00",
        ["Bellhop:DefaultJobTimeout"] = "30.00:00:00",
    };

    private int _disposed;

    private NotificationRun(IJobStore store, JobNode a, JobNode b)
    {
        Store = store;
        A = a;
        B = b;
    }

    /// <summary>The store both nodes keep their jobs in, as the test reads it: the only source of truth.</summary>
    public IJobStore Store { get; }

    public JobNode A { get; }

    public JobNode B { get; }

    /// <summary>A's store as the node uses it: the wrapper when A has Redis notifications.</summary>
    public IJobStore StoreOfA => A.Host.Services.GetRequiredService<IJobStore>();

    /// <summary>B's store as the node uses it.</summary>
    public IJobStore StoreOfB => B.Host.Services.GetRequiredService<IJobStore>();

    /// <summary>Starts both nodes on one in-memory store, whose clock never moves, so no lease expires.</summary>
    public static Task<NotificationRun> StartAsync(Action<BellhopBuilder>? configureA, Action<BellhopBuilder>? configureB)
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        return StartAsync(store, _ => store, configureA, configureB);
    }

    /// <summary>Starts both nodes, each on the store <paramref name="storeOf"/> gives for its name, "a" or "b".</summary>
    /// <param name="store">The store as the test reads it.</param>
    /// <param name="storeOf">The store of each node.</param>
    /// <param name="configureA">Configures A; nothing more when null.</param>
    /// <param name="configureB">Configures B; nothing more when null.</param>
    public static async Task<NotificationRun> StartAsync(
        IJobStore store, Func<string, IJobStore> storeOf, Action<BellhopBuilder>? configureA, Action<BellhopBuilder>? configureB)
    {
        var a = await JobNode.StartAsync(storeOf("a"), worker: true, configure: b => Configure(b, configureA), configuration: DayLongPoll);
        try
        {
            var b = await JobNode.StartAsync(storeOf("b"), worker: true, configure: b => Configure(b, configureB), configuration: DayLongPoll);
            return new NotificationRun(store, a, b);
        }
        catch
        {
            await a.DisposeAsync();
            throw;
        }
    }

    /// <summary>Enqueues the jobs through A's client: <paramref name="plain"/> that succeed, then <paramref name="flaky"/> that fail once first.</summary>
    public async Task<IReadOnlyList<JobId>> EnqueueAsync(int plain, int flaky)
    {
        var ids = new List<JobId>();
        for (var i = 0; i < plain; i++)
        {
            ids.Add((await A.Client.EnqueueAsync(new PlainJob($"user{i}@example.com", i), ct: TestContext.Current.CancellationToken)).JobId);
        }

        for (var i = 0; i < flaky; i++)
        {
            ids.Add((await A.Client.EnqueueAsync(new FlakyJob(Failures: 1), ct: TestContext.Current.CancellationToken)).JobId);
        }

        return ids;
    }

    /// <summary>
    /// Moves both nodes' clocks on, one poll at a time, until every job succeeded, running <paramref name="between"/>
    /// before each step; returns how many steps it took.
    /// </summary>
    public async Task<int> DrainAsync(IReadOnlyList<JobId> ids, Func<Task>? between = null)
    {
        for (var step = 0; ; step++)
        {
            if (await AllSucceededAsync(ids))
            {
                return step;
            }

            if (step == 100)
            {
                throw new TimeoutException("The jobs did not all succeed within 100 polls.");
            }

            if (between is not null)
            {
                await between();
            }

            await JobNode.RunPromotionAsync([A, B]);
        }
    }

    /// <summary>Each job's history as the store holds it: its moves and their reasons, without times or nodes.</summary>
    public async Task<IReadOnlyList<string>> HistoriesAsync(IReadOnlyList<JobId> ids)
    {
        var histories = new List<string>();
        foreach (var id in ids)
        {
            var history = await Store.GetJobHistoryAsync(id, TestContext.Current.CancellationToken) ?? [];
            histories.Add(string.Join(" ", history.Select(t => $"{t.From?.ToString() ?? "-"}>{t.To}:{t.Reason}")));
        }

        return histories;
    }

    /// <summary>Stops and disposes both nodes; every call after the first does nothing.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await B.DisposeAsync();
        }
        finally
        {
            await A.DisposeAsync();
        }
    }

    private static void Configure(BellhopBuilder bellhop, Action<BellhopBuilder>? configure)
    {
        bellhop.AddJob<FlakyJob, FlakyJobHandler>();
        configure?.Invoke(bellhop);
    }

    private async Task<bool> AllSucceededAsync(IReadOnlyList<JobId> ids)
    {
        foreach (var id in ids)
        {
            if ((await Store.GetJobAsync(id, TestContext.Current.CancellationToken))?.State != JobState.Succeeded)
            {
                return false;
            }
        }

        return true;
    }
}
