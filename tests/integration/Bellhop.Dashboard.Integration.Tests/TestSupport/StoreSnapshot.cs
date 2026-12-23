using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// Everything a store can read back, as text, so a test can show that a refused action changed nothing: every job with
/// its history, every recurring job with its version, occurrences and last outcome, the recurring misses, the queue
/// controls and depths, the index entries of the values the test names, every API key and launch record, every throttle
/// setting, and the store reset a store that records resets holds. The PostgreSQL tests share it.
/// </summary>
internal sealed class StoreSnapshot
{
    private const int _pageSize = 500;

    // Past the newest a store keeps per namespace, so the snapshot holds every launch.
    private const int _launchPage = 10_000;

    private StoreSnapshot(IReadOnlyList<string> lines) => Lines = lines;

    /// <summary>One line per stored thing, in an order that does not depend on the store.</summary>
    public IReadOnlyList<string> Lines { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="store">The store to read.</param>
    /// <param name="entries">The index values whose entries to read; the index cannot list its values.</param>
    public static async Task<StoreSnapshot> TakeAsync(IJobStore store, params (string Index, string Value)[] entries)
    {
        var lines = new List<string>();
        JobId? after = null;
        while (true)
        {
            var page = await store.QueryJobsAsync(new JobQuery(), new JobIndexPage(_pageSize, after), Ct);
            foreach (var summary in page)
            {
                lines.Add("job " + Serialize(await store.GetJobAsync(summary.Id, Ct)));
                lines.Add("history " + Serialize(await store.GetJobHistoryAsync(summary.Id, Ct)));
            }

            if (page.Count < _pageSize)
            {
                break;
            }

            after = page[^1].Id;
        }

        foreach (var job in (await store.GetRecurringJobsAsync(Ct)).OrderBy(j => j.Name, StringComparer.Ordinal))
        {
            lines.Add("recurring " + Serialize(job));
            lines.Add("occurrences " + Serialize(await store.AllOccurrencesAsync(job.Name, Ct)));
            lines.Add("outcome " + Serialize(await store.LastOutcomeAsync(job.Name, Ct)));
        }

        lines.Add("misses " + Serialize(await store.GetRecurringMissesAsync(0, 1000, Ct)));
        var controls = await store.GetProcessingControlsAsync(Ct);
        lines.Add("maintenance " + controls.MaintenanceOn);
        foreach (var queue in (controls.Queues ?? []).OrderBy(q => q.Name, StringComparer.Ordinal))
        {
            lines.Add("queue " + Serialize(queue));
        }

        foreach (var (queue, depth) in (await store.GetQueueDepthsAsync(Ct)).OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            lines.Add($"depth {queue} {depth}");
        }

        foreach (var (index, value) in entries)
        {
            var ids = await store.QueryAsync(index, value, new JobIndexPage(JobIndexPage.MaxSize), Ct);
            lines.Add($"index {index} {value}: {string.Join(",", ids.Select(i => i.Value))}");
        }

        foreach (var key in await store.AllApiKeysAsync(Ct))
        {
            lines.Add("api key " + Serialize(key));
        }

        foreach (var launch in await store.GetLaunchesAsync(_launchPage, Ct))
        {
            lines.Add("launch " + Serialize(launch));
        }

        foreach (var throttle in (await store.GetThrottlesAsync(Ct)).OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            lines.Add("throttle " + Serialize(throttle));
        }

        if (store is IResetRecordingStore resets)
        {
            lines.Add("reset " + Serialize(await resets.ReadResetAsync(Ct)));
        }

        return new StoreSnapshot(lines);
    }

    /// <summary>The store reads back exactly as it did when <paramref name="before"/> was taken.</summary>
    public async Task ShouldBeUnchangedAsync(IJobStore store, string because, params (string Index, string Value)[] entries) =>
        (await TakeAsync(store, entries)).Lines.Should().Equal(Lines, because);

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value);
}
