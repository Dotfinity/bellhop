using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Scheduling;

internal static class RecurringTesting
{
    /// <summary>NodeLostAfter by default, and a minute more: a node stopped this long ago no longer counts as running.</summary>
    public static readonly TimeSpan NodeLost = TimeSpan.FromMinutes(6);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The job name <see cref="PlainJob"/> is registered under, as a recurring job stores it.</summary>
    public static string PlainJobName => PayloadRelease(null)["payload"].Definition.JobName;

    /// <summary>The payload a recurring job of <see cref="PlainJob"/> stores for <paramref name="job"/>.</summary>
    public static string? PayloadOf(PlainJob job) => PayloadRelease(job)["payload"].Definition.Payload;

    /// <summary>
    /// The job as a node whose code declares it, with <paramref name="schedule"/> and <paramref name="options"/>, creates
    /// it at <paramref name="now"/>; give it another origin or state with <c>with</c>.
    /// </summary>
    public static RecurringJobRecord Declared(
        string name, DateTimeOffset now, string schedule = "0 * * * *", PlainJob? job = null, RecurringJobOptions? options = null) =>
        new Release((name, Schedule.Parse(schedule), job, options))[name].Create(now);

    /// <summary>The stored recurring job with the name; null when there is none.</summary>
    public static async Task<RecurringJobRecord?> RecurringAsync(this IJobStore store, string name) =>
        (await store.GetRecurringJobsAsync(Ct)).SingleOrDefault(j => j.Name == name);

    /// <summary>Reads the stored recurring jobs synchronously, for conditions that poll the in-memory store.</summary>
    public static RecurringJobRecord? Recurring(this IJobStore store, string name) =>
        store.GetRecurringJobsAsync(CancellationToken.None).GetAwaiter().GetResult().SingleOrDefault(j => j.Name == name);

    /// <summary>Stores a job directly, as another writer would; the add must land.</summary>
    public static async Task<RecurringJobRecord> AddDirectlyAsync(this IJobStore store, RecurringJobRecord job)
    {
        (await store.AddRecurringJobAsync(job, Ct)).Should().BeTrue($"the test adds {job.Name} to a store without it");
        return (await store.RecurringAsync(job.Name))!;
    }

    /// <summary>
    /// Writes the stored job as <paramref name="edit"/> makes it, or removes it when that gives null, as an operator or
    /// another writer would; the write must land.
    /// </summary>
    public static async Task<RecurringJobRecord?> EditDirectlyAsync(this IJobStore store, string name, Func<RecurringJobRecord, RecurringJobRecord?> edit)
    {
        var read = await store.RecurringAsync(name) ?? throw new InvalidOperationException($"The store has no recurring job {name}.");
        (await store.ReplaceRecurringJobAsync(read, edit(read), Ct)).Should().BeTrue($"nothing else writes {name} meanwhile");
        return await store.RecurringAsync(name);
    }

    /// <summary>
    /// Moves the store's clock on a minute at a time, with a whole heartbeat pass, and so a reconciliation pass, of every
    /// node after each minute, so the nodes stay live while a node stopped before stops counting.
    /// </summary>
    public static async Task PassAsync(ManualClock storeClock, TimeSpan duration, params JobNode[] nodes)
    {
        for (var passed = TimeSpan.Zero; passed < duration; passed += TimeSpan.FromMinutes(1))
        {
            storeClock.Now += TimeSpan.FromMinutes(1);
            await JobNode.RunHeartbeatsAsync(nodes);
        }
    }

    private static Release PayloadRelease(PlainJob? job) => new(("payload", Cron.Hourly(), job, null));
}
